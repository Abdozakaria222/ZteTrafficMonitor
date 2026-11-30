using System;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows.Controls;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public partial class PredictionPage : UserControl, IPage
{
    public PredictionPage()
    {
        InitializeComponent();
    }

    public bool AutoRefresh => false;

    public void Refresh()
    {
        var settings = AppState.Settings;
        var usage = AppState.Usage.GetCurrentCycleUsage(settings);
        var today = AppState.Usage.Today;
        var history = AppState.Store.GetDaily(AppState.Store.WanTotalSourceId(), TimeUtil.DayKey(today.AddDays(-40)), TimeUtil.DayKey(today));
        var nowLocal = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, AppState.Store.Zone);
        var p = PredictionEngine.Predict(usage, history, today, nowLocal.TimeOfDay.TotalHours / 24.0);

        ExpectedText.Text = Fmt.Bytes(p.ExpectedCycleTotalBytes);
        ExpectedPctText.Text = p.QuotaBytes > 0
            ? Loc.F("Pred_OfPackageFmt", (p.ExpectedCycleTotalBytes * 100.0 / p.QuotaBytes).ToString("N0", CultureInfo.InvariantCulture))
            : Loc.T("Pred_NoPackage");
        RemainingText.Text = p.QuotaBytes <= 0 ? "-"
            : p.ExpectedRemainingBytes >= 0 ? Fmt.Bytes(p.ExpectedRemainingBytes)
            : Loc.F("Pred_OverFmt", Fmt.Bytes(-p.ExpectedRemainingBytes));
        ExhaustionText.Text = p.AlreadyExhausted
            ? Loc.F("Pred_ExhaustedOnFmt", p.ExhaustionDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-")
            : p.ExhaustionDate is { } date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Loc.T("Pred_NotExpected");
        AvgText.Text = Fmt.Bytes(p.AverageDailyBytes);
        RecentText.Text = p.RecentDaysUsed >= 3 ? Fmt.Bytes(p.RecentAverageDailyBytes) : "-";
        TrendText.Text = p.Trend switch
        {
            TrendDirection.Rising => Loc.F("Pred_RisingFmt", p.TrendPercentPerWeek.ToString("N0", CultureInfo.InvariantCulture)),
            TrendDirection.Falling => Loc.F("Pred_FallingFmt", Math.Abs(p.TrendPercentPerWeek).ToString("N0", CultureInfo.InvariantCulture)),
            TrendDirection.Stable => Loc.T("Pred_Stable"),
            _ => Loc.T("Pred_TrendUnknown"),
        };

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("Pred_ExplainUsed", Fmt.Bytes(p.UsedBytes), usage.ElapsedDays.ToString("N1", CultureInfo.InvariantCulture), p.DaysWithData));
        sb.AppendLine(Loc.F("Pred_ExplainAverage", Fmt.Bytes(p.AverageDailyBytes)));
        if (p.RecentDaysUsed >= 3)
        {
            sb.AppendLine(Loc.F("Pred_ExplainRecent", p.RecentDaysUsed, Fmt.Bytes(p.RecentAverageDailyBytes)));
        }

        sb.AppendLine(Loc.F("Pred_ExplainProjection", Fmt.Bytes(p.ProjectionDailyBytes), p.RemainingDays.ToString("N1", CultureInfo.InvariantCulture), Fmt.Bytes(p.ExpectedCycleTotalBytes)));
        if (p.QuotaBytes > 0 && p.ExhaustionDate is not null && !p.AlreadyExhausted)
        {
            sb.AppendLine(Loc.F("Pred_ExplainExhaustion", Fmt.Bytes(p.QuotaBytes - p.UsedBytes), Fmt.Bytes(p.ProjectionDailyBytes)));
        }

        sb.AppendLine(Loc.T("Pred_ExplainNoAi"));
        ExplanationText.Text = sb.ToString();

        ConfidenceText.Text = Loc.T("Pred_Confidence") + ": " + Loc.T("Conf_" + p.Confidence)
                              + (p.MissingPercent >= 1 ? "  ·  " + Loc.F("Pred_MissingFmt", p.MissingPercent.ToString("N1", CultureInfo.InvariantCulture)) : string.Empty);

        UnusualText.Text = p.UnusualDays.Count == 0
            ? Loc.T("Pred_NoUnusual")
            : string.Join("\n", p.UnusualDays.Select(u => Loc.F("Pred_UnusualFmt", u.Day, Fmt.Bytes(u.Bytes), Fmt.Bytes(u.TypicalBytes))));
    }
}
