using System.Globalization;
using System.Net.Sockets;
using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Data;

namespace ZteTrafficMonitor.Collection;

public sealed class CycleResult
{
    public DateTimeOffset TimestampUtc { get; init; }

    public RouterSnapshot Snapshot { get; init; } = new();

    public bool LeaseHeldByOther { get; init; }

    public string? LeaseOwner { get; init; }

    public string? AccountingSourceKey { get; set; }

    public double? DownloadBps { get; set; }

    public double? UploadBps { get; set; }

    public Dictionary<string, (double? Down, double? Up, string Origin)> DeviceRates { get; } = new(StringComparer.Ordinal);

    public DeviceApplyResult? Devices { get; set; }

    public bool RouterRebootDetected { get; set; }

    /// <summary>Set while the accounting source's counter is frozen at its 32-bit maximum.</summary>
    public long? WanCounterFrozenSinceMs { get; set; }

    public List<string> Events { get; } = new();

    public bool Success => Snapshot.RouterReachable && Snapshot.Counters.Count > 0;
}

/// <summary>
/// Runs one collection cycle: reads all data sources, converts counter samples into traffic
/// with <see cref="CounterDeltaCalculator"/>, and stores samples, intervals, gaps, aggregates,
/// device information and events in ONE database transaction.
/// </summary>
public sealed class CollectionEngine
{
    private const string StateRouterUptime = "state.router_uptime_s";
    private const string StateRouterUptimeAt = "state.router_uptime_at_ms";
    private const string StatePrimary = "state.accounting_source";
    private const string StatePrimarySince = "state.accounting_source_since_ms";
    private const string StateUnusable = "state.unusable_sources";
    private const string StateLastCycle = "state.last_cycle_ms";

    /// <summary>Per source: when its 32-bit counter was first seen frozen at 4294967295.</summary>
    public const string StateFrozenPrefix = "state.frozen_since_ms:";

    /// <summary>
    /// Version of the accounting rules stored with the data. Version 2: a counter frozen at its
    /// 32-bit maximum is a temporary gap, no longer a reason to stop using the source for good.
    /// </summary>
    private const string StateRules = "state.accounting_rules";
    private const int CurrentRules = 2;

    private readonly TrafficStore _store;
    private readonly IReadOnlyList<IDataSource> _sources;
    private readonly Func<AppSettings> _settings;
    private readonly IClock _clock;
    private readonly Func<string, string?>? _vendorLookup;
    private readonly string _ownerId;
    private readonly bool _useLease;
    private readonly long _wanTotalId;

    public CollectionEngine(TrafficStore store, IReadOnlyList<IDataSource> sources, Func<AppSettings> settings, IClock clock,
        Func<string, string?>? vendorLookup, string ownerId, bool useLease = true)
    {
        _store = store;
        _sources = sources;
        _settings = settings;
        _clock = clock;
        _vendorLookup = vendorLookup;
        _ownerId = ownerId;
        _useLease = useLease;
        _wanTotalId = store.WanTotalSourceId();
    }

    public string OwnerId => _ownerId;

    public async Task<CycleResult> RunCycleAsync(CancellationToken ct)
    {
        var settings = _settings();
        var now = _clock.UtcNow;
        var nowMs = TimeUtil.ToMs(now);
        var intervalMs = settings.Collection.IntervalSeconds * 1000L;

        if (_useLease && !_store.TryAcquireLease(_ownerId, nowMs, Math.Max(3 * intervalMs, 180_000)))
        {
            var lease = _store.GetLease();
            return new CycleResult { TimestampUtc = now, LeaseHeldByOther = true, LeaseOwner = lease?.Owner };
        }

        var snapshot = new RouterSnapshot { TimestampUtc = now };
        foreach (var source in _sources)
        {
            try
            {
                await source.CollectAsync(snapshot, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                snapshot.Errors.Add(source.Name + ": " + ex.GetBaseException().Message);
            }
        }

        if (snapshot.Wan?.Connected is { } wanUp)
        {
            snapshot.InternetReachable = wanUp;
        }
        else if (snapshot.InternetReachable is null && settings.Collection.InternetProbeEnabled)
        {
            snapshot.InternetReachable = await ProbeInternetAsync(settings.Collection.InternetProbeHost, settings.Collection.InternetProbePort, ct).ConfigureAwait(false);
        }

        var result = new CycleResult { TimestampUtc = now, Snapshot = snapshot };
        Persist(snapshot, settings, nowMs, intervalMs, result);
        return result;
    }

    private void Persist(RouterSnapshot snapshot, AppSettings settings, long nowMs, long intervalMs, CycleResult result)
    {
        using var c = _store.Open();
        using var tx = c.BeginTransaction();

        // ---- router identity and reboot detection
        if (snapshot.Identity is not null)
        {
            _store.UpsertRouterIdentity(c, tx, settings.Router.Host, snapshot.Identity, nowMs);
        }

        long? rebootMs = null;
        if (snapshot.RouterUptimeSeconds is { } uptime)
        {
            var lastUptime = ParseLong(TrafficStore.GetValue(c, tx, StateRouterUptime));
            var lastAt = ParseLong(TrafficStore.GetValue(c, tx, StateRouterUptimeAt));
            if (lastUptime is not null && lastAt is not null)
            {
                var sinceLast = nowMs - lastAt.Value;
                if (uptime + 5 < lastUptime.Value || uptime * 1000 < sinceLast - 5000)
                {
                    rebootMs = nowMs - (uptime * 1000);
                    result.RouterRebootDetected = true;
                    var msg = "Router reboot detected (uptime " + TimeUtil.FormatDuration(uptime * 1000) + ", rebooted at about "
                              + TimeUtil.FromMs(rebootMs.Value).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ").";
                    TrafficStore.AddEvent(c, tx, "router-reboot", msg, nowMs);
                    result.Events.Add(msg);
                }
            }

            TrafficStore.SetValue(c, tx, StateRouterUptime, uptime.ToString(CultureInfo.InvariantCulture));
            TrafficStore.SetValue(c, tx, StateRouterUptimeAt, nowMs.ToString(CultureInfo.InvariantCulture));
        }

        // ---- devices (MAC is the identity; IP changes never create duplicates)
        var localMacs = snapshot.Counters
            .Where(x => x.Kind == CounterKind.LocalAdapter && x.DeviceMac is not null)
            .Select(x => x.DeviceMac!)
            .ToHashSet(StringComparer.Ordinal);
        var observations = new List<DeviceObservation>(snapshot.Devices);
        foreach (var mac in localMacs)
        {
            if (!observations.Any(o => string.Equals(MacAddress.Normalize(o.Mac), mac, StringComparison.Ordinal)))
            {
                var own = snapshot.ThisPc.FirstOrDefault(o => string.Equals(MacAddress.Normalize(o.Mac), mac, StringComparison.Ordinal));
                observations.Add(own ?? new DeviceObservation(mac, null, Array.Empty<string>(), Environment.MachineName, ConnectionType.Unknown, null, true, Origin: "this PC"));
            }
        }

        if (observations.Count > 0)
        {
            result.Devices = _store.ApplyDeviceObservations(c, tx, observations, snapshot.DeviceListComplete && snapshot.Devices.Count > 0, nowMs, _vendorLookup, localMacs);
            foreach (var d in result.Devices.NewDevices)
            {
                TrafficStore.AddEvent(c, tx, "device-new", "New device " + MacAddress.Mask(d.Mac) + " (" + (d.HostName ?? "no name") + ")", nowMs);
            }
        }

        // ---- accounting rules of older versions
        if ((ParseLong(TrafficStore.GetValue(c, tx, StateRules)) ?? 1) < CurrentRules)
        {
            var disabled = TrafficStore.GetValue(c, tx, StateUnusable);
            if (!string.IsNullOrEmpty(disabled))
            {
                // Version 1 stopped using a source for good once its counter froze at 4294967295.
                // On routers whose UPnP counter freezes after 4 GB until the internet connection
                // restarts, that silently ended all accounting.
                TrafficStore.SetValue(c, tx, StateUnusable, string.Empty);
                var msg = "Counter source(s) " + disabled.Replace("|", ", ", StringComparison.Ordinal)
                          + " are used again: a counter frozen at its 32-bit maximum now only leaves a gap until it moves again.";
                TrafficStore.AddEvent(c, tx, "accounting-source", msg, nowMs);
                result.Events.Add(msg);
                RestoreDisabledPrimary(c, tx, disabled.Split('|', StringSplitOptions.RemoveEmptyEntries), nowMs, result);
            }

            TrafficStore.SetValue(c, tx, StateRules, CurrentRules.ToString(CultureInfo.InvariantCulture));
        }

        // ---- choose the accounting (WAN total) source
        var unusable = new HashSet<string>(
            (TrafficStore.GetValue(c, tx, StateUnusable) ?? string.Empty).Split('|', StringSplitOptions.RemoveEmptyEntries),
            StringComparer.Ordinal);
        var primary = ChoosePrimary(c, tx, snapshot, settings, unusable, nowMs, result);
        var primarySince = ParseLong(TrafficStore.GetValue(c, tx, StatePrimarySince)) ?? 0;
        result.AccountingSourceKey = primary;

        // ---- counters
        var cap = settings.Collection.MaxPlausibleMbps * 1_000_000.0 / 8.0;
        foreach (var reading in snapshot.Counters)
        {
            long? deviceId = null;
            if (reading.DeviceMac is not null)
            {
                deviceId = TrafficStore.GetDeviceByMac(c, tx, reading.DeviceMac)?.Id;
            }

            var source = TrafficStore.EnsureSource(c, tx, reading.SourceKey, reading.Kind, reading.DisplayName, reading.CounterBits, deviceId, nowMs);
            var previous = TrafficStore.GetLastSample(c, tx, source.Id);
            var isLocal = reading.Kind == CounterKind.LocalAdapter;

            // SessionSeconds is the age of the counter for devices (online time), this PC (uptime)
            // and WAN readings that carry the WAN connection time (UPnP); it tells WHEN a reset happened.
            var sessionIsCounterAge = reading.Kind is CounterKind.Device or CounterKind.LocalAdapter
                                      || (reading.Kind == CounterKind.Wan && reading.SessionSeconds is not null);
            var ctx = new DeltaContext(
                source.CounterBits,
                isLocal ? 10_000_000_000.0 / 8 : cap,
                intervalMs,
                rebootMs,
                ResetsOnRouterReboot: !isLocal,
                SessionTimeMeansCounterStart: sessionIsCounterAge,
                RecentMaxBytesPerSecond: source.CounterBits <= 32 ? TrafficStore.GetRecentMaxRate(c, tx, source.Id, nowMs - 3_600_000) : null);
            var current = new CounterState(nowMs, reading.DownloadBytes, reading.UploadBytes, reading.SessionSeconds, previous?.Epoch ?? 0);
            var delta = CounterDeltaCalculator.Compute(previous, current, ctx);

            if (delta.Accepted)
            {
                TrafficStore.InsertSample(c, tx, source.Id, current with { Epoch = delta.Epoch }, snapshot.RouterUptimeSeconds);
            }

            var isPrimary = primary is not null && reading.SourceKey == primary;
            foreach (var interval in delta.Intervals)
            {
                if (!_store.AddInterval(c, tx, source.Id, interval))
                {
                    continue;
                }

                if (isPrimary)
                {
                    if (interval.StartMs >= primarySince)
                    {
                        _store.AddInterval(c, tx, _wanTotalId, interval);
                    }
                    else
                    {
                        TrafficStore.AddGap(c, tx, _wanTotalId, new GapResult(interval.StartMs, interval.EndMs, "Accounting source changed - interval before the switch not counted", false));
                    }

                    var seconds = (interval.EndMs - interval.StartMs) / 1000.0;
                    if (interval.Quality == DataQuality.Measured && seconds > 0)
                    {
                        result.DownloadBps = interval.DownloadBytes / seconds;
                        result.UploadBps = interval.UploadBytes / seconds;
                    }
                }

                if (reading.Kind == CounterKind.Device && reading.DeviceMac is not null && interval.Quality == DataQuality.Measured)
                {
                    var seconds = (interval.EndMs - interval.StartMs) / 1000.0;
                    if (seconds > 0)
                    {
                        result.DeviceRates[reading.DeviceMac] = (interval.DownloadBytes / seconds, interval.UploadBytes / seconds, "counter");
                    }
                }
            }

            foreach (var gap in delta.Gaps)
            {
                TrafficStore.AddGap(c, tx, source.Id, gap);
                if (isPrimary)
                {
                    TrafficStore.AddGap(c, tx, _wanTotalId, gap);
                }
            }

            var frozenKey = StateFrozenPrefix + reading.SourceKey;
            var frozenSince = ParseLong(TrafficStore.GetValue(c, tx, frozenKey));
            foreach (var e in delta.Events.Where(e => !e.StartsWith("Baseline", StringComparison.Ordinal) || reading.Kind == CounterKind.Wan))
            {
                // A frozen counter is reported once, below, not every cycle.
                if (delta.Saturated)
                {
                    continue;
                }

                TrafficStore.AddEvent(c, tx, "counter", reading.DisplayName + ": " + e, nowMs);
                if (reading.Kind == CounterKind.Wan)
                {
                    result.Events.Add(reading.DisplayName + ": " + e);
                }
            }

            // A 32-bit counter frozen at 4294967295 (firmwares that read a larger internal counter
            // into 32 bits) cannot measure until it restarts - for UPnP usually when the internet
            // connection reconnects. Its period is a gap; the source itself stays in use.
            if (delta.Saturated)
            {
                if (frozenSince is null)
                {
                    frozenSince = previous?.TimestampMs ?? nowMs;
                    TrafficStore.SetValue(c, tx, frozenKey, frozenSince.Value.ToString(CultureInfo.InvariantCulture));
                    var msg = reading.DisplayName + ": the counter stopped at 4294967295, the largest value it can show (about 4 GB). "
                              + "Traffic is not measured until the counter restarts; this period is recorded as Missing.";
                    TrafficStore.AddEvent(c, tx, "counter", msg, nowMs);
                    result.Events.Add(msg);
                }

                if (isPrimary)
                {
                    result.WanCounterFrozenSinceMs = frozenSince;
                }
            }
            else if (frozenSince is not null && delta.Accepted)
            {
                TrafficStore.SetValue(c, tx, frozenKey, string.Empty);
                var msg = reading.DisplayName + ": the counter is moving again after being frozen since "
                          + TimeUtil.FromMs(frozenSince.Value).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ".";
                TrafficStore.AddEvent(c, tx, "counter", msg, nowMs);
                result.Events.Add(msg);
            }
        }

        // ---- optional ESTIMATED per-device usage from live rates (never added to measured totals)
        if (settings.Router.EnableRateEstimation)
        {
            var lastCycle = ParseLong(TrafficStore.GetValue(c, tx, StateLastCycle));
            var elapsed = lastCycle is null ? 0 : nowMs - lastCycle.Value;
            var withCounters = snapshot.Counters.Where(x => x.Kind == CounterKind.Device && x.DeviceMac is not null).Select(x => x.DeviceMac!).ToHashSet(StringComparer.Ordinal);
            foreach (var d in snapshot.Devices.Where(d => d.Online && (d.DownloadRateBytesPerSecond is not null || d.UploadRateBytesPerSecond is not null)))
            {
                var mac = MacAddress.Normalize(d.Mac);
                if (mac is null)
                {
                    continue;
                }

                result.DeviceRates.TryAdd(mac, (d.DownloadRateBytesPerSecond, d.UploadRateBytesPerSecond, "router-rate"));
                if (withCounters.Contains(mac) || elapsed <= 0 || elapsed > CounterDeltaCalculator.GapThresholdMs(intervalMs))
                {
                    continue;
                }

                var deviceId = TrafficStore.GetDeviceByMac(c, tx, mac)?.Id;
                var est = TrafficStore.EnsureSource(c, tx, "est:dev:" + mac, CounterKind.EstimatedDevice, (d.HostName ?? mac) + " (estimated)", 64, deviceId, nowMs);
                var seconds = elapsed / 1000.0;
                _store.AddInterval(c, tx, est.Id, new IntervalResult(nowMs - elapsed, nowMs,
                    (long)((d.DownloadRateBytesPerSecond ?? 0) * seconds), (long)((d.UploadRateBytesPerSecond ?? 0) * seconds),
                    DataQuality.Estimated, "Estimated from live rate samples (not measured)."));
            }
        }

        foreach (var error in snapshot.Errors)
        {
            TrafficStore.AddEvent(c, tx, "source-error", error, nowMs);
        }

        TrafficStore.SetValue(c, tx, StateLastCycle, nowMs.ToString(CultureInfo.InvariantCulture));
        tx.Commit();
    }

    /// <summary>
    /// While the old rule had stopped using the accounting source, that source kept storing its
    /// own measured intervals - only the internet total stopped receiving them. They are real
    /// measurements of the same counter, so they are added to the total now (each interval once:
    /// intervals already in the total have the same start and are skipped).
    /// </summary>
    private void RestoreDisabledPrimary(SqliteConnection c, SqliteTransaction tx, IEnumerable<string> disabled, long nowMs, CycleResult result)
    {
        var primary = TrafficStore.GetValue(c, tx, StatePrimary);
        if (primary is null || !disabled.Contains(primary, StringComparer.Ordinal) || TrafficStore.GetSourceId(c, tx, primary) is not { } sourceId)
        {
            return;
        }

        var since = ParseLong(TrafficStore.GetValue(c, tx, StatePrimarySince)) ?? 0;
        long restored = 0;
        long bytes = 0;
        long? first = null;
        long? last = null;
        foreach (var interval in TrafficStore.GetIntervalsSince(c, tx, sourceId, since))
        {
            if (_store.AddInterval(c, tx, _wanTotalId, interval))
            {
                restored++;
                bytes += interval.DownloadBytes + interval.UploadBytes;
                first ??= interval.StartMs;
                last = interval.EndMs;
            }
        }

        foreach (var gap in TrafficStore.GetGapsSince(c, tx, sourceId, first ?? long.MaxValue))
        {
            TrafficStore.AddGap(c, tx, _wanTotalId, gap);
        }

        if (restored > 0)
        {
            string Local(long ms) => TimeUtil.FromMs(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var msg = "Restored " + ByteUnits.FormatSmart(bytes, DisplayUnit.GB) + " of internet usage measured by '" + primary + "' between "
                      + Local(first!.Value) + " and " + Local(last!.Value) + " (" + restored.ToString(CultureInfo.InvariantCulture)
                      + " intervals) that the old rule had left out of the total.";
            TrafficStore.AddEvent(c, tx, "accounting-source", msg, nowMs);
            result.Events.Add(msg);
        }
    }

    private static string? ChoosePrimary(SqliteConnection c, SqliteTransaction tx, RouterSnapshot snapshot, AppSettings settings, HashSet<string> unusable, long nowMs, CycleResult result)
    {
        var current = TrafficStore.GetValue(c, tx, StatePrimary);
        var wanReadings = snapshot.Counters.Where(x => x.Kind == CounterKind.Wan && !unusable.Contains(x.SourceKey)).ToList();

        string? desired;
        var preferred = settings.Collection.PreferredWanSource;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            desired = preferred;
        }
        else if (current is not null && wanReadings.Any(x => x.SourceKey == current) && !unusable.Contains(current))
        {
            desired = current;
        }
        else
        {
            desired = wanReadings
                .OrderBy(x => Rank(x.SourceKey))
                .ThenByDescending(x => (x.DownloadBytes ?? 0) + (x.UploadBytes ?? 0))
                .Select(x => x.SourceKey)
                .FirstOrDefault();
            if (desired is null && current is not null && !unusable.Contains(current))
            {
                // Keep the previous choice while its source is temporarily missing.
                desired = current;
            }
        }

        if (desired is not null && desired != current)
        {
            TrafficStore.SetValue(c, tx, StatePrimary, desired);
            TrafficStore.SetValue(c, tx, StatePrimarySince, nowMs.ToString(CultureInfo.InvariantCulture));
            var msg = current is null
                ? "Internet total will be accounted from '" + desired + "'."
                : "Accounting source changed from '" + current + "' to '" + desired + "'.";
            TrafficStore.AddEvent(c, tx, "accounting-source", msg, nowMs);
            result.Events.Add(msg);
        }

        return desired;
    }

    /// <summary>Lower is better: router web WAN counters, then SNMP, then UPnP, then simulation.</summary>
    private static int Rank(string key) =>
        key.StartsWith("wan:web:", StringComparison.Ordinal) ? 0
        : key.StartsWith("wan:snmp:", StringComparison.Ordinal) ? 1
        : key.StartsWith("wan:upnp", StringComparison.Ordinal) ? 2
        : 3;

    private static long? ParseLong(string? value) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : null;

    /// <summary>TCP handshake only (no data is downloaded).</summary>
    public static async Task<bool> ProbeInternetAsync(string host, int port, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
