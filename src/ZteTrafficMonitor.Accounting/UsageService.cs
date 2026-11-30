using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Data;

namespace ZteTrafficMonitor.Accounting;

/// <summary>Accounting figures for one billing period (internet total from the accounting source).</summary>
public sealed class CycleUsage
{
    public BillingPeriod Period { get; init; } = new(DateOnly.MinValue, DateOnly.MinValue);

    public long QuotaBytes { get; init; }

    public bool CountUpload { get; init; }

    public long DownloadBytes { get; init; }

    public long UploadBytes { get; init; }

    /// <summary>Bytes that count against the package (download, or download + upload).</summary>
    public long AccountedBytes { get; init; }

    public long RecoveredBytes { get; init; }

    public long MissingSeconds { get; init; }

    public double ElapsedDays { get; init; }

    public double RemainingDays { get; init; }

    public bool IsCurrent { get; init; }

    public List<DailyUsageRow> Daily { get; init; } = new();

    public DailyUsageRow? HighestDay { get; init; }

    public DailyUsageRow? LowestDay { get; init; }

    public long RemainingBytes => QuotaBytes <= 0 ? 0 : Math.Max(0, QuotaBytes - AccountedBytes);

    public double PercentUsed => QuotaBytes <= 0 ? 0 : AccountedBytes * 100.0 / QuotaBytes;

    public long AverageDailyBytes => ElapsedDays <= 0 ? 0 : (long)(AccountedBytes / Math.Max(1.0, ElapsedDays));

    public long AverageWeeklyBytes => AverageDailyBytes * 7;

    /// <summary>Simple linear projection: used so far + average daily x remaining days.</summary>
    public long LinearEndOfCycleBytes => AccountedBytes + (long)(AverageDailyBytes * Math.Max(0, RemainingDays));

    public bool HasData => DownloadBytes > 0 || UploadBytes > 0;

    public long Accounted(DailyUsageRow row) => row.DownloadBytes + (CountUpload ? row.UploadBytes : 0);
}

public sealed class UsageService
{
    private readonly TrafficStore _store;
    private readonly IClock _clock;

    public UsageService(TrafficStore store, IClock clock)
    {
        _store = store;
        _clock = clock;
    }

    public TrafficStore Store => _store;

    public DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(_clock.UtcNow.UtcDateTime, _store.Zone));

    public BillingPeriod CurrentPeriod(AppSettings settings) => BillingCycleCalculator.GetPeriod(Today, settings.Billing);

    public CycleUsage GetCurrentCycleUsage(AppSettings settings) =>
        GetUsage(CurrentPeriod(settings), settings.Billing.QuotaBytes, settings.Billing.CountUpload);

    public CycleUsage GetUsage(BillingPeriod period, long quotaBytes, bool countUpload)
    {
        var wanTotal = _store.WanTotalSourceId();
        var totals = _store.GetTotals(wanTotal, period.StartKey, period.EndKey);
        var today = Today;
        var nowMs = TimeUtil.ToMs(_clock.UtcNow);
        var startMs = TimeUtil.LocalDayStartMs(period.Start, _store.Zone);
        var endMs = TimeUtil.LocalDayStartMs(period.End.AddDays(1), _store.Zone);
        var isCurrent = period.Contains(today);
        var elapsedMs = Math.Clamp(Math.Min(nowMs, endMs) - startMs, 0, endMs - startMs);
        var remainingMs = Math.Max(0, endMs - Math.Max(nowMs, startMs));

        var daily = FillDays(_store.GetDaily(wanTotal, period.StartKey, period.EndKey), period, isCurrent ? today : period.End);
        var complete = daily.Where(d => TimeUtil.ParseDay(d.Day) < today && (d.DownloadBytes > 0 || d.UploadBytes > 0)).ToList();
        long Acc(DailyUsageRow r) => r.DownloadBytes + (countUpload ? r.UploadBytes : 0);

        return new CycleUsage
        {
            Period = period,
            QuotaBytes = quotaBytes,
            CountUpload = countUpload,
            DownloadBytes = totals.DownloadBytes,
            UploadBytes = totals.UploadBytes,
            AccountedBytes = totals.Accounted(countUpload),
            RecoveredBytes = totals.RecoveredBytes(countUpload),
            MissingSeconds = _store.GetMissingSeconds(wanTotal, startMs, Math.Min(nowMs, endMs)),
            ElapsedDays = elapsedMs / 86_400_000.0,
            RemainingDays = remainingMs / 86_400_000.0,
            IsCurrent = isCurrent,
            Daily = daily,
            HighestDay = complete.Count == 0 ? null : complete.OrderByDescending(Acc).First(),
            LowestDay = complete.Count == 0 ? null : complete.OrderBy(Acc).First(),
        };
    }

    /// <summary>Returns one row per day (zero rows for days without data) up to <paramref name="lastDay"/>.</summary>
    public static List<DailyUsageRow> FillDays(List<DailyUsageRow> rows, BillingPeriod period, DateOnly lastDay)
    {
        var map = rows.ToDictionary(r => r.Day, StringComparer.Ordinal);
        var result = new List<DailyUsageRow>();
        var end = lastDay < period.End ? lastDay : period.End;
        for (var d = period.Start; d <= end; d = d.AddDays(1))
        {
            var key = TimeUtil.DayKey(d);
            result.Add(map.TryGetValue(key, out var row) ? row : new DailyUsageRow(key, 0, 0, 0, 0, 0));
        }

        return result;
    }

    public List<CycleUsage> GetHistory(AppSettings settings, int count)
    {
        var periods = BillingCycleCalculator.Recent(Today, settings.Billing, count);
        var stored = _store.GetCycles().ToDictionary(c => c.StartDay, StringComparer.Ordinal);
        var list = new List<CycleUsage>();
        foreach (var p in periods)
        {
            if (stored.TryGetValue(p.StartKey, out var row))
            {
                list.Add(GetUsage(p, row.QuotaBytes, row.CountUpload));
            }
            else
            {
                list.Add(GetUsage(p, settings.Billing.QuotaBytes, settings.Billing.CountUpload));
            }
        }

        return list;
    }

    /// <summary>
    /// Makes sure the current cycle exists and closes finished cycles with an immutable summary.
    /// Starting a new cycle NEVER deletes or resets any data. Returns the cycles that were closed now.
    /// </summary>
    public List<BillingCycleRow> EnsureCycles(AppSettings settings)
    {
        var nowMs = TimeUtil.ToMs(_clock.UtcNow);
        var current = CurrentPeriod(settings);
        _store.EnsureCycle(current.StartKey, current.EndKey, settings.Billing.QuotaBytes, settings.Billing.CountUpload, nowMs);
        var closed = new List<BillingCycleRow>();
        foreach (var open in _store.GetOpenCyclesBefore(current.StartKey))
        {
            var period = new BillingPeriod(TimeUtil.ParseDay(open.StartDay), TimeUtil.ParseDay(open.EndDay));
            if (period.End >= Today)
            {
                continue;
            }

            var usage = GetUsage(period, open.QuotaBytes, open.CountUpload);
            var wanTotal = _store.WanTotalSourceId();
            var totals = _store.GetTotals(wanTotal, period.StartKey, period.EndKey);
            _store.CloseCycle(open.Id, new MonthlySummaryRow(
                open.Id,
                usage.DownloadBytes,
                usage.UploadBytes,
                totals.MeasuredBytes(true),
                totals.RecoveredBytes(true),
                totals.EstimatedDownloadBytes + totals.EstimatedUploadBytes,
                usage.MissingSeconds,
                nowMs), nowMs);
            _store.AddEvent("cycle-closed", "Billing cycle " + period + " closed: " + ByteUnits.Format(usage.AccountedBytes, DisplayUnit.GB) + " used.");
            closed.Add(open);
        }

        return closed;
    }
}
