using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Desktop.Controls;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record IpRow(string Ip, string First, string Last);

public sealed record SessionViewRow(string Connected, string Disconnected, string Duration, string Ip);

public partial class DeviceDetailsPage : UserControl, IPage
{
    private static long? _lastDeviceId;

    public DeviceDetailsPage()
    {
        InitializeComponent();
    }

    public long? DeviceId
    {
        get => _lastDeviceId;
        set => _lastDeviceId = value;
    }

    public bool AutoRefresh => false;

    public void Refresh()
    {
        var device = DeviceId is { } id ? AppState.Store.GetDevice(id) : null;
        EmptyCard.Visibility = device is null ? Visibility.Visible : Visibility.Collapsed;
        DetailsPanel.Visibility = device is null ? Visibility.Collapsed : Visibility.Visible;
        if (device is null)
        {
            TitleText.Text = Loc.T("Nav_DeviceDetails");
            return;
        }

        TitleText.Text = device.DisplayName;
        MacText.Text = Loc.T("Col_Mac") + ": " + device.Mac;
        VendorText.Text = Loc.T("Col_Vendor") + ": " + (device.Vendor ?? Loc.T("Det_VendorUnknown"));
        StatusText.Text = Loc.T("Det_Status") + ": " + (device.Online ? Loc.T("Filter_Online") : Loc.T("Filter_Offline"))
                          + (device.IsKnown ? "  ·  " + Loc.T("Det_Known") : "  ·  " + Loc.T("Det_NotKnown"));
        IpText.Text = "IPv4: " + (device.LastIPv4 ?? "-");
        Ipv6Text.Text = "IPv6: " + (device.LastIPv6 ?? "-");
        ConnText.Text = Loc.T("Col_Connection") + ": " + Fmt.Connection(device.Connection) + (device.InterfaceName is null ? string.Empty : " (" + device.InterfaceName + ")");
        FirstSeenText.Text = Loc.T("Col_FirstSeen") + ": " + Fmt.Time(device.FirstSeenMs);
        LastSeenText.Text = Loc.T("Col_LastSeen") + ": " + Fmt.Time(device.LastSeenMs);
        QuotaText.Text = Loc.T("Dev_Quota") + ": " + (device.QuotaBytes is > 0 ? Fmt.Bytes(device.QuotaBytes.Value) : Loc.T("Common_NotSet"));
        RandomText.Text = device.RandomizedMac ? Loc.T("Det_RandomMac") : string.Empty;

        var cycle = AppState.Usage.CurrentPeriod(AppState.Settings);
        var todayKey = TimeUtil.DayKey(AppState.Usage.Today);
        var cycleUsage = PageHelpers.DeviceUsage(cycle.StartKey, cycle.EndKey);
        var todayUsage = PageHelpers.DeviceUsage(todayKey, todayKey);
        var allUsage = PageHelpers.DeviceUsage("0000-01-01", "9999-12-31");
        cycleUsage.TryGetValue(device.Id, out var cu);
        todayUsage.TryGetValue(device.Id, out var tu);
        allUsage.TryGetValue(device.Id, out var au);
        TodayText.Text = Describe(tu);
        CycleText.Text = Describe(cu);
        AllTimeText.Text = Describe(au);
        SourceText.Text = au is null ? Loc.T("Det_NoCounters") : Loc.T("Det_Source") + ": " + PageHelpers.KindLabel(au.SourceKind);
        UsageNote.Text = au?.SourceKind == CounterKind.EstimatedDevice ? Loc.T("Det_EstimatedNote") : au?.SourceKind == CounterKind.LocalAdapter ? Loc.T("Det_ThisPcNote") : string.Empty;

        // Daily chart for the current cycle and monthly history from the best source of this device.
        var sources = AppState.Store.GetDeviceSources(device.Id);
        var best = sources.OrderBy(s => s.Kind == CounterKind.Device ? 0 : s.Kind == CounterKind.LocalAdapter ? 1 : 2).FirstOrDefault();
        if (sources.Count > 0)
        {
            var daily = UsageService.FillDays(AppState.Store.GetDaily(best.SourceId, cycle.StartKey, cycle.EndKey), cycle, AppState.Usage.Today);
            PageHelpers.SetDailyChart(DailyChart, daily);
            var periods = BillingCycleCalculator.Recent(AppState.Usage.Today, AppState.Settings.Billing, 6);
            periods.Reverse();
            var labels = new List<string>();
            var down = new List<double>();
            var up = new List<double>();
            foreach (var p in periods)
            {
                var totals = AppState.Store.GetTotals(best.SourceId, p.StartKey, p.EndKey);
                var includeEstimated = best.Kind == CounterKind.EstimatedDevice;
                labels.Add(p.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture));
                down.Add(PageHelpers.InUnit(totals.DownloadBytes + (includeEstimated ? totals.EstimatedDownloadBytes : 0)));
                up.Add(PageHelpers.InUnit(totals.UploadBytes + (includeEstimated ? totals.EstimatedUploadBytes : 0)));
            }

            MonthlyChart.Formatter = PageHelpers.UnitFormatter();
            MonthlyChart.EmptyText = Loc.T("Common_NoData");
            MonthlyChart.SetData(labels, new[]
            {
                new ChartSeries(Loc.T("Common_Download"), "Brush.Download", down),
                new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", up),
            });
        }
        else
        {
            DailyChart.EmptyText = Loc.T("Det_NoCounters");
            DailyChart.SetData(Array.Empty<string>(), Array.Empty<ChartSeries>());
            MonthlyChart.EmptyText = Loc.T("Det_NoCounters");
            MonthlyChart.SetData(Array.Empty<string>(), Array.Empty<ChartSeries>());
        }

        IpGrid.ItemsSource = AppState.Store.GetIpHistory(device.Id).Select(i => new IpRow(i.Ip, Fmt.Time(i.FirstSeenMs), Fmt.Time(i.LastSeenMs))).ToList();
        SessionsGrid.ItemsSource = AppState.Store.GetSessions(device.Id).Select(s => new SessionViewRow(
            Fmt.Time(s.ConnectedMs),
            s.DisconnectedMs is null ? Loc.T("Det_StillOnline") : Fmt.Time(s.DisconnectedMs.Value),
            Fmt.Duration(((s.DisconnectedMs ?? TimeUtil.ToMs(DateTimeOffset.UtcNow)) - s.ConnectedMs) / 1000),
            s.IPv4 ?? "-")).ToList();
    }

    private static string Describe(DeviceUsageRow? row) =>
        row is null ? "-" : Fmt.Bytes(row.TotalBytes) + "  (↓ " + Fmt.Bytes(row.DownloadBytes) + "  ↑ " + Fmt.Bytes(row.UploadBytes) + ")";

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceId is not { } id)
        {
            return;
        }

        var device = AppState.Store.GetDevice(id);
        var name = InputDialog.Ask(Loc.T("Dev_Rename"), Loc.T("Dev_RenamePrompt"), device?.CustomName ?? device?.HostName ?? string.Empty);
        if (name is not null)
        {
            AppState.Store.RenameDevice(id, name);
            Refresh();
        }
    }

    private void ToggleKnown_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceId is { } id && AppState.Store.GetDevice(id) is { } device)
        {
            AppState.Store.SetDeviceKnown(id, !device.IsKnown);
            Refresh();
        }
    }

    private void Quota_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceId is not { } id)
        {
            return;
        }

        var text = InputDialog.Ask(Loc.T("Dev_Quota"), Loc.T("Dev_QuotaPrompt"), string.Empty);
        if (text is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            AppState.Store.SetDeviceQuota(id, null);
        }
        else if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) && gb > 0)
        {
            AppState.Store.SetDeviceQuota(id, ByteUnits.FromUnit(gb, DisplayUnit.GB));
        }

        Refresh();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => MainWindow.Current?.Navigate("devices");
}
