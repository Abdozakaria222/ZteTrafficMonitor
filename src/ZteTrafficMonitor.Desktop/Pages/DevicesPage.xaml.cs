using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed class DeviceListRow
{
    public long Id { get; init; }

    public string StatusDot { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Mac { get; init; } = string.Empty;

    public string Ip { get; init; } = string.Empty;

    public long IpSort { get; init; }

    public string Connection { get; init; } = string.Empty;

    public string Vendor { get; init; } = string.Empty;

    public string CycleDown { get; init; } = string.Empty;

    public string CycleUp { get; init; } = string.Empty;

    public string CycleTotal { get; init; } = string.Empty;

    public long CycleDownBytes { get; init; }

    public long CycleUpBytes { get; init; }

    public long CycleTotalBytes { get; init; }

    public string Today { get; init; } = string.Empty;

    public long TodayBytes { get; init; }

    public string LastSeen { get; init; } = string.Empty;

    public long LastSeenMs { get; init; }

    public string Known { get; init; } = string.Empty;

    public bool Online { get; init; }

    public bool Unknown { get; init; }
}

public partial class DevicesPage : UserControl, IPage
{
    private bool _loading = true;
    private List<DeviceListRow> _all = new();

    public DevicesPage()
    {
        InitializeComponent();
        FilterCombo.ItemsSource = new[] { Loc.T("Filter_All"), Loc.T("Filter_Online"), Loc.T("Filter_Offline"), Loc.T("Filter_Unknown") };
        FilterCombo.SelectedIndex = 0;
        SortCombo.ItemsSource = new[] { Loc.T("Sort_Highest"), Loc.T("Sort_Lowest"), Loc.T("Sort_Name"), Loc.T("Sort_Mac"), Loc.T("Sort_Ip"), Loc.T("Sort_LastSeen") };
        SortCombo.SelectedIndex = 0;
        _loading = false;
    }

    public bool AutoRefresh => true;

    public void Refresh()
    {
        var settings = AppState.Settings;
        var cycle = AppState.Usage.CurrentPeriod(settings);
        var todayKey = TimeUtil.DayKey(AppState.Usage.Today);
        var cycleUsage = PageHelpers.DeviceUsage(cycle.StartKey, cycle.EndKey);
        var todayUsage = PageHelpers.DeviceUsage(todayKey, todayKey);

        _all = AppState.Store.GetDevices().Select(d =>
        {
            cycleUsage.TryGetValue(d.Id, out var cu);
            todayUsage.TryGetValue(d.Id, out var tu);
            var suffix = cu is null ? string.Empty : cu.SourceKind == CounterKind.EstimatedDevice ? " ~" : string.Empty;
            return new DeviceListRow
            {
                Id = d.Id,
                StatusDot = d.Online ? "●" : "○",
                Name = d.DisplayName + (d.IsThisPc ? "  (" + Loc.T("Dev_ThisPc") + ")" : string.Empty),
                Mac = d.Mac,
                Ip = d.LastIPv4 ?? string.Empty,
                IpSort = IpToNumber(d.LastIPv4),
                Connection = Fmt.Connection(d.Connection),
                Vendor = d.Vendor ?? string.Empty,
                CycleDown = cu is null ? "-" : Fmt.Bytes(cu.DownloadBytes) + suffix,
                CycleUp = cu is null ? "-" : Fmt.Bytes(cu.UploadBytes) + suffix,
                CycleTotal = cu is null ? "-" : Fmt.Bytes(cu.TotalBytes) + suffix,
                CycleDownBytes = cu?.DownloadBytes ?? -1,
                CycleUpBytes = cu?.UploadBytes ?? -1,
                CycleTotalBytes = cu?.TotalBytes ?? -1,
                Today = tu is null ? "-" : Fmt.Bytes(tu.TotalBytes),
                TodayBytes = tu?.TotalBytes ?? -1,
                LastSeen = Fmt.Time(d.LastSeenMs),
                LastSeenMs = d.LastSeenMs,
                Known = d.IsKnown ? "✓" : string.Empty,
                Online = d.Online,
                Unknown = d.IsUnknown,
            };
        }).ToList();

        // Only say "not provided" after the diagnostic has actually tested it on this router.
        var hasCounters = cycleUsage.Values.Any(u => u.SourceKind == CounterKind.Device);
        var tested = AppState.Store.GetCapabilities().FirstOrDefault(cap => cap.Feature == "devices.counters");
        NoteBorder.Visibility = hasCounters ? Visibility.Collapsed : Visibility.Visible;
        NoteText.Text = tested?.Status switch
        {
            CapabilityStatus.NotSupported or CapabilityStatus.RequiresAlternativeMethod => Loc.T("Dev_NoCountersNote"),
            CapabilityStatus.FullySupported or CapabilityStatus.PartiallySupported => Loc.T("Dev_CountersPending"),
            _ => Loc.T("Dev_CountersNotTested"),
        };

        var top = _all.Where(r => r.CycleTotalBytes > 0).OrderByDescending(r => r.CycleTotalBytes).Take(10).ToList();
        TopList.ItemsSource = top;
        TopNote.Text = top.Count == 0 ? Loc.T("Dash_NoPerDevice") : Loc.T("Dev_TopNote");
        ApplyView();
    }

    private static long IpToNumber(string? ip)
    {
        if (ip is null || !IPAddress.TryParse(ip, out var address))
        {
            return long.MaxValue;
        }

        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 ? ((long)bytes[0] << 24) | ((long)bytes[1] << 16) | ((long)bytes[2] << 8) | bytes[3] : long.MaxValue;
    }

    private void ApplyView()
    {
        IEnumerable<DeviceListRow> rows = _all;
        var search = SearchBox.Text?.Trim() ?? string.Empty;
        if (search.Length > 0)
        {
            rows = rows.Where(r => r.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                                   || r.Mac.Contains(search, StringComparison.OrdinalIgnoreCase)
                                   || r.Ip.Contains(search, StringComparison.OrdinalIgnoreCase)
                                   || r.Vendor.Contains(search, StringComparison.OrdinalIgnoreCase));
        }

        rows = FilterCombo.SelectedIndex switch
        {
            1 => rows.Where(r => r.Online),
            2 => rows.Where(r => !r.Online),
            3 => rows.Where(r => r.Unknown),
            _ => rows,
        };

        rows = SortCombo.SelectedIndex switch
        {
            1 => rows.OrderBy(r => r.CycleTotalBytes < 0 ? long.MaxValue : r.CycleTotalBytes),
            2 => rows.OrderBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
            3 => rows.OrderBy(r => r.Mac, StringComparer.Ordinal),
            4 => rows.OrderBy(r => r.IpSort),
            5 => rows.OrderByDescending(r => r.LastSeenMs),
            _ => rows.OrderByDescending(r => r.CycleTotalBytes),
        };

        DevicesGrid.ItemsSource = rows.ToList();
    }

    private DeviceListRow? Selected => DevicesGrid.SelectedItem as DeviceListRow;

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loading)
        {
            ApplyView();
        }
    }

    private void FilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            ApplyView();
        }
    }

    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            ApplyView();
        }
    }

    private void Details_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is { } row)
        {
            MainWindow.Current?.Navigate("device", row.Id);
        }
    }

    private void DevicesGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Details_Click(sender, e);

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
        {
            return;
        }

        var device = AppState.Store.GetDevice(row.Id);
        var name = InputDialog.Ask(Loc.T("Dev_Rename"), Loc.T("Dev_RenamePrompt"), device?.CustomName ?? device?.HostName ?? string.Empty);
        if (name is not null)
        {
            AppState.Store.RenameDevice(row.Id, name);
            Refresh();
        }
    }

    private void ToggleKnown_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
        {
            return;
        }

        var device = AppState.Store.GetDevice(row.Id);
        if (device is not null)
        {
            AppState.Store.SetDeviceKnown(row.Id, !device.IsKnown);
            Refresh();
        }
    }

    private void Quota_Click(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } row)
        {
            return;
        }

        var device = AppState.Store.GetDevice(row.Id);
        var current = device?.QuotaBytes is > 0 ? ByteUnits.ToUnit(device.QuotaBytes!.Value, DisplayUnit.GB).ToString("0.###", CultureInfo.InvariantCulture) : string.Empty;
        var text = InputDialog.Ask(Loc.T("Dev_Quota"), Loc.T("Dev_QuotaPrompt"), current);
        if (text is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            AppState.Store.SetDeviceQuota(row.Id, null);
        }
        else if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var gb) && gb > 0)
        {
            AppState.Store.SetDeviceQuota(row.Id, ByteUnits.FromUnit(gb, DisplayUnit.GB));
        }

        Refresh();
    }
}
