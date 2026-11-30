using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record AlertViewRow(long Id, string Time, string Severity, string Title, string Message, string Read);

public partial class AlertsPage : UserControl, IPage
{
    public AlertsPage()
    {
        InitializeComponent();
        LoadSettings();
    }

    public bool AutoRefresh => true;

    private void LoadSettings()
    {
        var a = AppState.Settings.Alerts;
        UsageCheck.IsChecked = a.UsageAlerts;
        ThresholdsBox.Text = string.Join(", ", a.UsageThresholds);
        UnusualCheck.IsChecked = a.UnusualConsumption;
        SpikeCheck.IsChecked = a.TrafficSpike;
        SpikeBox.Text = a.SpikeMultiplier.ToString("0.#", CultureInfo.InvariantCulture);
        DeviceQuotaCheck.IsChecked = a.DeviceQuota;
        NewDeviceCheck.IsChecked = a.NewDevice;
        UnknownDeviceCheck.IsChecked = a.UnknownDevice;
        RouterCheck.IsChecked = a.RouterDisconnected;
        InternetCheck.IsChecked = a.InternetDisconnected;
        MonitoringCheck.IsChecked = a.MonitoringStopped;
        DatabaseCheck.IsChecked = a.DatabaseError;
        DesktopCheck.IsChecked = a.DesktopNotifications;
    }

    public void Refresh()
    {
        var unreadOnly = UnreadOnlyCheck.IsChecked == true;
        AlertsGrid.ItemsSource = AppState.Store.GetAlerts(500, unreadOnly)
            .Select(a => new AlertViewRow(a.Id, Fmt.Time(a.CreatedMs), Fmt.Severity(a.Severity), a.Title, a.Message, a.Acknowledged ? "✓" : string.Empty))
            .ToList();
    }

    private void UnreadOnly_Click(object sender, RoutedEventArgs e) => Refresh();

    private void Ack_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in AlertsGrid.SelectedItems.OfType<AlertViewRow>().ToList())
        {
            AppState.Store.AcknowledgeAlert(row.Id);
        }

        Refresh();
    }

    private void AckAll_Click(object sender, RoutedEventArgs e)
    {
        AppState.Store.AcknowledgeAllAlerts();
        Refresh();
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        var settings = AppState.Settings.Clone();
        var a = settings.Alerts;
        a.UsageAlerts = UsageCheck.IsChecked == true;
        a.UsageThresholds = ThresholdsBox.Text
            .Split(new[] { ',', ';', ' ', '،' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => int.TryParse(t.Trim().TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : -1)
            .Where(v => v > 0)
            .ToList();
        a.UnusualConsumption = UnusualCheck.IsChecked == true;
        a.TrafficSpike = SpikeCheck.IsChecked == true;
        if (double.TryParse(SpikeBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var mult))
        {
            a.SpikeMultiplier = mult;
        }

        a.DeviceQuota = DeviceQuotaCheck.IsChecked == true;
        a.NewDevice = NewDeviceCheck.IsChecked == true;
        a.UnknownDevice = UnknownDeviceCheck.IsChecked == true;
        a.RouterDisconnected = RouterCheck.IsChecked == true;
        a.InternetDisconnected = InternetCheck.IsChecked == true;
        a.MonitoringStopped = MonitoringCheck.IsChecked == true;
        a.DatabaseError = DatabaseCheck.IsChecked == true;
        a.DesktopNotifications = DesktopCheck.IsChecked == true;
        await AppState.SaveSettingsAsync(settings);
        LoadSettings();
        SavedText.Text = Loc.T("Common_Saved");
    }
}
