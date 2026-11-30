using System.Globalization;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Data;

namespace ZteTrafficMonitor.Reporting;

public sealed record WeeklyRow(string WeekStart, long DownloadBytes, long UploadBytes);

public sealed record CycleRow(string Label, long DownloadBytes, long UploadBytes, long AccountedBytes, long QuotaBytes, double PercentUsed, long RecoveredBytes, long MissingSeconds);

/// <summary>Everything a report needs, computed once and rendered to CSV/XLSX/PDF.</summary>
public sealed class UsageReport
{
    public DateOnly From { get; init; }

    public DateOnly To { get; init; }

    public DateTimeOffset GeneratedUtc { get; init; }

    public string Language { get; init; } = "en";

    public DisplayUnit Unit { get; init; }

    public bool CountUpload { get; init; }

    public bool IsSimulation { get; init; }

    public long DownloadBytes { get; init; }

    public long UploadBytes { get; init; }

    public long AccountedBytes { get; init; }

    public long RecoveredBytes { get; init; }

    public long MissingSeconds { get; init; }

    public string AccountingSource { get; init; } = "-";

    public List<DailyUsageRow> Daily { get; init; } = new();

    public List<WeeklyRow> Weekly { get; init; } = new();

    public List<CycleRow> Cycles { get; init; } = new();

    public List<DeviceUsageRow> Devices { get; init; } = new();

    public List<GapRow> Gaps { get; init; } = new();

    public bool HasPerDeviceCounters { get; init; }

    public string Fmt(long bytes) => ByteUnits.Format(bytes, Unit, Unit == DisplayUnit.MB ? 1 : 3);

    public string FormatTime(long ms) =>
        TimeUtil.FromMs(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}

public static class ReportBuilder
{
    public static UsageReport Build(TrafficStore store, UsageService usage, AppSettings settings, DateOnly from, DateOnly to, string? language = null)
    {
        if (to < from)
        {
            (from, to) = (to, from);
        }

        var wanTotal = store.WanTotalSourceId();
        var fromKey = TimeUtil.DayKey(from);
        var toKey = TimeUtil.DayKey(to);
        var totals = store.GetTotals(wanTotal, fromKey, toKey);
        var period = new BillingPeriod(from, to);
        var daily = UsageService.FillDays(store.GetDaily(wanTotal, fromKey, toKey), period, to);

        var weekly = daily
            .GroupBy(d => (TimeUtil.ParseDay(d.Day).DayNumber - from.DayNumber) / 7)
            .Select(g => new WeeklyRow(g.First().Day, g.Sum(x => x.DownloadBytes), g.Sum(x => x.UploadBytes)))
            .ToList();

        var cycles = new List<CycleRow>();
        foreach (var c in usage.GetHistory(settings, 24).Where(c => c.Period.End >= from && c.Period.Start <= to).OrderBy(c => c.Period.Start))
        {
            cycles.Add(new CycleRow(c.Period.ToString(), c.DownloadBytes, c.UploadBytes, c.AccountedBytes, c.QuotaBytes, c.PercentUsed, c.RecoveredBytes, c.MissingSeconds));
        }

        var fromMs = TimeUtil.LocalDayStartMs(from, store.Zone);
        var toMs = TimeUtil.LocalDayStartMs(to.AddDays(1), store.Zone);
        var devices = store.GetDeviceUsage(fromKey, toKey);

        return new UsageReport
        {
            From = from,
            To = to,
            GeneratedUtc = DateTimeOffset.UtcNow,
            Language = language ?? settings.Ui.Language,
            Unit = settings.Ui.Unit,
            CountUpload = settings.Billing.CountUpload,
            IsSimulation = store.Database.IsSimulation,
            DownloadBytes = totals.DownloadBytes,
            UploadBytes = totals.UploadBytes,
            AccountedBytes = totals.Accounted(settings.Billing.CountUpload),
            RecoveredBytes = totals.RecoveredBytes(settings.Billing.CountUpload),
            MissingSeconds = store.GetMissingSeconds(wanTotal, fromMs, Math.Min(toMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())),
            AccountingSource = store.GetValue("state.accounting_source") ?? "-",
            Daily = daily,
            Weekly = weekly,
            Cycles = cycles,
            Devices = devices,
            Gaps = store.GetGaps(wanTotal, fromMs, toMs, includeRecovered: true),
            HasPerDeviceCounters = devices.Any(d => d.SourceKind == CounterKind.Device),
        };
    }
}
