using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Desktop.Services;
using ZteTrafficMonitor.Reporting;

namespace ZteTrafficMonitor.Desktop.Pages;

public partial class ReportsPage : UserControl, IPage
{
    private string? _lastFolder;

    public ReportsPage()
    {
        InitializeComponent();
        LanguageCombo.ItemsSource = new[] { "English", "العربية" };
        LanguageCombo.SelectedIndex = Loc.IsArabic ? 1 : 0;
        SetRange(AppState.Usage.CurrentPeriod(AppState.Settings));
    }

    public bool AutoRefresh => false;

    private string ReportLanguage => LanguageCombo.SelectedIndex == 1 ? "ar" : "en";

    private (DateOnly From, DateOnly To) Range()
    {
        var today = AppState.Usage.Today;
        var from = FromPicker.SelectedDate is { } fromDate ? DateOnly.FromDateTime(fromDate) : today;
        var to = ToPicker.SelectedDate is { } toDate ? DateOnly.FromDateTime(toDate) : today;
        return to < from ? (to, from) : (from, to);
    }

    private void SetRange(BillingPeriod period)
    {
        FromPicker.SelectedDate = period.Start.ToDateTime(TimeOnly.MinValue);
        ToPicker.SelectedDate = period.End.ToDateTime(TimeOnly.MinValue);
        Refresh();
    }

    private void ThisCycle_Click(object sender, RoutedEventArgs e) => SetRange(AppState.Usage.CurrentPeriod(AppState.Settings));

    private void LastCycle_Click(object sender, RoutedEventArgs e) =>
        SetRange(BillingCycleCalculator.Previous(AppState.Usage.CurrentPeriod(AppState.Settings), AppState.Settings.Billing));

    private void Last30_Click(object sender, RoutedEventArgs e)
    {
        var today = AppState.Usage.Today;
        SetRange(new BillingPeriod(today.AddDays(-29), today));
    }

    private void ThisYear_Click(object sender, RoutedEventArgs e)
    {
        var today = AppState.Usage.Today;
        SetRange(new BillingPeriod(new DateOnly(today.Year, 1, 1), today));
    }

    private void Dates_Changed(object? sender, SelectionChangedEventArgs e) => Refresh();

    public void Refresh()
    {
        if (PreviewText is null)
        {
            return;
        }

        try
        {
            var (from, to) = Range();
            var report = ReportBuilder.Build(AppState.Store, AppState.Usage, AppState.Settings, from, to, ReportLanguage);
            PreviewText.Text =
                Loc.T("Common_Period") + ": " + TimeUtil.DayKey(from) + " .. " + TimeUtil.DayKey(to) + "\n"
                + Loc.T("Common_Download") + ": " + Fmt.Bytes(report.DownloadBytes) + "    " + Loc.T("Common_Upload") + ": " + Fmt.Bytes(report.UploadBytes) + "\n"
                + Loc.T("Cons_Accounted") + ": " + Fmt.Bytes(report.AccountedBytes) + "\n"
                + Loc.T("Quality_Recovered") + ": " + Fmt.Bytes(report.RecoveredBytes) + "    " + Loc.T("Quality_Missing") + ": " + Fmt.Duration(report.MissingSeconds) + "\n"
                + Loc.T("Rep_Days") + ": " + report.Daily.Count.ToString(CultureInfo.InvariantCulture) + "    " + Loc.T("Rep_Devices") + ": " + report.Devices.Count.ToString(CultureInfo.InvariantCulture)
                + "    " + Loc.T("Rep_Gaps") + ": " + report.Gaps.Count.ToString(CultureInfo.InvariantCulture)
                + (report.IsSimulation ? "\n" + Loc.T("Banner_Simulation") : string.Empty);
        }
        catch (Exception ex)
        {
            PreviewText.Text = ex.Message;
        }
    }

    private async Task ExportAsync(string extension, string filter, Action<UsageReport, string> writer)
    {
        var (from, to) = Range();
        var dialog = new SaveFileDialog
        {
            Filter = filter,
            FileName = "internet-usage-" + TimeUtil.DayKey(from) + "_" + TimeUtil.DayKey(to) + (AppState.SimulationMode ? "-SIMULATION" : string.Empty) + extension,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        StatusText.Text = Loc.T("Rep_Working");
        var language = ReportLanguage;
        var path = dialog.FileName;
        try
        {
            await Task.Run(() =>
            {
                var report = ReportBuilder.Build(AppState.Store, AppState.Usage, AppState.Settings, from, to, language);
                writer(report, path);
            });
            _lastFolder = Path.GetDirectoryName(path);
            StatusText.Text = Loc.T("Rep_Saved") + " " + path;
            SystemIntegration.OpenFile(path);
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.T("Rep_Failed") + " " + ex.GetBaseException().Message;
        }
    }

    private async void Xlsx_Click(object sender, RoutedEventArgs e) =>
        await ExportAsync(".xlsx", "Excel (*.xlsx)|*.xlsx", XlsxReportExporter.Write);

    private async void Csv_Click(object sender, RoutedEventArgs e) =>
        await ExportAsync(".csv", "CSV (*.csv)|*.csv", CsvReportExporter.Write);

    private async void Pdf_Click(object sender, RoutedEventArgs e) =>
        await ExportAsync(".pdf", "PDF (*.pdf)|*.pdf", PdfReportExporter.Write);

    private void OpenFolder_Click(object sender, RoutedEventArgs e) =>
        SystemIntegration.OpenFolder(_lastFolder ?? AppPaths.ReportDir);
}
