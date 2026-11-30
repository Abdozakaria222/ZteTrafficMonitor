using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Data;

public sealed partial class TrafficStore
{
    private const string AlertColumns = "id, created_ms, kind, severity, title, message, dedup_key, acknowledged";

    private static AlertRow MapAlert(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetInt64(1), r.GetString(2), (AlertSeverity)r.Int(3), r.GetString(4), r.GetString(5), r.GetString(6), r.Bool(7));

    /// <summary>
    /// Inserts an alert unless an alert with the same deduplication key already exists.
    /// Returns the new id, or null for a duplicate (so the same event is never notified twice).
    /// </summary>
    public long? TryInsertAlert(string kind, AlertSeverity severity, string title, string message, string dedupKey, long nowMs)
    {
        using var c = Open();
        var changed = Sql.Exec(c, null,
            "INSERT OR IGNORE INTO alerts(created_ms, kind, severity, title, message, dedup_key) VALUES ($p0, $p1, $p2, $p3, $p4, $p5)",
            nowMs, kind, (int)severity, title, message, dedupKey);
        return changed == 0 ? null : Sql.LastInsertId(c, null);
    }

    public bool AlertExists(string dedupKey)
    {
        using var c = Open();
        return Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM alerts WHERE dedup_key = $p0", dedupKey) > 0;
    }

    public List<AlertRow> GetAlerts(int limit = 300, bool unacknowledgedOnly = false)
    {
        using var c = Open();
        return Sql.Query(c, null,
            $"SELECT {AlertColumns} FROM alerts WHERE ($p0 = 0 OR acknowledged = 0) ORDER BY id DESC LIMIT $p1",
            MapAlert, unacknowledgedOnly, (long)limit);
    }

    public List<AlertRow> GetAlertsAfter(long afterId, int limit = 50)
    {
        using var c = Open();
        return Sql.Query(c, null,
            $"SELECT {AlertColumns} FROM alerts WHERE id > $p0 ORDER BY id LIMIT $p1",
            MapAlert, afterId, (long)limit);
    }

    public long GetLatestAlertId()
    {
        using var c = Open();
        return Sql.ScalarLong(c, null, "SELECT COALESCE(MAX(id), 0) FROM alerts");
    }

    public void AcknowledgeAlert(long id)
    {
        using var c = Open();
        Sql.Exec(c, null, "UPDATE alerts SET acknowledged = 1 WHERE id = $p0", id);
    }

    public void AcknowledgeAllAlerts()
    {
        using var c = Open();
        Sql.Exec(c, null, "UPDATE alerts SET acknowledged = 1 WHERE acknowledged = 0");
    }

    public int CountUnacknowledgedAlerts()
    {
        using var c = Open();
        return (int)Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM alerts WHERE acknowledged = 0");
    }
}
