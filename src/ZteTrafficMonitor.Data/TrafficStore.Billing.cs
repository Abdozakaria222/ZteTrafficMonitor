using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Data;

public sealed partial class TrafficStore
{
    private static BillingCycleRow MapCycle(SqliteDataReader r) =>
        new(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetInt64(3), r.Bool(4), r.GetInt64(5), r.NLong(6));

    private const string CycleColumns = "id, start_day, end_day, quota_bytes, count_upload, created_ms, closed_ms";

    /// <summary>
    /// Returns the cycle that starts on <paramref name="startDay"/>, creating it if needed.
    /// Changing the package mid-cycle updates the open cycle; closed cycles are never modified.
    /// Creating a new cycle never deletes or resets any previous data.
    /// </summary>
    public BillingCycleRow EnsureCycle(string startDay, string endDay, long quotaBytes, bool countUpload, long nowMs)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Sql.Exec(c, tx,
            "INSERT OR IGNORE INTO billing_cycles(start_day, end_day, quota_bytes, count_upload, created_ms) VALUES ($p0, $p1, $p2, $p3, $p4)",
            startDay, endDay, quotaBytes, countUpload, nowMs);
        Sql.Exec(c, tx,
            "UPDATE billing_cycles SET end_day = $p1, quota_bytes = $p2, count_upload = $p3 WHERE start_day = $p0 AND closed_ms IS NULL",
            startDay, endDay, quotaBytes, countUpload);
        var row = Sql.Query(c, tx, $"SELECT {CycleColumns} FROM billing_cycles WHERE start_day = $p0", MapCycle, startDay).First();
        tx.Commit();
        return row;
    }

    public List<BillingCycleRow> GetCycles()
    {
        using var c = Open();
        return Sql.Query(c, null, $"SELECT {CycleColumns} FROM billing_cycles ORDER BY start_day DESC", MapCycle);
    }

    public List<BillingCycleRow> GetOpenCyclesBefore(string startDay)
    {
        using var c = Open();
        return Sql.Query(c, null,
            $"SELECT {CycleColumns} FROM billing_cycles WHERE closed_ms IS NULL AND start_day < $p0 ORDER BY start_day",
            MapCycle, startDay);
    }

    public void CloseCycle(long cycleId, MonthlySummaryRow summary, long nowMs)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        Sql.Exec(c, tx, """
            INSERT INTO monthly_summaries(cycle_id, down_bytes, up_bytes, measured_bytes, recovered_bytes, estimated_bytes, missing_seconds, computed_ms)
            VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6, $p7)
            ON CONFLICT(cycle_id) DO UPDATE SET down_bytes = excluded.down_bytes, up_bytes = excluded.up_bytes,
                measured_bytes = excluded.measured_bytes, recovered_bytes = excluded.recovered_bytes,
                estimated_bytes = excluded.estimated_bytes, missing_seconds = excluded.missing_seconds, computed_ms = excluded.computed_ms
            """,
            cycleId, summary.DownloadBytes, summary.UploadBytes, summary.MeasuredBytes, summary.RecoveredBytes,
            summary.EstimatedBytes, summary.MissingSeconds, nowMs);
        Sql.Exec(c, tx, "UPDATE billing_cycles SET closed_ms = $p1 WHERE id = $p0 AND closed_ms IS NULL", cycleId, nowMs);
        tx.Commit();
    }

    public MonthlySummaryRow? GetMonthlySummary(long cycleId)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT cycle_id, down_bytes, up_bytes, measured_bytes, recovered_bytes, estimated_bytes, missing_seconds, computed_ms FROM monthly_summaries WHERE cycle_id = $p0",
            r => new MonthlySummaryRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), r.GetInt64(6), r.GetInt64(7)),
            cycleId).FirstOrDefault();
    }
}
