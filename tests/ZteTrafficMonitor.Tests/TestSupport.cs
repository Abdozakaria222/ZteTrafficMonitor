using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.RouterIntegration.Simulation;

namespace ZteTrafficMonitor.Tests;

/// <summary>
/// Simulated test environment. Everything created here is SIMULATED data in throw-away
/// databases under the temp folder; nothing touches real statistics.
/// </summary>
internal static class TestSupport
{
    /// <summary>Fixed UTC+2 zone so results do not depend on the machine's time zone.</summary>
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.CreateCustomTimeZone("Test+2", TimeSpan.FromHours(2), "Test+2", "Test+2");

    public static TrafficStore CreateStore(string? fileName = null)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ztm-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var db = new TrafficDatabase(Path.Combine(folder, fileName ?? "simulation-test.db"));
        db.Initialize();
        return new TrafficStore(db, Zone);
    }

    public static AppSettings Settings(int intervalSeconds = 60)
    {
        var s = new AppSettings();
        s.Collection.IntervalSeconds = intervalSeconds;
        s.Collection.InternetProbeEnabled = false;
        s.Billing.QuotaValue = 140;
        s.Billing.QuotaUnit = DisplayUnit.GB;
        s.Billing.CycleStartDay = 1;
        s.Router.Host = "192.168.1.1";
        return s;
    }

    public static DateTimeOffset Start => new(2026, 11, 1, 8, 0, 0, TimeSpan.Zero);

    /// <summary>A one-device simulated router whose traffic is added explicitly by the test.</summary>
    public static (SimulatedRouter Router, SimulatedDevice Device) SingleDeviceRouter(long startMs, int wanBits = 64, bool perDevice = true)
    {
        var router = new SimulatedRouter(1, startMs, wanBits, perDevice);
        var device = new SimulatedDevice("02:AA:BB:CC:DD:01", "SIM-Device", ConnectionType.Wifi5, 0, 0) { IPv4 = "192.168.1.50", SessionStartMs = startMs };
        router.Devices.Add(device);
        return (router, device);
    }
}

/// <summary>Reads the simulated router as it is (traffic is added by the test, not by the source).</summary>
internal sealed class ManualSource : IDataSource
{
    private readonly SimulatedRouter _router;
    private readonly IClock _clock;

    public ManualSource(SimulatedRouter router, IClock clock)
    {
        _router = router;
        _clock = clock;
    }

    public string Name => "manual-simulation";

    public bool IsSimulation => true;

    public Task CollectAsync(RouterSnapshot snapshot, CancellationToken cancellationToken)
    {
        _router.FillSnapshot(snapshot, TimeUtil.ToMs(_clock.UtcNow));
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
