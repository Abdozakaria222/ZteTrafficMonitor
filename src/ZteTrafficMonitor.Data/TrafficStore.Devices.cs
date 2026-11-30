using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;

namespace ZteTrafficMonitor.Data;

public sealed partial class TrafficStore
{
    private const string DeviceColumns =
        "id, mac, custom_name, host_name, vendor, router_type, connection_type, interface_name, randomized_mac, is_known, is_this_pc, online, first_seen_ms, last_seen_ms, last_ipv4, last_ipv6, quota_bytes, notes";

    private static DeviceRow MapDevice(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.Str(2), r.Str(3), r.Str(4), r.Str(5), (ConnectionType)r.Int(6), r.Str(7),
        r.Bool(8), r.Bool(9), r.Bool(10), r.Bool(11), r.GetInt64(12), r.GetInt64(13), r.Str(14), r.Str(15), r.NLong(16), r.Str(17));

    public static DeviceRow? GetDeviceByMac(SqliteConnection c, SqliteTransaction? tx, string mac) =>
        Sql.Query(c, tx, $"SELECT {DeviceColumns} FROM devices WHERE mac = $p0", MapDevice, mac).FirstOrDefault();

    public DeviceRow? GetDeviceByMac(string mac)
    {
        using var c = Open();
        return GetDeviceByMac(c, null, mac);
    }

    public DeviceRow? GetDevice(long id)
    {
        using var c = Open();
        return Sql.Query(c, null, $"SELECT {DeviceColumns} FROM devices WHERE id = $p0", MapDevice, id).FirstOrDefault();
    }

    public List<DeviceRow> GetDevices()
    {
        using var c = Open();
        return Sql.Query(c, null, $"SELECT {DeviceColumns} FROM devices ORDER BY online DESC, last_seen_ms DESC", MapDevice);
    }

    public void RenameDevice(long id, string? customName)
    {
        using var c = Open();
        var name = string.IsNullOrWhiteSpace(customName) ? null : customName.Trim();
        Sql.Exec(c, null, "UPDATE devices SET custom_name = $p0 WHERE id = $p1", name, id);
    }

    public void SetDeviceKnown(long id, bool known)
    {
        using var c = Open();
        Sql.Exec(c, null, "UPDATE devices SET is_known = $p0 WHERE id = $p1", known, id);
    }

    public void SetDeviceQuota(long id, long? quotaBytes)
    {
        using var c = Open();
        Sql.Exec(c, null, "UPDATE devices SET quota_bytes = $p0 WHERE id = $p1", quotaBytes is > 0 ? quotaBytes : null, id);
    }

    public void SetDeviceNotes(long id, string? notes)
    {
        using var c = Open();
        Sql.Exec(c, null, "UPDATE devices SET notes = $p0 WHERE id = $p1", string.IsNullOrWhiteSpace(notes) ? null : notes, id);
    }

    public void UpdateMissingVendors(Func<string, string?> vendorLookup)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var rows = Sql.Query(c, tx, "SELECT id, mac FROM devices WHERE vendor IS NULL OR vendor = ''", r => (r.GetInt64(0), r.GetString(1)));
        foreach (var (id, mac) in rows)
        {
            var vendor = vendorLookup(mac);
            if (!string.IsNullOrWhiteSpace(vendor))
            {
                Sql.Exec(c, tx, "UPDATE devices SET vendor = $p0 WHERE id = $p1", vendor, id);
            }
        }

        tx.Commit();
    }

    public List<IpHistoryRow> GetIpHistory(long deviceId)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT ip, family, first_seen_ms, last_seen_ms FROM device_ip_history WHERE device_id = $p0 ORDER BY last_seen_ms DESC",
            r => new IpHistoryRow(r.GetString(0), r.Int(1), r.GetInt64(2), r.GetInt64(3)), deviceId);
    }

    public List<SessionRow> GetSessions(long deviceId, int limit = 50)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT connected_ms, disconnected_ms, connection_type, ipv4 FROM device_sessions WHERE device_id = $p0 ORDER BY connected_ms DESC LIMIT $p1",
            r => new SessionRow(r.GetInt64(0), r.NLong(1), (ConnectionType)r.Int(2), r.Str(3)), deviceId, (long)limit);
    }

    /// <summary>
    /// Applies one device table snapshot: creates new devices (identified by MAC), tracks IP
    /// changes without duplicating devices, and records online/offline sessions.
    /// </summary>
    public DeviceApplyResult ApplyDeviceObservations(
        SqliteConnection c,
        SqliteTransaction tx,
        IReadOnlyList<DeviceObservation> observations,
        bool listComplete,
        long nowMs,
        Func<string, string?>? vendorLookup,
        IReadOnlyCollection<string> localMacs)
    {
        var result = new DeviceApplyResult();
        var seenOnline = new HashSet<string>(StringComparer.Ordinal);
        var processed = new HashSet<string>(StringComparer.Ordinal);

        foreach (var obs in observations)
        {
            var mac = MacAddress.Normalize(obs.Mac);
            if (mac is null || !processed.Add(mac))
            {
                continue;
            }

            if (obs.Online)
            {
                seenOnline.Add(mac);
            }

            var isThisPc = localMacs.Contains(mac);
            var ipv6 = obs.IPv6.Count > 0 ? obs.IPv6[0] : null;
            var existing = GetDeviceByMac(c, tx, mac);
            DeviceRow current;
            if (existing is null)
            {
                var vendor = vendorLookup?.Invoke(mac);
                Sql.Exec(c, tx, """
                    INSERT INTO devices(mac, host_name, vendor, router_type, connection_type, interface_name, randomized_mac,
                                        is_this_pc, online, first_seen_ms, last_seen_ms, last_ipv4, last_ipv6)
                    VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p8, $p9, $p9, $p10, $p11)
                    """,
                    mac, Clean(obs.HostName), vendor, obs.RouterDeviceType, (int)obs.Connection, obs.InterfaceName,
                    MacAddress.IsLocallyAdministered(mac), isThisPc, obs.Online, nowMs, obs.IPv4, ipv6);
                current = GetDeviceByMac(c, tx, mac)!;
                result.NewDevices.Add(current);
                if (obs.Online)
                {
                    OpenSession(c, tx, current.Id, nowMs, obs.Connection, obs.IPv4);
                    result.CameOnline.Add(current);
                }
            }
            else
            {
                Sql.Exec(c, tx, """
                    UPDATE devices SET
                        host_name = COALESCE($p1, host_name),
                        router_type = COALESCE($p2, router_type),
                        connection_type = CASE WHEN $p3 <> 0 THEN $p3 ELSE connection_type END,
                        interface_name = COALESCE($p4, interface_name),
                        is_this_pc = CASE WHEN $p5 = 1 THEN 1 ELSE is_this_pc END,
                        online = $p6,
                        last_seen_ms = CASE WHEN $p6 = 1 THEN $p7 ELSE last_seen_ms END,
                        last_ipv4 = COALESCE($p8, last_ipv4),
                        last_ipv6 = COALESCE($p9, last_ipv6)
                    WHERE id = $p0
                    """,
                    existing.Id, Clean(obs.HostName), obs.RouterDeviceType, (int)obs.Connection, obs.InterfaceName,
                    isThisPc, obs.Online, nowMs, obs.IPv4, ipv6);
                current = existing;
                if (!existing.Online && obs.Online)
                {
                    OpenSession(c, tx, existing.Id, nowMs, obs.Connection, obs.IPv4);
                    result.CameOnline.Add(existing);
                }
                else if (existing.Online && !obs.Online)
                {
                    CloseSession(c, tx, existing.Id, existing.LastSeenMs);
                    result.WentOffline.Add(existing);
                }
            }

            if (obs.Online)
            {
                if (!string.IsNullOrWhiteSpace(obs.IPv4))
                {
                    UpsertIp(c, tx, current.Id, obs.IPv4!, 4, nowMs);
                }

                foreach (var v6 in obs.IPv6)
                {
                    if (!string.IsNullOrWhiteSpace(v6))
                    {
                        UpsertIp(c, tx, current.Id, v6, 6, nowMs);
                    }
                }
            }
        }

        if (listComplete)
        {
            var online = Sql.Query(c, tx, $"SELECT {DeviceColumns} FROM devices WHERE online = 1", MapDevice);
            foreach (var device in online)
            {
                if (!seenOnline.Contains(device.Mac) && !processed.Contains(device.Mac))
                {
                    Sql.Exec(c, tx, "UPDATE devices SET online = 0 WHERE id = $p0", device.Id);
                    CloseSession(c, tx, device.Id, device.LastSeenMs);
                    result.WentOffline.Add(device);
                }
            }
        }

        return result;
    }

    private static string? Clean(string? hostName)
    {
        if (string.IsNullOrWhiteSpace(hostName))
        {
            return null;
        }

        var h = hostName.Trim();
        return h == "*" || h == "-" || h.Equals("unknown", StringComparison.OrdinalIgnoreCase) ? null : h;
    }

    private static void UpsertIp(SqliteConnection c, SqliteTransaction tx, long deviceId, string ip, int family, long nowMs)
    {
        Sql.Exec(c, tx, """
            INSERT INTO device_ip_history(device_id, ip, family, first_seen_ms, last_seen_ms) VALUES ($p0, $p1, $p2, $p3, $p3)
            ON CONFLICT(device_id, ip) DO UPDATE SET last_seen_ms = excluded.last_seen_ms
            """, deviceId, ip.Trim(), family, nowMs);
    }

    private static void OpenSession(SqliteConnection c, SqliteTransaction tx, long deviceId, long nowMs, ConnectionType type, string? ipv4)
    {
        CloseSession(c, tx, deviceId, nowMs);
        Sql.Exec(c, tx, "INSERT INTO device_sessions(device_id, connected_ms, connection_type, ipv4) VALUES ($p0, $p1, $p2, $p3)",
            deviceId, nowMs, (int)type, ipv4);
    }

    private static void CloseSession(SqliteConnection c, SqliteTransaction tx, long deviceId, long atMs)
    {
        Sql.Exec(c, tx, "UPDATE device_sessions SET disconnected_ms = MAX(connected_ms, $p1) WHERE device_id = $p0 AND disconnected_ms IS NULL",
            deviceId, atMs);
    }

    /// <summary>Marks every device offline (used when the router is unreachable for a long time).</summary>
    public void MarkAllDevicesOffline(long atMs)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var online = Sql.Query(c, tx, "SELECT id, last_seen_ms FROM devices WHERE online = 1", r => (r.GetInt64(0), r.GetInt64(1)));
        foreach (var (id, lastSeen) in online)
        {
            Sql.Exec(c, tx, "UPDATE devices SET online = 0 WHERE id = $p0", id);
            CloseSession(c, tx, id, Math.Min(lastSeen, atMs));
        }

        tx.Commit();
    }
}
