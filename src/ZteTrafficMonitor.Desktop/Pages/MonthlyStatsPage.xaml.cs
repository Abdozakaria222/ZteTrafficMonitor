using System.Globalization;
using System.Linq;
using System.Windows.Controls;
using ZteTrafficMonitor.Desktop.Controls;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record CycleViewRow(string Cycle, string Down, string Up, string Accounted, string Package, string Used, string Remaining, string AvgDay, string Recovered, string Missing, string State);

public partial class MonthlyStatsPage : UserControl, IPage
{
    private bool _loading = true;

    public MonthlyStatsPage()
    {
        InitializeComponent();
        CountCombo.ItemsSource = new[] { "6", "12", "24" };
        CountCombo.SelectedIndex = 1;
        _loading = false;
    }

    public bool AutoRefresh => false;

    private void CountCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            Refresh();
        }
    }

    public void Refresh()
    {
        var count = CountCombo.SelectedIndex switch { 0 => 6, 2 => 24, _ => 12 };
        var history = AppState.Usage.GetHistory(AppState.Settings, count);
        var closed = AppState.Store.GetCycles().Where(c => c.ClosedMs is not null).Select(c => c.StartDay).ToHashSet();

        CyclesGrid.ItemsSource = history.Select(u => new CycleViewRow(
            u.Period.ToString(),
            Fmt.Bytes(u.DownloadBytes),
            Fmt.Bytes(u.UploadBytes),
            Fmt.Bytes(u.AccountedBytes),
            u.QuotaBytes > 0 ? Fmt.Bytes(u.QuotaBytes) : "-",
            u.QuotaBytes > 0 ? Fmt.Percent(u.PercentUsed) : "-",
            u.QuotaBytes > 0 ? Fmt.Bytes(u.RemainingBytes) : "-",
            Fmt.Bytes(u.AverageDailyBytes),
            u.RecoveredBytes > 0 ? Fmt.Bytes(u.RecoveredBytes) : "-",
            u.MissingSeconds > 0 ? Fmt.Duration(u.MissingSeconds) : "-",
            u.IsCurrent ? Loc.T("Monthly_Current") : closed.Contains(u.Period.StartKey) ? Loc.T("Monthly_Closed") : Loc.T("Monthly_Past"))).ToList();

        var ordered = history.AsEnumerable().Reverse().ToList();
        Chart.Formatter = PageHelpers.UnitFormatter();
        Chart.EmptyText = Loc.T("Common_NoData");
        Chart.SetData(ordered.Select(u => u.Period.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToList(), new[]
        {
            new ChartSeries(Loc.T("Common_Download"), "Brush.Download", ordered.Select(u => PageHelpers.InUnit(u.DownloadBytes)).ToList()),
            new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", ordered.Select(u => PageHelpers.InUnit(u.UploadBytes)).ToList()),
        });
    }
}
