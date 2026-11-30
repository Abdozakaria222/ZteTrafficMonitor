using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Controls;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Desktop.Controls;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

public partial class DashboardPage : UserControl, IPage
{
    public DashboardPage()
    {
        InitializeComponent();
    }

    public bool AutoRefresh => true;

    public void Refresh()
    {
        var settings = AppState.Settings;
        var usage = AppState.Usage.GetCurrentCycleUsage(settings);

        // ---- monthly overview
        UsageGauge.SetPercent(usage.PercentUsed, Loc.T("Dash_OfPackage"));
        PackageText.Text = Loc.T("Dash_Package") + ": " + (usage.QuotaBytes > 0 ? Fmt.Bytes(usage.QuotaBytes) : Loc.T("Common_NotSet"));
        UsedText.Text = Loc.T("Dash_Used") + ": " + Fmt.Bytes(usage.AccountedBytes)
                        + "  (" + (usage.CountUpload ? Loc.T("Mode_Both") : Loc.T("Mode_Down")) + ")";
        RemainingText.Text = Loc.T("Dash_Remaining") + ": " + Fmt.Bytes(usage.RemainingBytes);
        CycleText.Text = Loc.F("Dash_CycleFmt", usage.Period.StartKey, usage.Period.EndKey, usage.RemainingDays.ToString("N1", CultureInfo.InvariantCulture));
        var quality = new List<string>();
        if (usage.RecoveredBytes > 0)
        {
            quality.Add(Loc.F("Dash_RecoveredFmt", Fmt.Bytes(usage.RecoveredBytes)));
        }

        if (usage.MissingSeconds > 0)
        {
            quality.Add(Loc.F("Dash_MissingFmt", Fmt.Duration(usage.MissingSeconds)));
        }

        QualityText.Text = quality.Count == 0 ? Loc.T("Dash_AllMeasured") : string.Join("  ·  ", quality);

        // ---- network overview
        var devices = AppState.Store.GetDevices();
        ConnectedText.Text = Loc.T("Dash_Connected") + ": " + devices.Count(d => d.Online);
        DisconnectedText.Text = Loc.T("Dash_Disconnected") + ": " + devices.Count(d => !d.Online);
        UnknownText.Text = Loc.T("Dash_Unknown") + ": " + devices.Count(d => d.IsUnknown);
        var perDevice = PageHelpers.DeviceUsage(usage.Period.StartKey, usage.Period.EndKey);
        var top = perDevice.Values.OrderByDescending(u => u.TotalBytes).FirstOrDefault();
        TopDeviceText.Text = top is null
            ? Loc.T("Dash_NoPerDevice")
            : top.DisplayName + "  -  " + Fmt.Bytes(top.TotalBytes) + " (" + PageHelpers.KindLabel(top.SourceKind) + ")";

        // ---- status
        var status = PageHelpers.CurrentStatus();
        RouterStatusText.Text = Loc.T("Dash_Router") + ": " + (status is null ? "-" : status.RouterReachable ? (status.Authenticated ? Loc.T("Status_RouterOk") : Loc.T("Status_RouterNoLogin")) : Loc.T("Status_RouterDown"));
        InternetStatusText.Text = Loc.T("Dash_Internet") + ": " + (status?.InternetConnected == true ? Loc.T("Status_InternetOk") : status?.InternetConnected == false ? Loc.T("Status_InternetDown") : Loc.T("Status_InternetUnknown"));
        SyncStatusText.Text = Loc.T("Status_LastSync") + ": " + Fmt.Time(status?.LastSuccessUtc);
        ServiceStatusText.Text = Loc.T("Dash_Monitoring") + ": " + (AppState.SimulationMode ? Loc.T("Status_Simulation") : AppState.Portable is not null ? Loc.T("Status_Portable") : status is null ? Loc.T("Status_ServiceStopped") : status.Paused ? Loc.T("Status_ServicePaused") : Loc.T("Status_ServiceRunning"));
        DbStatusText.Text = Loc.T("Dash_Database") + ": " + (status?.DatabaseOk == false ? Loc.T("Status_DbError") : Loc.T("Status_DbOk"));
        SourceText.Text = Loc.T("Dash_Source") + ": " + (status?.AccountingSource ?? AppState.Store.GetValue("state.accounting_source") ?? Loc.T("Common_None"));

        // ---- charts
        PageHelpers.SetDailyChart(DailyChart, usage.Daily);

        var today = AppState.Usage.Today;
        var history = AppState.Store.GetDaily(AppState.Store.WanTotalSourceId(), TimeUtil.DayKey(today.AddDays(-55)), TimeUtil.DayKey(today));
        var byDay = history.ToDictionary(h => h.Day, StringComparer.Ordinal);
        var weekLabels = new List<string>();
        var weekDown = new List<double>();
        var weekUp = new List<double>();
        for (var k = 7; k >= 0; k--)
        {
            var end = today.AddDays(-7 * k);
            var start = end.AddDays(-6);
            long down = 0;
            long up = 0;
            for (var d = start; d <= end; d = d.AddDays(1))
            {
                if (byDay.TryGetValue(TimeUtil.DayKey(d), out var row))
                {
                    down += row.DownloadBytes;
                    up += row.UploadBytes;
                }
            }

            weekLabels.Add(start.ToString("MM-dd", CultureInfo.InvariantCulture));
            weekDown.Add(PageHelpers.InUnit(down));
            weekUp.Add(PageHelpers.InUnit(up));
        }

        WeeklyChart.Formatter = PageHelpers.UnitFormatter();
        WeeklyChart.EmptyText = Loc.T("Common_NoData");
        WeeklyChart.SetData(weekLabels, new[]
        {
            new ChartSeries(Loc.T("Common_Download"), "Brush.Download", weekDown),
            new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", weekUp),
        });

        UpDownChart.Formatter = PageHelpers.UnitFormatter();
        UpDownChart.EmptyText = Loc.T("Common_NoData");
        UpDownChart.SetData(new[] { Loc.T("Dash_ThisCycle") }, new[]
        {
            new ChartSeries(Loc.T("Common_Download"), "Brush.Download", new[] { PageHelpers.InUnit(usage.DownloadBytes) }),
            new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", new[] { PageHelpers.InUnit(usage.UploadBytes) }),
        });
        var total = usage.DownloadBytes + usage.UploadBytes;
        UpDownText.Text = total > 0
            ? Loc.F("Dash_UpDownFmt", (usage.DownloadBytes * 100.0 / total).ToString("N1", CultureInfo.InvariantCulture), (usage.UploadBytes * 100.0 / total).ToString("N1", CultureInfo.InvariantCulture))
            : string.Empty;

        var cycles = AppState.Usage.GetHistory(settings, 6);
        cycles.Reverse();
        MonthlyChart.Formatter = PageHelpers.UnitFormatter();
        MonthlyChart.EmptyText = Loc.T("Common_NoData");
        MonthlyChart.SetData(cycles.Select(c => c.Period.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture)).ToList(), new[]
        {
            new ChartSeries(Loc.T("Common_Download"), "Brush.Download", cycles.Select(c => PageHelpers.InUnit(c.DownloadBytes)).ToList()),
            new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", cycles.Select(c => PageHelpers.InUnit(c.UploadBytes)).ToList()),
        });

        LoadLive();
    }

    private async void LoadLive()
    {
        try
        {
            var live = await PageHelpers.GetLiveAsync();
            var status = PageHelpers.CurrentStatus();
            DownSpeedText.Text = Fmt.Rate(status?.CurrentDownloadBps);
            UpSpeedText.Text = Fmt.Rate(status?.CurrentUploadBps);
            PageHelpers.SetLiveChart(LiveChart, live);
        }
        catch (Exception)
        {
            // Live data is optional.
        }
    }
}
