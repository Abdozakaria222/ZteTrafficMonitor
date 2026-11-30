using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Logging;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Settings;

namespace ZteTrafficMonitor.Data;

/// <summary>
/// Data access for the whole application. Write methods that belong to one collection cycle take
/// an explicit connection + transaction so that a cycle is committed atomically (all or nothing).
/// </summary>
public sealed partial class TrafficStore
{
    public const string SettingsKey = "app.settings";
    public const string SettingsVersionKey = "app.settings.version";

    public TrafficStore(TrafficDatabase database, TimeZoneInfo? zone = null)
    {
        Database = database;
        Zone = zone ?? TimeZoneInfo.Local;
    }

    public TrafficDatabase Database { get; }

    public TimeZoneInfo Zone { get; }

    public SqliteConnection Open() => Database.Open();

    // ------------------------------------------------------------------ settings / key-value

    public string? GetValue(string key)
    {
        using var c = Open();
        return GetValue(c, null, key);
    }

    public static string? GetValue(SqliteConnection c, SqliteTransaction? tx, string key) =>
        Sql.Scalar(c, tx, "SELECT value FROM settings WHERE key = $p0", key) as string;

    public void SetValue(string key, string value)
    {
        using var c = Open();
        SetValue(c, null, key, value);
    }

    public static void SetValue(SqliteConnection c, SqliteTransaction? tx, string key, string value)
    {
        Sql.Exec(c, tx,
            "INSERT INTO settings(key, value, updated_ms) VALUES ($p0, $p1, $p2) ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_ms = excluded.updated_ms",
            key, value, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    public void DeleteValue(string key)
    {
        using var c = Open();
        Sql.Exec(c, null, "DELETE FROM settings WHERE key = $p0", key);
    }

    public AppSettings LoadSettings()
    {
        var json = GetValue(SettingsKey);
        return SettingsSerializer.Deserialize(json);
    }

    public bool HasSavedSettings() => GetValue(SettingsKey) is not null;

    public void SaveSettings(AppSettings settings)
    {
        settings.Normalize();
        using var c = Open();
        using var tx = c.BeginTransaction();
        SetValue(c, tx, SettingsKey, SettingsSerializer.Serialize(settings));
        var version = long.TryParse(GetValue(c, tx, SettingsVersionKey), out var v) ? v : 0;
        SetValue(c, tx, SettingsVersionKey, (version + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        tx.Commit();
    }

    public long GetSettingsVersion() =>
        long.TryParse(GetValue(SettingsVersionKey), out var v) ? v : 0;

    // ------------------------------------------------------------------ router identity

    public void UpsertRouterIdentity(SqliteConnection c, SqliteTransaction? tx, string host, RouterIdentity identity, long nowMs)
    {
        Sql.Exec(c, tx, """
            INSERT INTO routers(host, model, hardware_version, software_version, boot_version, serial_hint, ui_family, first_seen_ms, last_seen_ms)
            VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7, $p7)
            ON CONFLICT(host) DO UPDATE SET
                model = COALESCE(excluded.model, routers.model),
                hardware_version = COALESCE(excluded.hardware_version, routers.hardware_version),
                software_version = COALESCE(excluded.software_version, routers.software_version),
                boot_version = COALESCE(excluded.boot_version, routers.boot_version),
                serial_hint = COALESCE(excluded.serial_hint, routers.serial_hint),
                ui_family = COALESCE(excluded.ui_family, routers.ui_family),
                last_seen_ms = excluded.last_seen_ms
            """,
            host, identity.Model, identity.HardwareVersion, identity.SoftwareVersion, identity.BootVersion,
            SerialHint(identity.SerialNumber), identity.UiFamily, nowMs);

        if (identity.SoftwareVersion is not null || identity.HardwareVersion is not null)
        {
            var routerId = Sql.ScalarLong(c, tx, "SELECT id FROM routers WHERE host = $p0", host);
            Sql.Exec(c, tx,
                "INSERT OR IGNORE INTO firmware_history(router_id, hardware_version, software_version, boot_version, observed_ms) VALUES ($p0, $p1, $p2, $p3, $p4)",
                routerId, identity.HardwareVersion ?? string.Empty, identity.SoftwareVersion ?? string.Empty, identity.BootVersion ?? string.Empty, nowMs);
        }
    }

    /// <summary>Only the last 4 characters of the serial number are kept (privacy).</summary>
    private static string? SerialHint(string? serial) =>
        string.IsNullOrWhiteSpace(serial) ? null : (serial.Length <= 4 ? "****" : "****" + serial.Substring(serial.Length - 4));

    public RouterRow? GetRouter(string host)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT id, host, model, hardware_version, software_version, boot_version, ui_family, first_seen_ms, last_seen_ms FROM routers WHERE host = $p0",
            r => new RouterRow(r.GetInt64(0), r.GetString(1), r.Str(2), r.Str(3), r.Str(4), r.Str(5), r.Str(6), r.GetInt64(7), r.GetInt64(8)),
            host).FirstOrDefault();
    }

    public List<(string Hardware, string Software, string Boot, long ObservedMs)> GetFirmwareHistory()
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT hardware_version, software_version, boot_version, observed_ms FROM firmware_history ORDER BY observed_ms DESC",
            r => (r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt64(3)));
    }

    // ------------------------------------------------------------------ capabilities

    public void SaveCapabilities(IEnumerable<CapabilityResult> results, long nowMs)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        foreach (var cap in results)
        {
            Sql.Exec(c, tx, """
                INSERT INTO capabilities(feature, title, status, method, evidence, tested_ms) VALUES ($p0, $p1, $p2, $p3, $p4, $p5)
                ON CONFLICT(feature) DO UPDATE SET title = excluded.title, status = excluded.status, method = excluded.method,
                    evidence = excluded.evidence, tested_ms = excluded.tested_ms
                """,
                cap.Feature, cap.Title, (int)cap.Status, cap.Method, Redactor.RedactSecrets(cap.Evidence), nowMs);
        }

        tx.Commit();
    }

    public List<CapabilityRow> GetCapabilities()
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT feature, title, status, method, evidence, tested_ms FROM capabilities ORDER BY feature",
            r => new CapabilityRow(r.GetString(0), r.Str(1), (CapabilityStatus)r.Int(2), r.Str(3), r.Str(4), r.GetInt64(5)));
    }

    // ------------------------------------------------------------------ events and logs

    public void AddEvent(string kind, string? detail)
    {
        try
        {
            using var c = Open();
            AddEvent(c, null, kind, detail, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        catch (SqliteException)
        {
            // Events are best effort; never let logging break collection.
        }
    }

    public static void AddEvent(SqliteConnection c, SqliteTransaction? tx, string kind, string? detail, long nowMs)
    {
        Sql.Exec(c, tx, "INSERT INTO monitoring_events(ts_ms, kind, detail) VALUES ($p0, $p1, $p2)",
            nowMs, kind, detail is null ? null : Redactor.RedactSecrets(detail));
    }

    public List<EventRow> GetEvents(int limit = 200, long? sinceMs = null)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT id, ts_ms, kind, detail FROM monitoring_events WHERE ts_ms >= $p0 ORDER BY id DESC LIMIT $p1",
            r => new EventRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.Str(3)),
            sinceMs ?? 0L, (long)limit);
    }

    public void AddLog(string level, string? category, string message)
    {
        try
        {
            using var c = Open();
            Sql.Exec(c, null, "INSERT INTO app_logs(ts_ms, level, category, message) VALUES ($p0, $p1, $p2, $p3)",
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), level, category, Redactor.RedactSecrets(message));
        }
        catch (SqliteException)
        {
        }
    }

    public List<LogRow> GetLogs(int limit = 300)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT id, ts_ms, level, category, message FROM app_logs ORDER BY id DESC LIMIT $p0",
            r => new LogRow(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.Str(3), r.GetString(4)),
            (long)limit);
    }

    // ------------------------------------------------------------------ single-collector lease

    /// <summary>
    /// Guarantees that only one collector (service OR portable desktop mode) accounts traffic at a
    /// time, which prevents duplicate accounting.
    /// </summary>
    public bool TryAcquireLease(string owner, long nowMs, long staleAfterMs)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        var rows = Sql.Query(c, tx, "SELECT owner, heartbeat_ms FROM collector_lease WHERE id = 1",
            r => (Owner: r.GetString(0), Heartbeat: r.GetInt64(1)));
        bool acquired;
        if (rows.Count == 0)
        {
            Sql.Exec(c, tx, "INSERT INTO collector_lease(id, owner, heartbeat_ms) VALUES (1, $p0, $p1)", owner, nowMs);
            acquired = true;
        }
        else if (rows[0].Owner == owner || nowMs - rows[0].Heartbeat > staleAfterMs)
        {
            Sql.Exec(c, tx, "UPDATE collector_lease SET owner = $p0, heartbeat_ms = $p1 WHERE id = 1", owner, nowMs);
            acquired = true;
        }
        else
        {
            acquired = false;
        }

        tx.Commit();
        return acquired;
    }

    public void ReleaseLease(string owner)
    {
        try
        {
            using var c = Open();
            Sql.Exec(c, null, "DELETE FROM collector_lease WHERE id = 1 AND owner = $p0", owner);
        }
        catch (SqliteException)
        {
        }
    }

    public (string Owner, long HeartbeatMs)? GetLease()
    {
        using var c = Open();
        var rows = Sql.Query(c, null, "SELECT owner, heartbeat_ms FROM collector_lease WHERE id = 1",
            r => (r.GetString(0), r.GetInt64(1)));
        return rows.Count == 0 ? null : rows[0];
    }
}
