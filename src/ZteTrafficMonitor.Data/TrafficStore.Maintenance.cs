using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;

namespace ZteTrafficMonitor.Data;

public sealed partial class TrafficStore
{
    /// <summary>
    /// Deletes raw counter samples older than the retention window. The latest sample of every
    /// source is always kept because it is the baseline for the next delta.
    /// Aggregated hourly/daily usage and billing history are never deleted.
    /// </summary>
    public int PruneRawSamples(long olderThanMs)
    {
        using var c = Open();
        return Sql.Exec(c, null,
            "DELETE FROM counter_samples WHERE ts_ms < $p0 AND id NOT IN (SELECT MAX(id) FROM counter_samples GROUP BY source_id)",
            olderThanMs);
    }

    /// <summary>Deletes detailed intervals older than the retention window (aggregates remain).</summary>
    public int PruneIntervals(long olderThanMs)
    {
        using var c = Open();
        return Sql.Exec(c, null, "DELETE FROM traffic_intervals WHERE end_ms < $p0", olderThanMs);
    }

    public int PruneLogs(long olderThanMs)
    {
        using var c = Open();
        var a = Sql.Exec(c, null, "DELETE FROM app_logs WHERE ts_ms < $p0", olderThanMs);
        var b = Sql.Exec(c, null, "DELETE FROM monitoring_events WHERE ts_ms < $p0", olderThanMs);
        return a + b;
    }

    public DatabaseStats GetStats()
    {
        using var c = Open();
        return new DatabaseStats(
            Database.FileSizeBytes(),
            Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM devices"),
            Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM counter_sources"),
            Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM counter_samples"),
            Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM traffic_intervals"),
            Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM alerts"),
            Sql.ScalarLong(c, null, "SELECT COUNT(*) FROM monitoring_events"),
            (int)Sql.ScalarLong(c, null, "PRAGMA user_version"));
    }

    public void Optimize()
    {
        using var c = Open();
        Sql.Exec(c, null, "PRAGMA optimize; PRAGMA wal_checkpoint(TRUNCATE);");
    }

    /// <summary>
    /// Re-derives daily totals from the stored intervals and compares them with the aggregates
    /// for every complete day in [fromDay, toDay]. Returns a list of human-readable mismatches
    /// (empty = consistent). Only meaningful for days whose intervals have not been pruned.
    /// </summary>
    public List<string> VerifyAggregates(long sourceId, string fromDay, string toDay)
    {
        var problems = new List<string>();
        var fromMs = TimeUtil.LocalDayStartMs(TimeUtil.ParseDay(fromDay), Zone);
        var toMs = TimeUtil.LocalDayStartMs(TimeUtil.ParseDay(toDay).AddDays(1), Zone);

        var expected = new Dictionary<(string Day, int Quality), (long Down, long Up)>();
        using (var c = Open())
        {
            var intervals = Sql.Query(c, null,
                "SELECT start_ms, end_ms, down_bytes, up_bytes, quality FROM traffic_intervals WHERE source_id = $p0 AND end_ms > $p1 AND start_ms < $p2",
                r => (Start: r.GetInt64(0), End: r.GetInt64(1), Down: r.GetInt64(2), Up: r.GetInt64(3), Quality: r.Int(4)),
                sourceId, fromMs, toMs);

            foreach (var iv in intervals)
            {
                foreach (var slice in TimeSplitter.Split(iv.Start, iv.End, iv.Down, iv.Up, Zone))
                {
                    if (string.CompareOrdinal(slice.DayKey, fromDay) < 0 || string.CompareOrdinal(slice.DayKey, toDay) > 0)
                    {
                        continue;
                    }

                    var key = (slice.DayKey, iv.Quality);
                    expected.TryGetValue(key, out var cur);
                    expected[key] = (cur.Down + slice.DownloadBytes, cur.Up + slice.UploadBytes);
                }
            }

            var actual = Sql.Query(c, null,
                "SELECT day, quality, down_bytes, up_bytes FROM usage_daily WHERE source_id = $p0 AND day >= $p1 AND day <= $p2",
                r => (Day: r.GetString(0), Quality: r.Int(1), Down: r.GetInt64(2), Up: r.GetInt64(3)),
                sourceId, fromDay, toDay);

            var actualMap = actual.ToDictionary(a => (a.Day, a.Quality), a => (a.Down, a.Up));
            foreach (var kv in expected)
            {
                actualMap.TryGetValue(kv.Key, out var got);
                if (got.Down != kv.Value.Down || got.Up != kv.Value.Up)
                {
                    problems.Add($"{kv.Key.Day} q{kv.Key.Quality}: intervals {kv.Value.Down}/{kv.Value.Up} vs daily {got.Down}/{got.Up}");
                }
            }

            foreach (var kv in actualMap)
            {
                if (!expected.ContainsKey(kv.Key) && (kv.Value.Down != 0 || kv.Value.Up != 0))
                {
                    problems.Add($"{kv.Key.Day} q{kv.Key.Quality}: daily has {kv.Value.Down}/{kv.Value.Up} without intervals (intervals may have been pruned)");
                }
            }
        }

        return problems;
    }
}
