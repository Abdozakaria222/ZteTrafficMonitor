using System.Globalization;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Data;

namespace ZteTrafficMonitor.Accounting;

/// <summary>What the alert rules need to know about the latest collection cycle.</summary>
public sealed record CycleObservation(
    long NowMs,
    bool RouterReachable,
    bool? InternetReachable,
    int ConsecutiveFailures,
    IReadOnlyList<DeviceRow> NewDevices,
    IReadOnlyList<DeviceRow> CameOnline,
    bool RouterRebootDetected);

/// <summary>
/// Configurable alert rules. Every alert has a deduplication key, so the same event is stored
/// and notified only once (e.g. "usage 90% in the cycle starting 2026-11-01").
/// </summary>
public sealed class AlertEvaluator
{
    private readonly TrafficStore _store;
    private readonly UsageService _usage;
    private long? _routerDownSinceMs;
    private long? _internetDownSinceMs;
    private int _internetDownCycles;
    private string? _lastSpikeHourChecked;
    private string? _lastUnusualDayChecked;

    public AlertEvaluator(TrafficStore store, UsageService usage)
    {
        _store = store;
        _usage = usage;
    }

    public List<long> Evaluate(CycleObservation obs, AppSettings settings)
    {
        var created = new List<long>();
        var a = settings.Alerts;

        void Add(string kind, AlertSeverity severity, string title, string message, string key)
        {
            var id = _store.TryInsertAlert(kind, severity, title, message, key, obs.NowMs);
            if (id is not null)
            {
                created.Add(id.Value);
            }
        }

        // ---- router / internet connectivity
        if (!obs.RouterReachable)
        {
            _routerDownSinceMs ??= obs.NowMs;
            if (a.RouterDisconnected && obs.ConsecutiveFailures >= 3)
            {
                Add("router-down", AlertSeverity.Critical, "Router disconnected",
                    "The router has not answered since " + Local(_routerDownSinceMs.Value) + ". Traffic during this time will be recovered from the router counters when it answers again (unless the router restarts).",
                    "router-down:" + _routerDownSinceMs.Value.ToString(CultureInfo.InvariantCulture));
            }
        }
        else
        {
            _routerDownSinceMs = null;
        }

        if (obs.InternetReachable == false)
        {
            _internetDownCycles++;
            _internetDownSinceMs ??= obs.NowMs;
            if (a.InternetDisconnected && _internetDownCycles >= 2)
            {
                Add("internet-down", AlertSeverity.Warning, "Internet disconnected",
                    "The internet connection has been down since " + Local(_internetDownSinceMs.Value) + ".",
                    "internet-down:" + _internetDownSinceMs.Value.ToString(CultureInfo.InvariantCulture));
            }
        }
        else if (obs.InternetReachable == true)
        {
            _internetDownCycles = 0;
            _internetDownSinceMs = null;
        }

        if (obs.RouterRebootDetected)
        {
            Add("router-reboot", AlertSeverity.Info, "Router restarted",
                "A router restart was detected. Counters restarted from zero; the short period before the restart is recorded as unmeasured.",
                "router-reboot:" + (obs.NowMs / 600_000).ToString(CultureInfo.InvariantCulture));
        }

        // ---- devices
        foreach (var d in obs.NewDevices)
        {
            if (a.NewDevice)
            {
                Add("device-new", AlertSeverity.Info, "New device detected",
                    $"{d.DisplayName} ({d.Mac}){(d.Vendor is null ? string.Empty : ", " + d.Vendor)} joined the network for the first time.",
                    "device-new:" + d.Mac);
            }
        }

        if (a.UnknownDevice)
        {
            var newMacs = obs.NewDevices.Select(n => n.Mac).ToHashSet(StringComparer.Ordinal);
            foreach (var d in obs.CameOnline.Where(d => d.IsUnknown && !newMacs.Contains(d.Mac)))
            {
                Add("device-unknown", AlertSeverity.Warning, "Unknown device connected",
                    $"{d.DisplayName} ({d.Mac}) is online and has not been marked as known.",
                    "device-unknown:" + d.Mac + ":" + TimeUtil.DayKey(obs.NowMs, _store.Zone));
            }
        }

        // ---- package usage
        var usage = _usage.GetCurrentCycleUsage(settings);
        if (a.UsageAlerts && usage.QuotaBytes > 0)
        {
            var crossed = a.UsageThresholds.Where(t => usage.PercentUsed >= t).OrderBy(t => t).ToList();
            var newIds = new List<(int Threshold, long Id)>();
            foreach (var t in crossed)
            {
                var severity = t >= 95 ? AlertSeverity.Critical : t >= 75 ? AlertSeverity.Warning : AlertSeverity.Info;
                var id = _store.TryInsertAlert("usage", severity,
                    t >= 100 ? "Internet package used up" : $"{t}% of the internet package used",
                    $"{ByteUnits.Format(usage.AccountedBytes, settings.Ui.Unit)} of {ByteUnits.Format(usage.QuotaBytes, settings.Ui.Unit)} used in the cycle {usage.Period}. Remaining: {ByteUnits.Format(usage.RemainingBytes, settings.Ui.Unit)}.",
                    "usage:" + usage.Period.StartKey + ":" + t.ToString(CultureInfo.InvariantCulture), obs.NowMs);
                if (id is not null)
                {
                    newIds.Add((t, id.Value));
                }
            }

            // Several thresholds crossed at once (e.g. first run): notify only the highest.
            foreach (var (_, id) in newIds.OrderBy(x => x.Threshold).SkipLast(1))
            {
                _store.AcknowledgeAlert(id);
            }

            created.AddRange(newIds.Select(x => x.Id));
        }

        // ---- per-device quotas (only where per-device usage is measured)
        if (a.DeviceQuota)
        {
            var devices = _store.GetDevices().Where(d => d.QuotaBytes is > 0).ToList();
            if (devices.Count > 0)
            {
                var perDevice = _store.GetDeviceUsage(usage.Period.StartKey, usage.Period.EndKey)
                    .Where(u => u.SourceKind is CounterKind.Device or CounterKind.LocalAdapter)
                    .GroupBy(u => u.DeviceId)
                    .ToDictionary(g => g.Key, g => g.Max(x => x.TotalBytes));
                foreach (var d in devices)
                {
                    if (perDevice.TryGetValue(d.Id, out var used) && used >= d.QuotaBytes)
                    {
                        Add("device-quota", AlertSeverity.Warning, "Device quota reached",
                            $"{d.DisplayName} used {ByteUnits.Format(used, settings.Ui.Unit)} this cycle (quota {ByteUnits.Format(d.QuotaBytes!.Value, settings.Ui.Unit)}).",
                            "device-quota:" + usage.Period.StartKey + ":" + d.Mac);
                    }
                }
            }
        }

        // ---- traffic spike (last complete hour vs typical hour)
        var wanTotal = _store.WanTotalSourceId();
        var nowLocal = TimeUtil.ToLocal(obs.NowMs, _store.Zone);
        var lastHour = nowLocal.AddHours(-1).ToString(TimeUtil.HourFormat, CultureInfo.InvariantCulture);
        if (a.TrafficSpike && lastHour != _lastSpikeHourChecked)
        {
            _lastSpikeHourChecked = lastHour;
            var from = nowLocal.AddDays(-7).ToString(TimeUtil.HourFormat, CultureInfo.InvariantCulture);
            var hours = _store.GetHourly(wanTotal, from, lastHour);
            var target = hours.FirstOrDefault(h => h.Hour == lastHour);
            var others = hours.Where(h => h.Hour != lastHour).Select(h => h.DownloadBytes + h.UploadBytes).Where(v => v > 0).OrderBy(v => v).ToList();
            if (target is not null && others.Count >= 24)
            {
                var typical = others[others.Count / 2];
                var value = target.DownloadBytes + target.UploadBytes;
                if (value >= a.SpikeMinimumBytes && value > typical * a.SpikeMultiplier)
                {
                    Add("traffic-spike", AlertSeverity.Warning, "Unexpected traffic spike",
                        $"{ByteUnits.FormatSmart(value, settings.Ui.Unit)} were used between {lastHour}:00 and the next hour - about {(value / (double)Math.Max(1, typical)).ToString("N1", CultureInfo.InvariantCulture)}x a typical hour ({ByteUnits.FormatSmart(typical, settings.Ui.Unit)}).",
                        "traffic-spike:" + lastHour);
                }
            }
        }

        // ---- unusual daily consumption (yesterday vs the previous 4 weeks)
        var yesterday = DateOnly.FromDateTime(nowLocal).AddDays(-1);
        var yKey = TimeUtil.DayKey(yesterday);
        if (a.UnusualConsumption && yKey != _lastUnusualDayChecked)
        {
            _lastUnusualDayChecked = yKey;
            var history = _store.GetDaily(wanTotal, TimeUtil.DayKey(yesterday.AddDays(-28)), yKey);
            var prediction = PredictionEngine.Predict(usage, history, DateOnly.FromDateTime(nowLocal), nowLocal.TimeOfDay.TotalHours / 24.0);
            var y = prediction.UnusualDays.FirstOrDefault(u => u.Day == yKey);
            if (y is not null)
            {
                Add("unusual-day", AlertSeverity.Warning, "Unusual daily consumption",
                    $"{ByteUnits.Format(y.Bytes, settings.Ui.Unit)} were used on {yKey}, while a typical day is about {ByteUnits.Format(y.TypicalBytes, settings.Ui.Unit)}.",
                    "unusual-day:" + yKey);
            }
        }

        return created;
    }

    public long? RaiseMonitoringGap(long lastCycleMs, long nowMs, AppSettings settings)
    {
        if (!settings.Alerts.MonitoringStopped)
        {
            return null;
        }

        return _store.TryInsertAlert("monitoring-stopped", AlertSeverity.Warning, "Monitoring was not running",
            "No data was collected between " + Local(lastCycleMs) + " and " + Local(nowMs) + ". If the router did not restart in between, that traffic was recovered from its counters; otherwise it is marked as unmeasured.",
            "monitoring-stopped:" + lastCycleMs.ToString(CultureInfo.InvariantCulture), nowMs);
    }

    public long? RaiseDatabaseError(string message, long nowMs, AppSettings settings)
    {
        if (!settings.Alerts.DatabaseError)
        {
            return null;
        }

        try
        {
            return _store.TryInsertAlert("database-error", AlertSeverity.Critical, "Database error", message,
                "database-error:" + (nowMs / 3_600_000).ToString(CultureInfo.InvariantCulture), nowMs);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string Local(long ms) => TimeUtil.ToLocal(ms, _store.Zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
