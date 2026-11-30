using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Data;

namespace ZteTrafficMonitor.Accounting;

public enum TrendDirection
{
    Unknown,
    Rising,
    Falling,
    Stable,
}

public enum PredictionConfidence
{
    Low,
    Medium,
    High,
}

public sealed record UnusualDay(string Day, long Bytes, long TypicalBytes);

/// <summary>
/// Forecast based ONLY on measured/recovered history (no AI, no invented numbers).
/// Every figure keeps the inputs used to compute it so the UI can explain it.
/// </summary>
public sealed class Prediction
{
    public long UsedBytes { get; init; }

    public long QuotaBytes { get; init; }

    public long AverageDailyBytes { get; init; }

    public long RecentAverageDailyBytes { get; init; }

    public int RecentDaysUsed { get; init; }

    /// <summary>Rate used for the projection (blend of cycle average and last-7-days average).</summary>
    public long ProjectionDailyBytes { get; init; }

    public double RemainingDays { get; init; }

    public long ExpectedCycleTotalBytes { get; init; }

    public long ExpectedRemainingBytes { get; init; }

    public DateOnly? ExhaustionDate { get; init; }

    public bool AlreadyExhausted { get; init; }

    public double TrendPercentPerWeek { get; init; }

    public TrendDirection Trend { get; init; }

    public List<UnusualDay> UnusualDays { get; init; } = new();

    public PredictionConfidence Confidence { get; init; }

    public int DaysWithData { get; init; }

    public double MissingPercent { get; init; }
}

public static class PredictionEngine
{
    public static Prediction Predict(CycleUsage usage, IReadOnlyList<DailyUsageRow> history, DateOnly today, double fractionOfTodayElapsed)
    {
        long Acc(DailyUsageRow r) => r.DownloadBytes + (usage.CountUpload ? r.UploadBytes : 0);

        var cycleDays = usage.Daily.Where(d => TimeUtil.ParseDay(d.Day) < today && Acc(d) > 0).ToList();
        var todayRow = usage.Daily.FirstOrDefault(d => d.Day == TimeUtil.DayKey(today));
        var todayBytes = todayRow is null ? 0 : Acc(todayRow);

        var daysWithData = cycleDays.Count + Math.Clamp(fractionOfTodayElapsed, 0, 1);
        var avgAll = daysWithData > 0.25 ? (long)((cycleDays.Sum(Acc) + todayBytes) / daysWithData) : 0;

        var completeHistory = history.Where(d => TimeUtil.ParseDay(d.Day) < today && Acc(d) > 0).OrderBy(d => d.Day).ToList();
        var last7 = completeHistory.TakeLast(7).ToList();
        var recentAvg = last7.Count >= 3 ? (long)last7.Average(Acc) : avgAll;
        var projectionRate = cycleDays.Count >= 7 ? (avgAll + recentAvg) / 2 : (avgAll > 0 ? avgAll : recentAvg);

        var expectedTotal = usage.AccountedBytes + (long)(projectionRate * Math.Max(0, usage.RemainingDays));
        DateOnly? exhaustion = null;
        var already = usage.QuotaBytes > 0 && usage.AccountedBytes >= usage.QuotaBytes;
        if (usage.QuotaBytes > 0)
        {
            if (already)
            {
                long cumulative = 0;
                foreach (var d in usage.Daily)
                {
                    cumulative += Acc(d);
                    if (cumulative >= usage.QuotaBytes)
                    {
                        exhaustion = TimeUtil.ParseDay(d.Day);
                        break;
                    }
                }
            }
            else if (projectionRate > 0)
            {
                var daysLeft = (usage.QuotaBytes - usage.AccountedBytes) / (double)projectionRate;
                if (daysLeft <= usage.RemainingDays)
                {
                    exhaustion = today.AddDays((int)Math.Floor(daysLeft + Math.Clamp(fractionOfTodayElapsed, 0, 1)));
                }
            }
        }

        // Trend: least-squares slope over the last 14 complete days with data.
        var trendDays = completeHistory.TakeLast(14).ToList();
        double trendPct = 0;
        var trend = TrendDirection.Unknown;
        if (trendDays.Count >= 5)
        {
            var xs = trendDays.Select(d => (double)TimeUtil.ParseDay(d.Day).DayNumber).ToList();
            var ys = trendDays.Select(d => (double)Acc(d)).ToList();
            var mx = xs.Average();
            var my = ys.Average();
            var sxx = xs.Sum(x => (x - mx) * (x - mx));
            var sxy = xs.Zip(ys, (x, y) => (x - mx) * (y - my)).Sum();
            var slope = sxx > 0 ? sxy / sxx : 0;
            trendPct = my > 0 ? slope * 7 / my * 100 : 0;
            trend = trendPct > 10 ? TrendDirection.Rising : trendPct < -10 ? TrendDirection.Falling : TrendDirection.Stable;
        }

        // Unusual days: robust outliers (median + 3 x scaled MAD) over the last 28 days.
        var window = completeHistory.TakeLast(28).Select(Acc).ToList();
        var unusual = new List<UnusualDay>();
        if (window.Count >= 7)
        {
            var median = Median(window);
            var mad = Median(window.Select(v => Math.Abs(v - median)).ToList()) * 1.4826;
            var threshold = median + 3 * Math.Max(mad, median * 0.1);
            foreach (var d in completeHistory.TakeLast(28))
            {
                var v = Acc(d);
                if (v > threshold && v > median * 1.5 && v > 500_000_000)
                {
                    unusual.Add(new UnusualDay(d.Day, v, (long)median));
                }
            }
        }

        var elapsedSeconds = usage.ElapsedDays * 86400;
        var missingPct = elapsedSeconds > 0 ? usage.MissingSeconds * 100.0 / elapsedSeconds : 0;
        var confidence = cycleDays.Count >= 10 && missingPct < 5 ? PredictionConfidence.High
            : cycleDays.Count >= 4 && missingPct < 20 ? PredictionConfidence.Medium
            : PredictionConfidence.Low;

        return new Prediction
        {
            UsedBytes = usage.AccountedBytes,
            QuotaBytes = usage.QuotaBytes,
            AverageDailyBytes = avgAll,
            RecentAverageDailyBytes = recentAvg,
            RecentDaysUsed = last7.Count,
            ProjectionDailyBytes = projectionRate,
            RemainingDays = usage.RemainingDays,
            ExpectedCycleTotalBytes = expectedTotal,
            ExpectedRemainingBytes = usage.QuotaBytes - expectedTotal,
            ExhaustionDate = exhaustion,
            AlreadyExhausted = already,
            TrendPercentPerWeek = trendPct,
            Trend = trend,
            UnusualDays = unusual,
            Confidence = confidence,
            DaysWithData = cycleDays.Count,
            MissingPercent = missingPct,
        };
    }

    private static double Median(List<long> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }

    private static double Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.OrderBy(v => v).ToList();
        var mid = sorted.Count / 2;
        return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2.0;
    }
}
