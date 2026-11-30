using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Sources;

namespace ZteTrafficMonitor.RouterIntegration.Simulation;

/// <summary>A device inside the simulated router. All values are SIMULATED.</summary>
public sealed class SimulatedDevice
{
    public SimulatedDevice(string mac, string name, ConnectionType connection, double downBytesPerSecond, double upBytesPerSecond)
    {
        Mac = mac;
        Name = name;
        Connection = connection;
        DownBytesPerSecond = downBytesPerSecond;
        UpBytesPerSecond = upBytesPerSecond;
    }

    public string Mac { get; }

    public string Name { get; }

    public ConnectionType Connection { get; }

    public string IPv4 { get; set; } = "192.168.1.100";

    public bool Online { get; set; } = true;

    public double DownBytesPerSecond { get; set; }

    public double UpBytesPerSecond { get; set; }

    public long SessionDown { get; set; }

    public long SessionUp { get; set; }

    public long SessionStartMs { get; set; }
}

/// <summary>
/// Deterministic router model used by the automated tests and by the clearly labelled
/// "Simulation mode" of the desktop app (which uses a separate simulation.db file).
/// </summary>
public sealed class SimulatedRouter
{
    private readonly Random _random;

    public SimulatedRouter(int seed, long startMs, int wanCounterBits = 64, bool perDeviceCounters = true)
    {
        _random = new Random(seed);
        BootMs = startMs;
        WanCounterBits = wanCounterBits;
        PerDeviceCounters = perDeviceCounters;
    }

    public long BootMs { get; private set; }

    public int WanCounterBits { get; }

    public bool PerDeviceCounters { get; set; }

    public bool Reachable { get; set; } = true;

    public bool InternetConnected { get; set; } = true;

    /// <summary>True cumulative WAN bytes since boot (before any 32-bit wrap).</summary>
    public long WanDownTrue { get; private set; }

    public long WanUpTrue { get; private set; }

    /// <summary>Every byte ever generated, regardless of reboots (ground truth for tests).</summary>
    public long GroundTruthDown { get; private set; }

    public long GroundTruthUp { get; private set; }

    public double NoiseFactor { get; set; } = 0.3;

    /// <summary>Multiplies all device rates (used to simulate daily usage patterns).</summary>
    public double RateMultiplier { get; set; } = 1.0;

    public List<SimulatedDevice> Devices { get; } = new();

    /// <summary>Demo household of about 5-6 GB per day (all values SIMULATED).</summary>
    public static SimulatedRouter CreateDemo(long startMs)
    {
        var r = new SimulatedRouter(42, startMs);
        r.Devices.Add(new SimulatedDevice("02:11:22:33:44:01", "SIM-Phone-A", ConnectionType.Wifi5, 15_000, 2_000) { IPv4 = "192.168.1.11", SessionStartMs = startMs });
        r.Devices.Add(new SimulatedDevice("02:11:22:33:44:02", "SIM-Phone-B", ConnectionType.Wifi24, 8_000, 1_000) { IPv4 = "192.168.1.12", SessionStartMs = startMs });
        r.Devices.Add(new SimulatedDevice("02:11:22:33:44:03", "SIM-SmartTV", ConnectionType.Wifi5, 30_000, 1_500) { IPv4 = "192.168.1.13", SessionStartMs = startMs });
        r.Devices.Add(new SimulatedDevice("02:11:22:33:44:04", "SIM-Laptop", ConnectionType.Ethernet, 10_000, 3_000) { IPv4 = "192.168.1.14", SessionStartMs = startMs });
        r.Devices.Add(new SimulatedDevice("02:11:22:33:44:05", "SIM-Tablet", ConnectionType.Wifi24, 3_000, 500) { IPv4 = "192.168.1.15", SessionStartMs = startMs, Online = false });
        return r;
    }

    /// <summary>Typical household pattern: quiet at night, busy in the evening.</summary>
    public static double HourFactor(int localHour) => localHour switch
    {
        >= 1 and <= 6 => 0.2,
        >= 7 and <= 11 => 0.7,
        >= 12 and <= 17 => 1.0,
        >= 18 and <= 23 => 1.9,
        _ => 1.2,
    };

    /// <summary>Generates traffic for the period (fromMs, toMs].</summary>
    public void Advance(long fromMs, long toMs)
    {
        if (toMs <= fromMs)
        {
            return;
        }

        var seconds = (toMs - fromMs) / 1000.0;
        foreach (var d in Devices.Where(d => d.Online))
        {
            var factor = RateMultiplier * (1.0 + ((_random.NextDouble() * 2) - 1) * NoiseFactor);
            var down = (long)(d.DownBytesPerSecond * seconds * factor);
            var up = (long)(d.UpBytesPerSecond * seconds * factor);
            AddTraffic(d, down, up);
        }
    }

    /// <summary>Adds an exact amount of traffic for one device (and the WAN).</summary>
    public void AddTraffic(SimulatedDevice device, long down, long up)
    {
        device.SessionDown += down;
        device.SessionUp += up;
        WanDownTrue += down;
        WanUpTrue += up;
        GroundTruthDown += down;
        GroundTruthUp += up;
    }

    public void Reboot(long nowMs)
    {
        BootMs = nowMs;
        WanDownTrue = 0;
        WanUpTrue = 0;
        foreach (var d in Devices)
        {
            d.SessionDown = 0;
            d.SessionUp = 0;
            d.SessionStartMs = nowMs;
        }
    }

    /// <summary>
    /// Simulates a WAN (PPPoE) reconnect after which the WAN counters restart from zero while the
    /// router itself keeps running (its uptime does not change).
    /// </summary>
    public void ReconnectWan()
    {
        WanDownTrue = 0;
        WanUpTrue = 0;
    }

    public void Reconnect(SimulatedDevice device, long nowMs)
    {
        device.SessionDown = 0;
        device.SessionUp = 0;
        device.SessionStartMs = nowMs;
        device.Online = true;
    }

    private long Wrap(long value) => WanCounterBits >= 64 ? value : (long)((ulong)value % 4294967296UL);

    public void FillSnapshot(RouterSnapshot snapshot, long nowMs)
    {
        snapshot.IsSimulation = true;
        if (!Reachable)
        {
            snapshot.Errors.Add("SIMULATION: router unreachable");
            return;
        }

        snapshot.RouterReachable = true;
        snapshot.Authenticated = true;
        snapshot.RouterUptimeSeconds = Math.Max(0, (nowMs - BootMs) / 1000);
        snapshot.RouterUptimeOrigin = "SIMULATION";
        snapshot.Identity = new RouterIdentity("ZXHN H188A (SIMULATED)", "V6.0 (SIM)", "SIMULATION-1.0", "SIM", null, "simulation");
        snapshot.Wan = new WanStatus(InternetConnected, "SIM_INTERNET", "203.0.113.10", snapshot.RouterUptimeSeconds, InternetConnected ? "Connected" : "Disconnected");
        snapshot.InternetReachable = InternetConnected;
        snapshot.Counters.Add(new CounterReading("wan:sim", CounterKind.Wan, "WAN (SIMULATED)", Wrap(WanDownTrue), Wrap(WanUpTrue), WanCounterBits, Origin: "SIMULATION"));
        foreach (var d in Devices)
        {
            var onlineSeconds = Math.Max(0, (nowMs - d.SessionStartMs) / 1000);
            snapshot.Devices.Add(new DeviceObservation(d.Mac, d.Online ? d.IPv4 : null, Array.Empty<string>(), d.Name, d.Connection,
                d.Connection == ConnectionType.Ethernet ? "LAN1" : "SSID1", d.Online, d.Online ? onlineSeconds : null, Origin: "SIMULATION"));
            if (PerDeviceCounters && d.Online)
            {
                snapshot.Counters.Add(new CounterReading("dev:" + d.Mac, CounterKind.Device, d.Name, d.SessionDown, d.SessionUp, 64,
                    SessionSeconds: onlineSeconds, DeviceMac: d.Mac, Origin: "SIMULATION"));
            }
        }

        snapshot.DeviceListComplete = true;
    }
}

/// <summary>Data source wrapper around <see cref="SimulatedRouter"/> for the desktop simulation mode.</summary>
public sealed class SimulatedRouterSource : IDataSource
{
    private readonly SimulatedRouter _router;
    private readonly IClock _clock;
    private long _lastMs;

    public SimulatedRouterSource(SimulatedRouter router, IClock clock)
    {
        _router = router;
        _clock = clock;
        _lastMs = TimeUtil.ToMs(clock.UtcNow);
    }

    public string Name => "SIMULATED router";

    public bool IsSimulation => true;

    public SimulatedRouter Router => _router;

    /// <summary>When true, device rates follow a day/night pattern (demo realism).</summary>
    public bool UseDailyPattern { get; set; } = true;

    /// <summary>Extra multiplier (e.g. a "busy day" factor) applied on top of the daily pattern.</summary>
    public double ExtraFactor { get; set; } = 1.0;

    public Task CollectAsync(RouterSnapshot snapshot, CancellationToken cancellationToken)
    {
        var now = TimeUtil.ToMs(_clock.UtcNow);
        if (UseDailyPattern)
        {
            _router.RateMultiplier = SimulatedRouter.HourFactor(TimeUtil.ToLocal(now, TimeZoneInfo.Local).Hour) * ExtraFactor;
        }

        _router.Advance(_lastMs, now);
        _lastMs = now;
        _router.FillSnapshot(snapshot, now);
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
