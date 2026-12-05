using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record EventViewRow(string Time, string Kind, string Detail);

public partial class ServicePage : UserControl, IPage
{
    public ServicePage()
    {
        InitializeComponent();
        IntervalBox.Text = AppState.Settings.Collection.IntervalSeconds.ToString(CultureInfo.InvariantCulture);
        StartupCheck.IsChecked = SystemIntegration.IsStartWithWindowsEnabled();
    }

    public bool AutoRefresh => true;

    public void Refresh()
    {
        var installed = SystemIntegration.QueryService();
        InstalledText.Text = Loc.T("Svc_Installed") + ": " + (installed is null ? Loc.T("Common_No") : installed.Value.ToString());
        var status = PageHelpers.CurrentStatus();
        ModeText.Text = Loc.T("Svc_Mode") + ": " + (AppState.SimulationMode ? Loc.T("Status_Simulation")
            : AppState.Portable is not null ? Loc.T("Status_Portable")
            : status is null ? Loc.T("Status_ServiceStopped") : Loc.T("Status_ServiceRunning"))
            + (status is null ? string.Empty : "   (" + Loc.T("Svc_Versions") + ": " + status.ServiceVersion + " / " + AppInfo.BuildVersion + ")");
        StartedText.Text = Loc.T("Svc_Started") + ": " + Fmt.Time(status?.StartedUtc);
        LastAttemptText.Text = Loc.T("Svc_LastAttempt") + ": " + Fmt.Time(status?.LastAttemptUtc);
        LastSuccessText.Text = Loc.T("Status_LastSync") + ": " + Fmt.Time(status?.LastSuccessUtc);
        FailuresText.Text = Loc.T("Svc_Failures") + ": " + (status?.ConsecutiveFailures ?? 0).ToString(CultureInfo.InvariantCulture)
                            + (status?.Paused == true ? "   (" + Loc.T("Status_ServicePaused") + " → " + Fmt.Time(status.PausedUntilUtc) + ")" : string.Empty);
        LeaseText.Text = Loc.T("Svc_Lease") + ": " + (status?.LeaseOwner ?? AppState.Store.GetLease()?.Owner ?? "-");
        UptimeText.Text = Loc.T("Svc_RouterUptime") + ": " + (status?.RouterUptimeSeconds is { } up ? Fmt.Duration(up) : "-");
        ErrorText.Text = string.IsNullOrEmpty(status?.LastError) ? string.Empty : Loc.T("Svc_LastError") + ": " + status!.LastError;
        PortableButton.Visibility = AppState.Portable is null && !AppState.SimulationMode ? Visibility.Visible : Visibility.Collapsed;

        EventsGrid.ItemsSource = AppState.Store.GetEvents(300)
            .Select(e => new EventViewRow(Fmt.Time(e.TimestampMs), e.Kind, e.Detail ?? string.Empty))
            .ToList();
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        if (SystemIntegration.QueryService() is null)
        {
            MessageBox.Show(Loc.T("Svc_NotInstalledInfo"), AppInfo.ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (AppState.Portable is not null && !AppState.SimulationMode)
        {
            // Hand collection over to the service; the database lease prevents any overlap.
            App.Instance.StopPortableCollection();
        }

        await Task.Run(() => SystemIntegration.RunScElevated("start"));
        Refresh();
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Loc.T("Svc_StopConfirm"), AppInfo.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        await Task.Run(() => SystemIntegration.RunScElevated("stop"));
        Refresh();
    }

    private async void CollectNow_Click(object sender, RoutedEventArgs e)
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.TriggerNow();
        }
        else
        {
            await AppState.Service.CommandAsync(IpcCommands.CollectNow);
        }

        await Task.Delay(1500);
        Refresh();
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.Pause(TimeSpan.FromMinutes(15));
        }
        else
        {
            await AppState.Service.CommandAsync(IpcCommands.PauseCollection, new PausePayload { Minutes = 15 });
        }

        Refresh();
    }

    private async void Resume_Click(object sender, RoutedEventArgs e)
    {
        if (AppState.Portable is not null)
        {
            AppState.Portable.Host.Resume();
        }
        else
        {
            await AppState.Service.CommandAsync(IpcCommands.ResumeCollection);
        }

        Refresh();
    }

    private void Portable_Click(object sender, RoutedEventArgs e)
    {
        App.Instance.StartPortableCollection();
        Refresh();
    }

    private async void SaveInterval_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(IntervalBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds))
        {
            return;
        }

        var settings = AppState.Settings.Clone();
        settings.Collection.IntervalSeconds = Math.Clamp(seconds, 10, 300);
        await AppState.SaveSettingsAsync(settings);
        IntervalBox.Text = AppState.Settings.Collection.IntervalSeconds.ToString(CultureInfo.InvariantCulture);
        Refresh();
    }

    private void StartupCheck_Click(object sender, RoutedEventArgs e)
    {
        SystemIntegration.SetStartWithWindows(StartupCheck.IsChecked == true);
    }
}
