using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Desktop.Controls;
using ZteTrafficMonitor.Desktop.Services;

namespace ZteTrafficMonitor.Desktop.Pages;

/// <summary>Helpers shared by several pages.</summary>
public static class PageHelpers
{
    public static double InUnit(long bytes) => ByteUnits.ToUnit(bytes, Fmt.Unit);

    public static Func<double, string> UnitFormatter()
    {
        var suffix = ByteUnits.Suffix(Fmt.Unit);
        return v => v.ToString(v >= 100 ? "N0" : "N1", CultureInfo.InvariantCulture) + " " + suffix;
    }

    public static Func<double, string> RateFormatter() => v => ByteUnits.FormatRate(v);

    public static void SetDailyChart(BarChart chart, IReadOnlyList<DailyUsageRow> days, bool shortLabels = true)
    {
        chart.Formatter = UnitFormatter();
        chart.EmptyText = Loc.T("Common_NoData");
        var labels = days.Select(d => shortLabels ? d.Day.Substring(8, 2) : d.Day.Substring(5)).ToList();
        chart.SetData(labels, new[]
        {
            new ChartSeries(Loc.T("Common_Download"), "Brush.Download", days.Select(d => InUnit(d.DownloadBytes)).ToList()),
            new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", days.Select(d => InUnit(d.UploadBytes)).ToList()),
        });
    }

    /// <summary>Live data from the in-app collector (portable/simulation) or from the service.</summary>
    public static async Task<LiveDataDto?> GetLiveAsync()
    {
        if (AppState.Portable is not null)
        {
            return AppState.Portable.Host.Status.GetLive();
        }

        return await AppState.Service.GetLiveAsync();
    }

    public static ServiceStatusDto? CurrentStatus() =>
        AppState.Portable?.Host.Status.GetStatus() ?? AppState.ServiceStatus;

    public static void SetLiveChart(LineChart chart, LiveDataDto? live)
    {
        chart.Formatter = RateFormatter();
        chart.EmptyText = Loc.T("Live_Waiting");
        var points = live?.Points ?? new List<LivePointDto>();
        chart.SetData(points.Select(p => p.TimestampUtc).ToList(), new[]
        {
            new ChartSeries(Loc.T("Common_Download"), "Brush.Download", points.Select(p => p.DownloadBps).ToList()),
            new ChartSeries(Loc.T("Common_Upload"), "Brush.Upload", points.Select(p => p.UploadBps).ToList()),
        });
    }

    /// <summary>Per-device usage for a day range, one row per device, preferring measured router counters.</summary>
    public static Dictionary<long, DeviceUsageRow> DeviceUsage(string fromDay, string toDay)
    {
        var map = new Dictionary<long, DeviceUsageRow>();
        foreach (var row in AppState.Store.GetDeviceUsage(fromDay, toDay))
        {
            if (!map.TryGetValue(row.DeviceId, out var existing) || Rank(row.SourceKind) < Rank(existing.SourceKind))
            {
                map[row.DeviceId] = row;
            }
        }

        return map;
    }

    private static int Rank(CounterKind kind) => kind switch
    {
        CounterKind.Device => 0,
        CounterKind.LocalAdapter => 1,
        _ => 2,
    };

    public static string KindLabel(CounterKind kind) => kind switch
    {
        CounterKind.Device => Loc.T("Kind_Measured"),
        CounterKind.LocalAdapter => Loc.T("Kind_ThisPc"),
        CounterKind.EstimatedDevice => Loc.T("Kind_Estimated"),
        _ => kind.ToString(),
    };
}
