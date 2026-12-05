using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Desktop.Pages;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, FrameworkElement> _pages = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _timer;
    private bool _forceClose;
    private bool _navigating;
    private int _tick;
    private string _bannerAction = string.Empty;

    public MainWindow()
    {
        InitializeComponent();
        FlowDirection = Loc.Flow;
        Title = AppInfo.ProductName + (AppState.SimulationMode ? "  -  SIMULATION" : string.Empty);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _timer.Tick += async (_, _) => await TickAsync();
        Loaded += async (_, _) =>
        {
            NavList.SelectedIndex = 0;
            await TickAsync();
            _timer.Start();
        };
        Closing += OnClosing;
    }

    public static MainWindow? Current => Application.Current.Windows.OfType<MainWindow>().FirstOrDefault();

    public void CloseForExit()
    {
        _forceClose = true;
        _timer.Stop();
        Close();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!_forceClose && AppState.Preferences.CloseToTray)
        {
            // Closing the dashboard never stops monitoring; the app stays in the notification area.
            e.Cancel = true;
            Hide();
            App.Instance.Tray?.Show(AppInfo.ProductName, Loc.T("Tray_StillRunning"), 0);
            return;
        }

        _timer.Stop();
    }

    private void NavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_navigating || NavList.SelectedItem is not ListBoxItem item || item.Tag is not string key)
        {
            return;
        }

        ShowPage(key, null);
    }

    public void Navigate(string key, object? parameter = null)
    {
        _navigating = true;
        try
        {
            foreach (var obj in NavList.Items)
            {
                if (obj is ListBoxItem li && li.Tag is string tag && tag == key)
                {
                    NavList.SelectedItem = li;
                    break;
                }
            }
        }
        finally
        {
            _navigating = false;
        }

        ShowPage(key, parameter);
    }

    private void ShowPage(string key, object? parameter)
    {
        var page = GetPage(key);
        if (page is DeviceDetailsPage details && parameter is long id)
        {
            details.DeviceId = id;
        }

        PageHost.Content = page;
        (page as IPage)?.Refresh();
    }

    private FrameworkElement GetPage(string key)
    {
        if (_pages.TryGetValue(key, out var existing))
        {
            return existing;
        }

        FrameworkElement page = key switch
        {
            "live" => new LiveTrafficPage(),
            "consumption" => new ConsumptionPage(),
            "devices" => new DevicesPage(),
            "device" => new DeviceDetailsPage(),
            "daily" => new DailyStatsPage(),
            "monthly" => new MonthlyStatsPage(),
            "reports" => new ReportsPage(),
            "prediction" => new PredictionPage(),
            "router" => new RouterConfigPage(),
            "service" => new ServicePage(),
            "alerts" => new AlertsPage(),
            "database" => new DatabasePage(),
            "settings" => new SettingsPage(),
            _ => new DashboardPage(),
        };
        _pages[key] = page;
        return page;
    }

    public void RefreshCurrentPage() => (PageHost.Content as IPage)?.Refresh();

    /// <summary>Called after language or theme changes: rebuild pages so all texts and charts update.</summary>
    public void RebuildPages()
    {
        var current = (NavList.SelectedItem as ListBoxItem)?.Tag as string ?? "dashboard";
        _pages.Clear();
        FlowDirection = Loc.Flow;
        ShowPage(current, null);
    }

    private async Task TickAsync()
    {
        _tick++;
        ServiceStatusDto? status;
        if (AppState.Portable is not null)
        {
            status = AppState.Portable.Host.Status.GetStatus();
            AppState.ServiceStatus = null;
        }
        else
        {
            status = await AppState.Service.GetStatusAsync();
            AppState.ServiceStatus = status;
        }

        UpdateChips(status);
        UpdateBanner(status);
        if (_tick % 2 == 0 && PageHost.Content is IPage { AutoRefresh: true } page && IsVisible)
        {
            try
            {
                page.Refresh();
            }
            catch (Exception)
            {
                // A failed refresh (e.g. database busy) is retried on the next tick.
            }
        }
    }

    private void UpdateChips(ServiceStatusDto? s)
    {
        if (s is null)
        {
            SetChip(RouterDot, RouterText, "Brush.Missing", Loc.T("Status_RouterUnknown"));
            SetChip(InternetDot, InternetText, "Brush.Missing", Loc.T("Status_InternetUnknown"));
        }
        else
        {
            SetChip(RouterDot, RouterText,
                s.RouterReachable && s.Authenticated ? "Brush.Good" : s.RouterReachable ? "Brush.Warn" : "Brush.Bad",
                s.RouterReachable && s.Authenticated ? Loc.T("Status_RouterOk") : s.RouterReachable ? Loc.T("Status_RouterNoLogin") : Loc.T("Status_RouterDown"));
            SetChip(InternetDot, InternetText,
                s.InternetConnected == true ? "Brush.Good" : s.InternetConnected == false ? "Brush.Bad" : "Brush.Missing",
                s.InternetConnected == true ? Loc.T("Status_InternetOk") : s.InternetConnected == false ? Loc.T("Status_InternetDown") : Loc.T("Status_InternetUnknown"));
        }

        string serviceText;
        string serviceBrush;
        if (AppState.SimulationMode)
        {
            serviceText = Loc.T("Status_Simulation");
            serviceBrush = "Brush.Recovered";
        }
        else if (AppState.Portable is not null)
        {
            serviceText = Loc.T("Status_Portable");
            serviceBrush = "Brush.Warn";
        }
        else if (s is not null)
        {
            serviceText = s.Paused ? Loc.T("Status_ServicePaused") : Loc.T("Status_ServiceRunning");
            serviceBrush = s.Paused ? "Brush.Warn" : "Brush.Good";
        }
        else
        {
            var state = SystemIntegration.QueryService();
            serviceText = state is null ? Loc.T("Status_ServiceNotInstalled") : Loc.T("Status_ServiceStopped");
            serviceBrush = "Brush.Bad";
        }

        SetChip(ServiceDot, ServiceText, serviceBrush, serviceText);
        SyncText.Text = Loc.T("Status_LastSync") + ": " + Fmt.Time(s?.LastSuccessUtc);
        var dbOk = s?.DatabaseOk ?? true;
        SetChip(DbDot, DbText, dbOk ? "Brush.Good" : "Brush.Bad", dbOk ? Loc.T("Status_DbOk") : Loc.T("Status_DbError"));
    }

    private static void SetChip(System.Windows.Shapes.Ellipse dot, TextBlock text, string brushKey, string value)
    {
        dot.Fill = ThemeManager.Brush(brushKey);
        text.Text = value;
    }

    private void UpdateBanner(ServiceStatusDto? s)
    {
        string? text = null;
        string? action = null;
        _bannerAction = string.Empty;
        Banner.Background = ThemeManager.Brush("Brush.Banner");

        if (AppState.SimulationMode)
        {
            text = Loc.T("Banner_Simulation");
            action = Loc.T("Banner_ExitSimulation");
            _bannerAction = "exit-sim";
            Banner.Background = ThemeManager.Brush("Brush.SimBanner");
        }
        else if (AppState.Portable is null && s is null)
        {
            var state = SystemIntegration.QueryService();
            if (state is null)
            {
                text = Loc.T("Banner_ServiceMissing");
                action = Loc.T("Banner_StartPortable");
                _bannerAction = "portable";
            }
            else
            {
                text = Loc.T("Banner_ServiceStopped");
                action = Loc.T("Banner_StartService");
                _bannerAction = "start-service";
            }
        }
        else if (s is not null && AppState.Portable is null && ServiceIsOutdated(s.ServiceVersion))
        {
            // An update that replaced the dashboard but not the service leaves the old service
            // running: its behaviour no longer matches what this window shows and explains.
            text = Loc.F("Banner_ServiceOutdated", s.ServiceVersion, AppInfo.BuildVersion);
        }
        else if (s is not null && !s.CredentialsConfigured)
        {
            text = Loc.T("Banner_NoCredentials");
            action = Loc.T("Banner_OpenRouter");
            _bannerAction = "router";
        }
        else if (s is not null && !string.IsNullOrEmpty(s.CredentialProblem))
        {
            text = Loc.F("Banner_CredentialUnreadable", s.CredentialProblem);
            action = Loc.T("Banner_OpenRouter");
            _bannerAction = "router";
        }
        else if (s is not null && s.ConsecutiveFailures >= 3 && !string.IsNullOrEmpty(s.LastError))
        {
            text = Loc.T("Banner_CollectionProblem") + " " + s.LastError;
            action = Loc.T("Banner_OpenRouter");
            _bannerAction = "router";
        }
        else if (s is not null && s.LastSuccessUtc is not null && string.IsNullOrEmpty(s.AccountingSource))
        {
            text = Loc.T("Banner_NoWanSource");
            action = Loc.T("Banner_OpenRouter");
            _bannerAction = "router";
        }
        else if (s?.WanCounterFrozenSinceUtc is { } frozen)
        {
            text = Loc.F("Banner_WanFrozen", frozen.ToLocalTime().ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        }

        Banner.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        BannerText.Text = text ?? string.Empty;
        BannerAction.Content = action ?? string.Empty;
        BannerAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>True when the running service was built from a different commit than this window.</summary>
    public static bool ServiceIsOutdated(string? serviceVersion) =>
        !string.IsNullOrEmpty(serviceVersion)
        && AppInfo.BuildVersion.Contains('+', StringComparison.Ordinal)
        && !string.Equals(serviceVersion, AppInfo.BuildVersion, StringComparison.OrdinalIgnoreCase);

    private async void BannerAction_Click(object sender, RoutedEventArgs e)
    {
        switch (_bannerAction)
        {
            case "exit-sim":
                App.Instance.Restart(false);
                break;
            case "portable":
                App.Instance.StartPortableCollection();
                break;
            case "start-service":
                await Task.Run(() => SystemIntegration.RunScElevated("start"));
                break;
            case "router":
                Navigate("router");
                break;
        }

        await TickAsync();
    }

    private async void LanguageButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Settings.Clone();
        settings.Ui.Language = Loc.IsArabic ? "en" : "ar";
        await AppState.SaveSettingsAsync(settings);
        Loc.Apply(settings.Ui.Language);
        App.Instance.RefreshLanguage();
        RebuildPages();
        await TickAsync();
    }

    private async void ThemeButton_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Settings.Clone();
        settings.Ui.Theme = ThemeManager.Current == "Dark" ? "Light" : "Dark";
        await AppState.SaveSettingsAsync(settings);
        ThemeManager.Apply(settings.Ui.Theme);
        RebuildPages();
        await TickAsync();
    }
}
