using System;
using System.Linq;
using System.Windows.Controls;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public sealed record DeviceRateRow(string Device, string Mac, string Down, string Up, double DownValue, double UpValue, string Origin);

public partial class LiveTrafficPage : UserControl, IPage
{
    public LiveTrafficPage()
    {
        InitializeComponent();
    }

    public bool AutoRefresh => true;

    public void Refresh() => Load();

    private async void Load()
    {
        try
        {
            var live = await PageHelpers.GetLiveAsync();
            var status = PageHelpers.CurrentStatus();
            DownText.Text = Fmt.Rate(status?.CurrentDownloadBps);
            UpText.Text = Fmt.Rate(status?.CurrentUploadBps);
            IntervalText.Text = (status?.IntervalSeconds ?? AppState.Settings.Collection.IntervalSeconds) + " s";
            PageHelpers.SetLiveChart(Chart, live);

            var devices = AppState.Store.GetDevices().ToDictionary(d => d.Mac, StringComparer.Ordinal);
            var rows = (live?.Devices ?? new System.Collections.Generic.List<Core.Ipc.DeviceRateDto>())
                .Select(r => new DeviceRateRow(
                    devices.TryGetValue(r.Mac, out var d) ? d.DisplayName : r.Mac,
                    r.Mac,
                    Fmt.Rate(r.DownloadBps),
                    Fmt.Rate(r.UploadBps),
                    r.DownloadBps ?? 0,
                    r.UploadBps ?? 0,
                    r.Origin == "counter" ? Loc.T("Origin_Counter") : Loc.T("Origin_RouterRate")))
                .OrderByDescending(r => r.DownValue + r.UpValue)
                .ToList();
            DevicesGrid.ItemsSource = rows;
            DevicesNote.Text = rows.Count == 0 ? Loc.T("Live_NoDeviceRates") : string.Empty;
        }
        catch (Exception)
        {
            // Retried on the next refresh.
        }
    }
}
