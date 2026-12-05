using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;

namespace ZteTrafficMonitor.Data;

public sealed partial class TrafficStore
{
    // ------------------------------------------------------------------ counter sources

    /// <summary>
    /// Creates or updates a counter source. The stored counter width is "sticky": once a value
    /// above 2^32 has been seen the source is treated as 64-bit forever (a 32-bit counter can
    /// wrap, a 64-bit one cannot in practice).
    /// </summary>
    public static SourceInfo EnsureSource(SqliteConnection c, SqliteTransaction? tx, string key, CounterKind kind, string? displayName, int counterBits, long? deviceId, long nowMs)
    {
        var existing = Sql.Scalar(c, tx, "SELECT id FROM counter_sources WHERE source_key = $p0", key);
        if (existing is long id)
        {
            Sql.Exec(c, tx,
                "UPDATE counter_sources SET display_name = COALESCE($p1, display_name), counter_bits = MAX(counter_bits, $p2), device_id = COALESCE($p3, device_id) WHERE id = $p0",
                id, displayName, counterBits, deviceId);
            var bits = (int)Sql.ScalarLong(c, tx, "SELECT counter_bits FROM counter_sources WHERE id = $p0", id);
            return new SourceInfo(id, bits);
        }

        Sql.Exec(c, tx,
            "INSERT INTO counter_sources(source_key, kind, display_name, counter_bits, device_id, created_ms) VALUES ($p0, $p1, $p2, $p3, $p4, $p5)",
            key, (int)kind, displayName, counterBits, deviceId, nowMs);
        return new SourceInfo(Sql.LastInsertId(c, tx), counterBits);
    }

    public long? GetSourceId(string key)
    {
        using var c = Open();
        return GetSourceId(c, null, key);
    }

    public static long? GetSourceId(SqliteConnection c, SqliteTransaction? tx, string key) =>
        Sql.Scalar(c, tx, "SELECT id FROM counter_sources WHERE source_key = $p0", key) is long id ? id : null;

    public long WanTotalSourceId()
    {
        using var c = Open();
        return GetSourceId(c, null, AppInfo.WanTotalSourceKey)
               ?? throw new InvalidOperationException("Database not initialised (missing wan:total source).");
    }

    public List<SourceRow> GetSources()
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT id, source_key, kind, display_name, counter_bits, device_id, last_sample_ms FROM counter_sources ORDER BY kind, source_key",
            r => new SourceRow(r.GetInt64(0), r.GetString(1), (CounterKind)r.Int(2), r.Str(3), r.Int(4), r.NLong(5), r.NLong(6)));
    }

    // ------------------------------------------------------------------ raw samples

    public static CounterState? GetLastSample(SqliteConnection c, SqliteTransaction? tx, long sourceId) =>
        Sql.Query(c, tx,
            "SELECT ts_ms, down_raw, up_raw, session_s, epoch FROM counter_samples WHERE source_id = $p0 ORDER BY id DESC LIMIT 1",
            r => new CounterState(r.GetInt64(0), r.NLong(1), r.NLong(2), r.NLong(3), r.Int(4)),
            sourceId).FirstOrDefault();

    public static void InsertSample(SqliteConnection c, SqliteTransaction? tx, long sourceId, CounterState sample, long? routerUptimeSeconds)
    {
        Sql.Exec(c, tx,
            "INSERT OR IGNORE INTO counter_samples(source_id, ts_ms, down_raw, up_raw, session_s, router_uptime_s, epoch) VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6)",
            sourceId, sample.TimestampMs, sample.DownloadRaw, sample.UploadRaw, sample.SessionSeconds, routerUptimeSeconds, sample.Epoch);
        Sql.Exec(c, tx, "UPDATE counter_sources SET last_sample_ms = $p1 WHERE id = $p0", sourceId, sample.TimestampMs);
    }

    // ------------------------------------------------------------------ intervals and aggregates

    /// <summary>
    /// Stores an interval and adds it to the hourly/daily aggregates in the same transaction.
    /// The UNIQUE(source_id, start_ms) constraint makes this idempotent: an interval that was
    /// already stored is ignored, so traffic can never be accounted twice.
    /// Returns false when the interval was a duplicate.
    /// </summary>
    public bool AddInterval(SqliteConnection c, SqliteTransaction tx, long sourceId, IntervalResult interval)
    {
        if (interval.DownloadBytes < 0 || interval.UploadBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), "Negative traffic is never stored.");
        }

        var inserted = Sql.Exec(c, tx,
            "INSERT OR IGNORE INTO traffic_intervals(source_id, start_ms, end_ms, down_bytes, up_bytes, quality, note) VALUES ($p0, $p1, $p2, $p3, $p4, $p5, $p6)",
            sourceId, interval.StartMs, interval.EndMs, interval.DownloadBytes, interval.UploadBytes, (int)interval.Quality, interval.Note);
        if (inserted == 0)
        {
            return false;
        }

        foreach (var slice in TimeSplitter.Split(interval.StartMs, interval.EndMs, interval.DownloadBytes, interval.UploadBytes, Zone))
        {
            if (slice.DownloadBytes == 0 && slice.UploadBytes == 0)
            {
                continue;
            }

            Sql.Exec(c, tx, """
                INSERT INTO usage_daily(day, source_id, quality, down_bytes, up_bytes) VALUES ($p0, $p1, $p2, $p3, $p4)
                ON CONFLICT(day, source_id, quality) DO UPDATE SET down_bytes = down_bytes + excluded.down_bytes, up_bytes = up_bytes + excluded.up_bytes
                """, slice.DayKey, sourceId, (int)interval.Quality, slice.DownloadBytes, slice.UploadBytes);
            Sql.Exec(c, tx, """
                INSERT INTO usage_hourly(hour, source_id, quality, down_bytes, up_bytes) VALUES ($p0, $p1, $p2, $p3, $p4)
                ON CONFLICT(hour, source_id, quality) DO UPDATE SET down_bytes = down_bytes + excluded.down_bytes, up_bytes = up_bytes + excluded.up_bytes
                """, slice.HourKey, sourceId, (int)interval.Quality, slice.DownloadBytes, slice.UploadBytes);
        }

        return true;
    }

    /// <summary>
    /// Highest measured rate (bytes per second, either direction) of a source in intervals that
    /// ended after <paramref name="sinceMs"/>; null when there is no measured interval yet.
    /// </summary>
    public static double? GetRecentMaxRate(SqliteConnection c, SqliteTransaction? tx, long sourceId, long sinceMs)
    {
        var value = Sql.Scalar(c, tx,
            "SELECT MAX(MAX(down_bytes, up_bytes) * 1000.0 / (end_ms - start_ms)) FROM traffic_intervals WHERE source_id = $p0 AND end_ms > $p1 AND end_ms > start_ms AND quality = 0",
            sourceId, sinceMs);
        return value switch
        {
            double d => d,
            long l => l,
            _ => null,
        };
    }

    public static void AddGap(SqliteConnection c, SqliteTransaction? tx, long sourceId, GapResult gap)
    {
        if (gap.EndMs <= gap.StartMs)
        {
            return;
        }

        Sql.Exec(c, tx,
            "INSERT OR IGNORE INTO monitoring_gaps(source_id, start_ms, end_ms, reason, recovered) VALUES ($p0, $p1, $p2, $p3, $p4)",
            sourceId, gap.StartMs, gap.EndMs, gap.Reason, gap.Recovered);
    }

    /// <summary>Intervals of a source that start at or after <paramref name="fromMs"/>, oldest first.</summary>
    public static List<IntervalResult> GetIntervalsSince(SqliteConnection c, SqliteTransaction? tx, long sourceId, long fromMs) =>
        Sql.Query(c, tx,
            "SELECT start_ms, end_ms, down_bytes, up_bytes, quality, note FROM traffic_intervals WHERE source_id = $p0 AND start_ms >= $p1 ORDER BY start_ms",
            r => new IntervalResult(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), (DataQuality)r.Int(4), r.Str(5)),
            sourceId, fromMs);

    /// <summary>Gaps of a source that start at or after <paramref name="fromMs"/>, oldest first.</summary>
    public static List<GapResult> GetGapsSince(SqliteConnection c, SqliteTransaction? tx, long sourceId, long fromMs) =>
        Sql.Query(c, tx,
            "SELECT start_ms, end_ms, reason, recovered FROM monitoring_gaps WHERE source_id = $p0 AND start_ms >= $p1 ORDER BY start_ms",
            r => new GapResult(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetInt64(3) != 0),
            sourceId, fromMs);

    public List<IntervalRow> GetIntervals(long sourceId, long fromMs, long toMs, int limit = 5000)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT id, source_id, start_ms, end_ms, down_bytes, up_bytes, quality, note FROM traffic_intervals WHERE source_id = $p0 AND end_ms > $p1 AND start_ms < $p2 ORDER BY start_ms DESC LIMIT $p3",
            r => new IntervalRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetInt64(4), r.GetInt64(5), (DataQuality)r.Int(6), r.Str(7)),
            sourceId, fromMs, toMs, (long)limit);
    }

    // ------------------------------------------------------------------ queries

    public UsageTotals GetTotals(long sourceId, string fromDay, string toDay)
    {
        using var c = Open();
        var totals = new UsageTotals();
        var rows = Sql.Query(c, null,
            "SELECT quality, SUM(down_bytes), SUM(up_bytes) FROM usage_daily WHERE source_id = $p0 AND day >= $p1 AND day <= $p2 GROUP BY quality",
            r => (Quality: (DataQuality)r.Int(0), Down: r.Long(1), Up: r.Long(2)),
            sourceId, fromDay, toDay);
        foreach (var row in rows)
        {
            totals.Add(row.Quality, row.Down, row.Up);
        }

        return totals;
    }

    public List<DailyUsageRow> GetDaily(long sourceId, string fromDay, string toDay)
    {
        using var c = Open();
        var raw = Sql.Query(c, null,
            "SELECT day, quality, SUM(down_bytes), SUM(up_bytes) FROM usage_daily WHERE source_id = $p0 AND day >= $p1 AND day <= $p2 GROUP BY day, quality ORDER BY day",
            r => (Day: r.GetString(0), Quality: (DataQuality)r.Int(1), Down: r.Long(2), Up: r.Long(3)),
            sourceId, fromDay, toDay);

        var result = new List<DailyUsageRow>();
        foreach (var group in raw.GroupBy(x => x.Day))
        {
            long down = 0, up = 0, measured = 0, recovered = 0, estimated = 0;
            foreach (var x in group)
            {
                switch (x.Quality)
                {
                    case DataQuality.Measured:
                        down += x.Down;
                        up += x.Up;
                        measured += x.Down + x.Up;
                        break;
                    case DataQuality.Recovered:
                        down += x.Down;
                        up += x.Up;
                        recovered += x.Down + x.Up;
                        break;
                    case DataQuality.Estimated:
                        estimated += x.Down + x.Up;
                        break;
                }
            }

            result.Add(new DailyUsageRow(group.Key, down, up, measured, recovered, estimated));
        }

        return result;
    }

    public List<HourlyUsageRow> GetHourly(long sourceId, string fromHour, string toHour)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT hour, SUM(down_bytes), SUM(up_bytes) FROM usage_hourly WHERE source_id = $p0 AND quality IN (0, 1) AND hour >= $p1 AND hour <= $p2 GROUP BY hour ORDER BY hour",
            r => new HourlyUsageRow(r.GetString(0), r.Long(1), r.Long(2)),
            sourceId, fromHour, toHour);
    }

    /// <summary>Per-device usage over a day range. Estimated sources are returned separately (SourceKind = EstimatedDevice).</summary>
    public List<DeviceUsageRow> GetDeviceUsage(string fromDay, string toDay)
    {
        using var c = Open();
        return Sql.Query(c, null, """
            SELECT d.id, d.mac, COALESCE(NULLIF(d.custom_name, ''), NULLIF(d.host_name, ''), d.mac), s.kind,
                   SUM(CASE WHEN s.kind = 5 OR u.quality IN (0, 1) THEN u.down_bytes ELSE 0 END),
                   SUM(CASE WHEN s.kind = 5 OR u.quality IN (0, 1) THEN u.up_bytes ELSE 0 END)
            FROM usage_daily u
            JOIN counter_sources s ON s.id = u.source_id
            JOIN devices d ON d.id = s.device_id
            WHERE s.kind IN (3, 4, 5) AND u.day >= $p0 AND u.day <= $p1
            GROUP BY d.id, s.kind
            """,
            r => new DeviceUsageRow(r.GetInt64(0), r.GetString(1), r.GetString(2), (CounterKind)r.Int(3), r.Long(4), r.Long(5)),
            fromDay, toDay)
            .OrderByDescending(x => x.TotalBytes)
            .ToList();
    }

    public List<DailyUsageRow> GetDeviceDaily(long deviceId, CounterKind kind, string fromDay, string toDay)
    {
        long? sourceId;
        using (var c = Open())
        {
            sourceId = Sql.Scalar(c, null, "SELECT id FROM counter_sources WHERE device_id = $p0 AND kind = $p1 ORDER BY id LIMIT 1", deviceId, (int)kind) as long?;
        }

        return sourceId is null ? new List<DailyUsageRow>() : GetDaily(sourceId.Value, fromDay, toDay);
    }

    public List<(long SourceId, CounterKind Kind)> GetDeviceSources(long deviceId)
    {
        using var c = Open();
        return Sql.Query(c, null, "SELECT id, kind FROM counter_sources WHERE device_id = $p0 ORDER BY kind",
            r => (r.GetInt64(0), (CounterKind)r.Int(1)), deviceId);
    }

    public List<GapRow> GetGaps(long sourceId, long fromMs, long toMs, bool includeRecovered = true)
    {
        using var c = Open();
        return Sql.Query(c, null,
            "SELECT id, source_id, start_ms, end_ms, reason, recovered FROM monitoring_gaps WHERE source_id = $p0 AND end_ms > $p1 AND start_ms < $p2 AND ($p3 = 1 OR recovered = 0) ORDER BY start_ms",
            r => new GapRow(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3), r.GetString(4), r.Bool(5)),
            sourceId, fromMs, toMs, includeRecovered);
    }

    /// <summary>Seconds inside [fromMs, toMs) that are covered by unrecovered gaps (overlaps merged).</summary>
    public long GetMissingSeconds(long sourceId, long fromMs, long toMs)
    {
        var gaps = GetGaps(sourceId, fromMs, toMs, includeRecovered: false)
            .Select(g => (Start: Math.Max(g.StartMs, fromMs), End: Math.Min(g.EndMs, toMs)))
            .Where(g => g.End > g.Start)
            .OrderBy(g => g.Start)
            .ToList();

        long total = 0;
        long curStart = -1, curEnd = -1;
        foreach (var g in gaps)
        {
            if (curEnd < 0)
            {
                curStart = g.Start;
                curEnd = g.End;
            }
            else if (g.Start <= curEnd)
            {
                curEnd = Math.Max(curEnd, g.End);
            }
            else
            {
                total += curEnd - curStart;
                curStart = g.Start;
                curEnd = g.End;
            }
        }

        if (curEnd > curStart)
        {
            total += curEnd - curStart;
        }

        return total / 1000;
    }

    /// <summary>Earliest day that has any accounted usage for the source (null when empty).</summary>
    public string? GetFirstUsageDay(long sourceId)
    {
        using var c = Open();
        return Sql.Scalar(c, null, "SELECT MIN(day) FROM usage_daily WHERE source_id = $p0", sourceId) as string;
    }
}
