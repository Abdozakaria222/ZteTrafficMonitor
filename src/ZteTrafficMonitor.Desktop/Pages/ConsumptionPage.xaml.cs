using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record QualityRow(string Category, string Down, string Up, string Total, string Meaning);

public sealed record SourceTotalRow(string Name, string Kind, string Down, string Up, string Total, long TotalBytes, string Accounting);

public partial class ConsumptionPage : UserControl, IPage
{
    private bool _loading = true;
    private DisplayUnit _unit;

    public ConsumptionPage()
    {
        InitializeComponent();
        _unit = AppState.Settings.Ui.Unit;
        PeriodCombo.ItemsSource = new[] { Loc.T("Period_Cycle"), Loc.T("Period_Today"), Loc.T("Period_7"), Loc.T("Period_30"), Loc.T("Period_Custom") };
        PeriodCombo.SelectedIndex = 0;
        UnitCombo.ItemsSource = new[] { "MB", "GB", "GiB" };
        UnitCombo.SelectedIndex = (int)_unit;
        _loading = false;
        SetRange();
    }

    public bool AutoRefresh => false;

    private void SetRange()
    {
        var today = AppState.Usage.Today;
        var cycle = AppState.Usage.CurrentPeriod(AppState.Settings);
        (DateOnly from, DateOnly to) = PeriodCombo.SelectedIndex switch
        {
            1 => (today, today),
            2 => (today.AddDays(-6), today),
            3 => (today.AddDays(-29), today),
            4 => (FromPicker.SelectedDate is { } f ? DateOnly.FromDateTime(f) : cycle.Start, ToPicker.SelectedDate is { } t ? DateOnly.FromDateTime(t) : today),
            _ => (cycle.Start, cycle.End),
        };
        FromPicker.SelectedDate = from.ToDateTime(TimeOnly.MinValue);
        ToPicker.SelectedDate = to.ToDateTime(TimeOnly.MinValue);
        var custom = PeriodCombo.SelectedIndex == 4;
        FromPicker.IsEnabled = custom;
        ToPicker.IsEnabled = custom;
    }

    private void PeriodCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SetRange();
        Refresh();
    }

    private void UnitCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || UnitCombo.SelectedIndex < 0)
        {
            return;
        }

        _unit = (DisplayUnit)UnitCombo.SelectedIndex;
        Refresh();
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Refresh();

    private string F(long bytes) => Fmt.BytesIn(bytes, _unit);

    public void Refresh()
    {
        var from = FromPicker.SelectedDate is { } fromDate ? DateOnly.FromDateTime(fromDate) : AppState.Usage.Today;
        var to = ToPicker.SelectedDate is { } toDate ? DateOnly.FromDateTime(toDate) : AppState.Usage.Today;
        if (to < from)
        {
            (from, to) = (to, from);
        }

        var store = AppState.Store;
        var fromKey = TimeUtil.DayKey(from);
        var toKey = TimeUtil.DayKey(to);
        var wanTotal = store.WanTotalSourceId();
        var totals = store.GetTotals(wanTotal, fromKey, toKey);
        var countUpload = AppState.Settings.Billing.CountUpload;

        DownText.Text = F(totals.DownloadBytes);
        UpText.Text = F(totals.UploadBytes);
        CombinedText.Text = F(totals.CombinedBytes);
        AccountedText.Text = F(totals.Accounted(countUpload));
        ModeText.Text = countUpload ? Loc.T("Mode_Both") : Loc.T("Mode_Down");

        var fromMs = TimeUtil.LocalDayStartMs(from, store.Zone);
        var toMs = Math.Min(TimeUtil.LocalDayStartMs(to.AddDays(1), store.Zone), TimeUtil.ToMs(DateTimeOffset.UtcNow));
        var missing = store.GetMissingSeconds(wanTotal, fromMs, toMs);
        var measured = totals.Get(DataQuality.Measured);
        var recovered = totals.Get(DataQuality.Recovered);
        var perDeviceEstimated = store.GetDeviceUsage(fromKey, toKey).Where(d => d.SourceKind == CounterKind.EstimatedDevice).ToList();
        QualityGrid.ItemsSource = new List<QualityRow>
        {
            new(Fmt.Quality(DataQuality.Measured), F(measured.Down), F(measured.Up), F(measured.Down + measured.Up), Loc.T("Quality_MeasuredMeaning")),
            new(Fmt.Quality(DataQuality.Recovered), F(recovered.Down), F(recovered.Up), F(recovered.Down + recovered.Up), Loc.T("Quality_RecoveredMeaning")),
            new(Fmt.Quality(DataQuality.Estimated), F(perDeviceEstimated.Sum(x => x.DownloadBytes)), F(perDeviceEstimated.Sum(x => x.UploadBytes)), F(perDeviceEstimated.Sum(x => x.TotalBytes)), Loc.T("Quality_EstimatedMeaning")),
            new(Fmt.Quality(DataQuality.Missing), "-", "-", Fmt.Duration(missing), Loc.T("Quality_MissingMeaning")),
        };

        var accounting = store.GetValue("state.accounting_source");
        var rows = new List<SourceTotalRow>();
        foreach (var s in store.GetSources().Where(s => s.Kind is CounterKind.Wan or CounterKind.LanPort or CounterKind.WlanSsid or CounterKind.LocalAdapter))
        {
            var sourceTotals = store.GetTotals(s.Id, fromKey, toKey);
            var name = s.Key == AppInfo.WanTotalSourceKey ? Loc.T("Cons_WanTotal") : (s.DisplayName ?? s.Key);
            var role = s.Key == AppInfo.WanTotalSourceKey ? Loc.T("Cons_RoleTotal")
                : s.Key == accounting ? Loc.T("Cons_RolePrimary")
                : s.Kind == CounterKind.Wan ? Loc.T("Cons_RoleValidation")
                : Loc.T("Cons_RoleLocal");
            rows.Add(new SourceTotalRow(name, Loc.T("SourceKind_" + s.Kind), F(sourceTotals.DownloadBytes), F(sourceTotals.UploadBytes), F(sourceTotals.CombinedBytes), sourceTotals.CombinedBytes, role));
        }

        SourcesGrid.ItemsSource = rows;
    }
}
