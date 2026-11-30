using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record DayRow(string Day, string Down, string Up, string Total, long DownBytes, long UpBytes, long TotalBytes, string Recovered, string Note);

public partial class DailyStatsPage : UserControl, IPage
{
    public DailyStatsPage()
    {
        InitializeComponent();
        SetCycle();
    }

    public bool AutoRefresh => false;

    private void SetCycle()
    {
        var cycle = AppState.Usage.CurrentPeriod(AppState.Settings);
        FromPicker.SelectedDate = cycle.Start.ToDateTime(TimeOnly.MinValue);
        ToPicker.SelectedDate = AppState.Usage.Today.ToDateTime(TimeOnly.MinValue);
    }

    private void Cycle_Click(object sender, RoutedEventArgs e)
    {
        SetCycle();
        Refresh();
    }

    private void Last30_Click(object sender, RoutedEventArgs e)
    {
        var today = AppState.Usage.Today;
        FromPicker.SelectedDate = today.AddDays(-29).ToDateTime(TimeOnly.MinValue);
        ToPicker.SelectedDate = today.ToDateTime(TimeOnly.MinValue);
        Refresh();
    }

    private void Apply_Click(object sender, RoutedEventArgs e) => Refresh();

    public void Refresh()
    {
        var today = AppState.Usage.Today;
        var from = FromPicker.SelectedDate is { } fromDate ? DateOnly.FromDateTime(fromDate) : today;
        var to = ToPicker.SelectedDate is { } toDate ? DateOnly.FromDateTime(toDate) : today;
        if (to < from)
        {
            (from, to) = (to, from);
        }

        var countUpload = AppState.Settings.Billing.CountUpload;
        var period = new BillingPeriod(from, to);
        var rows = UsageService.FillDays(
            AppState.Store.GetDaily(AppState.Store.WanTotalSourceId(), period.StartKey, period.EndKey),
            period,
            to < today ? to : today);

        PageHelpers.SetDailyChart(Chart, rows, shortLabels: rows.Count <= 40);

        var withData = rows.Where(r => r.DownloadBytes + r.UploadBytes > 0 && TimeUtil.ParseDay(r.Day) < today).ToList();
        long Acc(Data.DailyUsageRow r) => r.DownloadBytes + (countUpload ? r.UploadBytes : 0);
        var highest = withData.OrderByDescending(Acc).FirstOrDefault();
        var lowest = withData.OrderBy(Acc).FirstOrDefault();
        HighestText.Text = highest is null ? "-" : Fmt.Bytes(Acc(highest)) + "  (" + highest.Day + ")";
        LowestText.Text = lowest is null ? "-" : Fmt.Bytes(Acc(lowest)) + "  (" + lowest.Day + ")";
        AverageText.Text = withData.Count == 0 ? "-" : Fmt.Bytes((long)withData.Average(Acc));

        DaysGrid.ItemsSource = rows.AsEnumerable().Reverse().Select(r => new DayRow(
            r.Day,
            Fmt.Bytes(r.DownloadBytes),
            Fmt.Bytes(r.UploadBytes),
            Fmt.Bytes(r.DownloadBytes + r.UploadBytes),
            r.DownloadBytes,
            r.UploadBytes,
            r.DownloadBytes + r.UploadBytes,
            r.RecoveredBytes > 0 ? Fmt.Bytes(r.RecoveredBytes) : string.Empty,
            r.DownloadBytes + r.UploadBytes == 0 ? Loc.T("Daily_NoData") : r.RecoveredBytes > 0 ? Loc.T("Daily_HasRecovered") : string.Empty)).ToList();
    }
}
