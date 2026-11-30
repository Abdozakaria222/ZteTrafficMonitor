using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Desktop.Services;
using ZteTrafficMonitor.RouterIntegration.Vendors;

namespace ZteTrafficMonitor.Desktop.Pages;

public partial class SettingsPage : UserControl, IPage
{
    public SettingsPage()
    {
        InitializeComponent();
        LanguageCombo.ItemsSource = new[] { "English", "العربية" };
        ThemeCombo.ItemsSource = new[] { Loc.T("Set_Light"), Loc.T("Set_Dark") };
        UnitCombo.ItemsSource = new[] { "MB", "GB", "GiB" };
        QuotaUnitCombo.ItemsSource = new[] { "MB", "GB", "GiB" };
        ReportFormatCombo.ItemsSource = new[] { "Excel (.xlsx)", "CSV", "PDF" };
        LoadSettings();
    }

    public bool AutoRefresh => false;

    public void Refresh()
    {
        SimulationButton.Content = AppState.SimulationMode ? Loc.T("Set_ExitSimulation") : Loc.T("Set_EnterSimulation");
        GenerateButton.Visibility = AppState.SimulationMode ? Visibility.Visible : Visibility.Collapsed;
        VendorStatusText.Text = AppState.Vendors.Count > 0 ? Loc.F("Set_VendorsLoadedFmt", AppState.Vendors.Count) : Loc.T("Set_VendorsMissing");
    }

    private void LoadSettings()
    {
        var s = AppState.Settings;
        LanguageCombo.SelectedIndex = s.Ui.Language == "ar" ? 1 : 0;
        ThemeCombo.SelectedIndex = s.Ui.Theme == "Dark" ? 1 : 0;
        UnitCombo.SelectedIndex = (int)s.Ui.Unit;
        CloseToTrayCheck.IsChecked = AppState.Preferences.CloseToTray;
        QuotaBox.Text = s.Billing.QuotaValue.ToString("0.###", CultureInfo.InvariantCulture);
        QuotaUnitCombo.SelectedIndex = (int)s.Billing.QuotaUnit;
        AutoCycleCheck.IsChecked = s.Billing.AutomaticMonthlyCycle;
        StartDayBox.Text = s.Billing.CycleStartDay.ToString(CultureInfo.InvariantCulture);
        CustomStartPicker.SelectedDate = s.Billing.CustomStart?.ToDateTime(TimeOnly.MinValue);
        CustomEndPicker.SelectedDate = s.Billing.CustomEnd?.ToDateTime(TimeOnly.MinValue);
        BothRadio.IsChecked = s.Billing.CountUpload;
        DownRadio.IsChecked = !s.Billing.CountUpload;
        MaxMbpsBox.Text = s.Collection.MaxPlausibleMbps.ToString(CultureInfo.InvariantCulture);
        ProbeCheck.IsChecked = s.Collection.InternetProbeEnabled;
        AutoReportCheck.IsChecked = s.Reports.AutoCycleReport;
        ReportFormatCombo.SelectedIndex = s.Reports.AutoReportFormat switch { "csv" => 1, "pdf" => 2, _ => 0 };
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Settings.Clone();
        var languageChanged = false;
        var themeChanged = false;

        var language = LanguageCombo.SelectedIndex == 1 ? "ar" : "en";
        languageChanged = language != settings.Ui.Language;
        settings.Ui.Language = language;
        var theme = ThemeCombo.SelectedIndex == 1 ? "Dark" : "Light";
        themeChanged = theme != settings.Ui.Theme;
        settings.Ui.Theme = theme;
        settings.Ui.Unit = (DisplayUnit)Math.Max(0, UnitCombo.SelectedIndex);

        if (double.TryParse(QuotaBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var quota) && quota >= 0)
        {
            settings.Billing.QuotaValue = quota;
        }

        settings.Billing.QuotaUnit = (DisplayUnit)Math.Max(0, QuotaUnitCombo.SelectedIndex);
        settings.Billing.AutomaticMonthlyCycle = AutoCycleCheck.IsChecked == true;
        if (int.TryParse(StartDayBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var day))
        {
            settings.Billing.CycleStartDay = day;
        }

        settings.Billing.CustomStart = CustomStartPicker.SelectedDate is { } cs ? DateOnly.FromDateTime(cs) : null;
        settings.Billing.CustomEnd = CustomEndPicker.SelectedDate is { } ce ? DateOnly.FromDateTime(ce) : null;
        if (!settings.Billing.AutomaticMonthlyCycle && (settings.Billing.CustomStart is null || settings.Billing.CustomEnd is null || settings.Billing.CustomEnd < settings.Billing.CustomStart))
        {
            MessageBox.Show(Loc.T("Set_CustomInvalid"), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        settings.Billing.CountUpload = BothRadio.IsChecked == true;
        if (int.TryParse(MaxMbpsBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var mbps))
        {
            settings.Collection.MaxPlausibleMbps = mbps;
        }

        settings.Collection.InternetProbeEnabled = ProbeCheck.IsChecked == true;
        settings.Reports.AutoCycleReport = AutoReportCheck.IsChecked == true;
        settings.Reports.AutoReportFormat = ReportFormatCombo.SelectedIndex switch { 1 => "csv", 2 => "pdf", _ => "xlsx" };

        AppState.Preferences.CloseToTray = CloseToTrayCheck.IsChecked == true;
        AppState.Preferences.Save();

        await AppState.SaveSettingsAsync(settings);
        AppState.Usage.EnsureCycles(AppState.Settings);
        SavedText.Text = Loc.T("Common_Saved");

        if (themeChanged)
        {
            ThemeManager.Apply(settings.Ui.Theme);
        }

        if (languageChanged)
        {
            Loc.Apply(settings.Ui.Language);
            App.Instance.RefreshLanguage();
        }

        if (themeChanged || languageChanged)
        {
            MainWindow.Current?.RebuildPages();
        }
    }

    private async void DownloadVendors_Click(object sender, RoutedEventArgs e)
    {
        VendorStatusText.Text = Loc.T("Set_Downloading");
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("ZteTrafficMonitor/1.0");
            var csv = await http.GetStringAsync(OuiVendorLookup.RegistryUrl);
            if (!csv.StartsWith("Registry", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Unexpected file format.");
            }

            Directory.CreateDirectory(AppPaths.DataDir);
            await File.WriteAllTextAsync(AppPaths.OuiFile, csv);
            AppState.ReloadVendors();
            AppState.Store.UpdateMissingVendors(AppState.VendorLookup);
            await AppState.Service.CommandAsync(IpcCommands.ReloadSettings);
            Refresh();
        }
        catch (Exception ex)
        {
            VendorStatusText.Text = Loc.T("Set_DownloadFailed") + " " + ex.GetBaseException().Message;
        }
    }

    private void Simulation_Click(object sender, RoutedEventArgs e) => App.Instance.Restart(!AppState.SimulationMode);

    private async void Generate_Click(object sender, RoutedEventArgs e)
    {
        if (!AppState.SimulationMode)
        {
            return;
        }

        if (MessageBox.Show(Loc.T("Set_GenerateConfirm"), AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        GenerateButton.IsEnabled = false;
        var progress = new Progress<int>(p => SimStatusText.Text = Loc.T("Set_Generating") + " " + p.ToString(CultureInfo.InvariantCulture) + "%");
        try
        {
            AppState.Portable?.Stop();
            AppState.Portable = null;
            var db = AppState.Database;
            TrafficDatabase.ReleaseAllConnections();
            foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
            {
                if (File.Exists(db.FilePath + suffix))
                {
                    File.Delete(db.FilePath + suffix);
                }
            }

            db.Initialize();
            AppState.Store.SaveSettings(AppState.Settings);
            var settings = AppState.Settings;
            await Task.Run(() => SimulationHistoryGenerator.Generate(AppState.Store, settings, 45, progress, CancellationToken.None));
            AppState.Usage.EnsureCycles(AppState.Settings);
            SimStatusText.Text = Loc.T("Set_Generated");
        }
        catch (Exception ex)
        {
            SimStatusText.Text = ex.GetBaseException().Message;
        }
        finally
        {
            AppState.Portable = PortableCollector.CreateSimulation(AppState.Store, () => AppState.Settings);
            AppState.Portable.Start();
            GenerateButton.IsEnabled = true;
        }
    }
}
