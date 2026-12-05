using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Collection;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.RouterIntegration.Simulation;

namespace ZteTrafficMonitor.Tests;

/// <summary>
/// End-to-end accounting tests in the SIMULATED test environment: a simulated router whose true
/// traffic is known exactly, the real collection engine, and a real (temporary) SQLite database.
/// </summary>
public class CollectionEngineTests
{
    private sealed class Harness
    {
        public Harness(int wanBits = 64, DateTimeOffset? start = null)
        {
            Store = TestSupport.CreateStore();
            Clock = new ManualClock(start ?? TestSupport.Start);
            Settings = TestSupport.Settings();
            (Router, Device) = TestSupport.SingleDeviceRouter(TimeUtil.ToMs(Clock.UtcNow), wanBits);
            Engine = new CollectionEngine(Store, new IDataSource[] { new ManualSource(Router, Clock) }, () => Settings, Clock, null, "test-collector");
            WanTotalId = Store.WanTotalSourceId();
        }

        public TrafficStore Store { get; }

        public ManualClock Clock { get; }

        public AppSettings Settings { get; }

        public SimulatedRouter Router { get; }

        public SimulatedDevice Device { get; }

        public CollectionEngine Engine { get; }

        public long WanTotalId { get; }

        public long NowMs => TimeUtil.ToMs(Clock.UtcNow);

        public Task<CycleResult> CycleAsync() => Engine.RunCycleAsync(CancellationToken.None);

        /// <summary>Adds traffic, lets one polling interval pass and runs a collection cycle.</summary>
        public Task<CycleResult> StepAsync(long down, long up)
        {
            Router.AddTraffic(Device, down, up);
            Clock.Advance(TimeSpan.FromSeconds(Settings.Collection.IntervalSeconds));
            return CycleAsync();
        }

        public UsageTotals Totals(long sourceId) => Store.GetTotals(sourceId, "2000-01-01", "2100-12-31");
    }

    [Fact]
    public async Task InternetTotalMatchesTheSimulatedGroundTruthExactly()
    {
        var h = new Harness();
        await h.CycleAsync(); // first sample = baseline only

        long down = 0;
        long up = 0;
        for (var i = 1; i <= 30; i++)
        {
            var d = 1_000_000L * i;
            var u = 100_000L * i;
            down += d;
            up += u;
            await h.StepAsync(d, u);
        }

        var total = h.Totals(h.WanTotalId);
        Assert.Equal(down, total.DownloadBytes);
        Assert.Equal(up, total.UploadBytes);
        Assert.Equal(h.Router.GroundTruthDown, total.DownloadBytes);
        Assert.Equal(0, total.RecoveredBytes(true));
        Assert.Equal(0, h.Store.GetMissingSeconds(h.WanTotalId, 0, h.NowMs));
    }

    [Fact]
    public async Task PerDeviceCountersAreStoredButNeverAddedToTheInternetTotal()
    {
        var h = new Harness();
        await h.CycleAsync();
        for (var i = 0; i < 10; i++)
        {
            await h.StepAsync(2_000_000, 200_000);
        }

        var deviceSource = h.Store.GetSourceId("dev:" + h.Device.Mac);
        var wanSource = h.Store.GetSourceId("wan:sim");
        Assert.NotNull(deviceSource);
        Assert.NotNull(wanSource);

        // Three sources saw the same 20 MB; the package total must still be 20 MB (no double counting).
        Assert.Equal(20_000_000, h.Totals(deviceSource!.Value).DownloadBytes);
        Assert.Equal(20_000_000, h.Totals(wanSource!.Value).DownloadBytes);
        Assert.Equal(20_000_000, h.Totals(h.WanTotalId).DownloadBytes);

        var perDevice = Assert.Single(h.Store.GetDeviceUsage("2000-01-01", "2100-12-31"));
        Assert.Equal(22_000_000, perDevice.TotalBytes);
    }

    [Fact]
    public async Task TrafficWhileMonitoringWasStoppedIsRecoveredExactly()
    {
        var h = new Harness();
        await h.CycleAsync();
        await h.StepAsync(10_000_000, 1_000_000);

        // Three hours without monitoring (PC off / service stopped); the router keeps counting.
        for (var i = 0; i < 180; i++)
        {
            h.Router.AddTraffic(h.Device, 2_000_000, 200_000);
            h.Clock.Advance(TimeSpan.FromMinutes(1));
        }

        await h.CycleAsync();

        var total = h.Totals(h.WanTotalId);
        Assert.Equal(370_000_000, total.DownloadBytes);
        Assert.Equal(37_000_000, total.UploadBytes);
        Assert.Equal(396_000_000, total.RecoveredBytes(true));
        Assert.Equal(0, h.Store.GetMissingSeconds(h.WanTotalId, 0, h.NowMs));
    }

    [Fact]
    public async Task RouterRestartKeepsHistoryAndOnlyLosesTheUnmeasurablePart()
    {
        var h = new Harness();
        await h.CycleAsync();
        await h.StepAsync(500_000_000, 50_000_000);
        await h.StepAsync(400_000_000, 40_000_000);

        // Traffic after the last sample and before the restart is lost by the router itself.
        h.Router.AddTraffic(h.Device, 7_000_000, 700_000);
        h.Clock.Advance(TimeSpan.FromSeconds(20));
        h.Router.Reboot(h.NowMs);
        h.Router.AddTraffic(h.Device, 3_000_000, 300_000);
        h.Clock.Advance(TimeSpan.FromSeconds(40));
        var result = await h.CycleAsync();

        Assert.True(result.RouterRebootDetected);
        var total = h.Totals(h.WanTotalId);
        Assert.Equal(903_000_000, total.DownloadBytes);
        Assert.Equal(90_300_000, total.UploadBytes);
        Assert.Equal(h.Router.GroundTruthDown - 7_000_000, total.DownloadBytes);

        // The 20 seconds before the restart are recorded as unmeasured - nothing is invented for them.
        var missing = h.Store.GetMissingSeconds(h.WanTotalId, 0, h.NowMs);
        Assert.InRange(missing, 19, 21);

        await h.StepAsync(1_000_000, 100_000);
        Assert.Equal(904_000_000, h.Totals(h.WanTotalId).DownloadBytes);
    }

    [Fact]
    public async Task ThirtyTwoBitCounterWrapIsCountedExactly()
    {
        var h = new Harness(wanBits: 32);
        h.Router.AddTraffic(h.Device, 4_290_000_000, 0); // counter close to 2^32 before monitoring starts
        await h.CycleAsync();

        for (var i = 0; i < 5; i++)
        {
            await h.StepAsync(3_000_000, 10_000);
        }

        var total = h.Totals(h.WanTotalId);
        Assert.Equal(15_000_000, total.DownloadBytes);
        Assert.Equal(50_000, total.UploadBytes);
    }

    [Fact]
    public async Task ThirtyTwoBitCounterResetIsNotMistakenForAWrap()
    {
        var h = new Harness(wanBits: 32);
        h.Router.AddTraffic(h.Device, 3_000_000_000, 0);
        await h.CycleAsync();
        for (var i = 0; i < 3; i++)
        {
            await h.StepAsync(1_000_000, 10_000);
        }

        // WAN reconnect: counters restart at zero while the router keeps running.
        h.Router.ReconnectWan();
        await h.StepAsync(5_000_000, 50_000);

        // Reading this as a wrap-around would have invented about 1.3 GB.
        var total = h.Totals(h.WanTotalId);
        Assert.Equal(8_000_000, total.DownloadBytes);
        Assert.Equal(80_000, total.UploadBytes);
    }

    [Fact]
    public async Task RunningTwiceAtTheSameMomentNeverCountsTwice()
    {
        var h = new Harness();
        await h.CycleAsync();
        await h.StepAsync(5_000_000, 500_000);
        await h.CycleAsync(); // same timestamp again

        Assert.Equal(5_000_000, h.Totals(h.WanTotalId).DownloadBytes);
        await h.StepAsync(1_000_000, 0);
        Assert.Equal(6_000_000, h.Totals(h.WanTotalId).DownloadBytes);
    }

    [Fact]
    public async Task OnlyOneCollectorCanAccountAtATime()
    {
        var h = new Harness();
        var second = new CollectionEngine(h.Store, new IDataSource[] { new ManualSource(h.Router, h.Clock) }, () => h.Settings, h.Clock, null, "second-collector");

        Assert.False((await h.CycleAsync()).LeaseHeldByOther);
        var blocked = await second.RunCycleAsync(CancellationToken.None);
        Assert.True(blocked.LeaseHeldByOther);
        Assert.Equal("test-collector", blocked.LeaseOwner);

        await h.StepAsync(4_000_000, 0);
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        await second.RunCycleAsync(CancellationToken.None);
        Assert.Equal(4_000_000, h.Totals(h.WanTotalId).DownloadBytes);
    }

    [Fact]
    public async Task NewBillingCycleKeepsAllHistory()
    {
        // 21:58 UTC = 23:58 local (UTC+2) on the last day of the November cycle.
        var h = new Harness(start: new DateTimeOffset(2026, 11, 30, 21, 58, 0, TimeSpan.Zero));
        var usage = new UsageService(h.Store, h.Clock);
        await h.CycleAsync();
        usage.EnsureCycles(h.Settings);

        await h.StepAsync(100_000_000, 10_000_000); // 23:58-23:59 local, November
        await h.StepAsync(200_000_000, 20_000_000); // 23:59-00:00 local, November
        await h.StepAsync(50_000_000, 5_000_000);   // 00:00-00:01 local, December

        var closed = usage.EnsureCycles(h.Settings);
        var november = Assert.Single(closed);
        Assert.Equal("2026-11-01", november.StartDay);
        var summary = h.Store.GetMonthlySummary(november.Id);
        Assert.NotNull(summary);
        Assert.Equal(300_000_000, summary!.DownloadBytes);
        Assert.Equal(30_000_000, summary.UploadBytes);

        var current = usage.GetCurrentCycleUsage(h.Settings);
        Assert.Equal("2026-12-01", current.Period.StartKey);
        Assert.Equal(55_000_000, current.AccountedBytes);

        var history = usage.GetUsage(new BillingPeriod(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)), h.Settings.Billing.QuotaBytes, true);
        Assert.Equal(330_000_000, history.AccountedBytes);
        Assert.Empty(usage.EnsureCycles(h.Settings));
    }

    [Fact]
    public async Task DownloadOnlyModeIgnoresUpload()
    {
        var h = new Harness();
        h.Settings.Billing.CountUpload = false;
        await h.CycleAsync();
        await h.StepAsync(70_000_000, 30_000_000);
        var usage = new UsageService(h.Store, h.Clock).GetCurrentCycleUsage(h.Settings);
        Assert.Equal(70_000_000, usage.AccountedBytes);
        Assert.Equal(30_000_000, usage.UploadBytes);
    }

    [Fact]
    public async Task UsageAlertsAreRaisedOncePerThresholdAndCycle()
    {
        var h = new Harness();
        h.Settings.Billing.QuotaValue = 1;
        h.Settings.Billing.QuotaUnit = DisplayUnit.GB;
        var alerts = new AlertEvaluator(h.Store, new UsageService(h.Store, h.Clock));
        CycleObservation Observe() => new(h.NowMs, true, true, 0, Array.Empty<DeviceRow>(), Array.Empty<DeviceRow>(), false);

        await h.CycleAsync();
        await h.StepAsync(600_000_000, 0); // 60 %
        Assert.Single(alerts.Evaluate(Observe(), h.Settings));
        Assert.Empty(alerts.Evaluate(Observe(), h.Settings)); // no duplicate

        await h.StepAsync(350_000_000, 0); // 95 %: 75, 90 and 95 crossed at once
        Assert.Equal(3, alerts.Evaluate(Observe(), h.Settings).Count);
        var unread = h.Store.GetAlerts(unacknowledgedOnly: true);
        Assert.Contains(unread, a => a.DedupKey.EndsWith(":95", StringComparison.Ordinal));
        Assert.DoesNotContain(unread, a => a.DedupKey.EndsWith(":75", StringComparison.Ordinal));
        Assert.DoesNotContain(unread, a => a.DedupKey.EndsWith(":90", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SnapshotsFromTheSimulatorAreLabelledAsSimulation()
    {
        var h = new Harness();
        var result = await h.CycleAsync();
        Assert.True(result.Snapshot.IsSimulation);
        Assert.Contains("SIMULATED", result.Snapshot.Identity!.Model, StringComparison.Ordinal);
        Assert.NotEqual(AppPaths.DatabaseFile, AppPaths.SimulationDatabaseFile);
    }

    [Fact]
    public async Task RandomisedRunNeverInventsTraffic()
    {
        // Property test: whatever happens (gaps, restarts, WAN reconnects), the accounted total is
        // never more than what really passed, and it equals the truth minus the traffic that was
        // physically unmeasurable (between the last sample and a counter reset).
        var h = new Harness();
        var random = new Random(20261130);
        long lost = 0;
        long sinceLastSample = 0;
        await h.CycleAsync();

        for (var step = 0; step < 400; step++)
        {
            var action = random.Next(100);
            var bytes = (long)random.Next(0, 20_000_000);
            h.Router.AddTraffic(h.Device, bytes, bytes / 10);
            sinceLastSample += bytes;

            if (action < 3 && h.Router.WanDownTrue - sinceLastSample > 2_000_000)
            {
                // Router restart, only when the counter is high enough that it visibly drops afterwards
                // (a restart that leaves the counter higher than before is indistinguishable from no restart).
                lost += sinceLastSample;
                h.Clock.Advance(TimeSpan.FromSeconds(10));
                h.Router.Reboot(h.NowMs);
                sinceLastSample = 0;
                var after = (long)random.Next(0, 1_000_000);
                h.Router.AddTraffic(h.Device, after, after / 10);
                sinceLastSample += after;
                h.Clock.Advance(TimeSpan.FromSeconds(50));
            }
            else if (action < 8)
            {
                // Monitoring gap of up to two hours.
                h.Clock.Advance(TimeSpan.FromMinutes(random.Next(2, 120)));
            }
            else
            {
                h.Clock.Advance(TimeSpan.FromSeconds(60));
            }

            await h.CycleAsync();
            sinceLastSample = 0;
        }

        var accounted = h.Totals(h.WanTotalId).DownloadBytes;
        Assert.True(accounted <= h.Router.GroundTruthDown);
        Assert.Equal(h.Router.GroundTruthDown - lost, accounted);
    }

    /// <summary>A WAN counter source whose readings are scripted by the test (SIMULATED).</summary>
    private sealed class ScriptedWanSource : IDataSource
    {
        public long? Down { get; set; }

        public long? Up { get; set; }

        public long? SessionSeconds { get; set; }

        public string Name => "scripted-wan";

        public bool IsSimulation => true;

        public Task CollectAsync(Core.Models.RouterSnapshot snapshot, CancellationToken cancellationToken)
        {
            snapshot.RouterReachable = true;
            snapshot.Counters.Add(new Core.Models.CounterReading("wan:upnp", CounterKind.Wan, "WAN (UPnP IGD)", Down, Up, 32, SessionSeconds, Origin: "UPnP"));
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task FrozenCounterLeavesAGapAndAccountingContinuesAfterItRestarts()
    {
        const long max = CounterDeltaCalculator.Max32;
        var store = TestSupport.CreateStore();
        var clock = new ManualClock(TestSupport.Start);
        var settings = TestSupport.Settings();
        var wan = new ScriptedWanSource { Down = 4_000_000_000, Up = 100_000_000, SessionSeconds = 3600 };
        var engine = new CollectionEngine(store, new IDataSource[] { wan }, () => settings, clock, null, "test-collector");
        var wanTotal = store.WanTotalSourceId();

        async Task<CycleResult> Step(long? down, long? up, long? session)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            (wan.Down, wan.Up, wan.SessionSeconds) = (down, up, session);
            return await engine.RunCycleAsync(CancellationToken.None);
        }

        await engine.RunCycleAsync(CancellationToken.None); // baseline
        await Step(4_200_000_000, 100_500_000, 3660);      // +200 MB
        await Step(max, 101_000_000, 3720);                // reaches the 32-bit maximum
        var frozen = await Step(max, 101_500_000, 3780);   // frozen: a gap, not a disabled source
        var stillFrozen = await Step(max, 102_000_000, 3840);
        var restarted = await Step(5_000_000, 600_000, 30); // internet connection reconnected

        Assert.Equal("wan:upnp", frozen.AccountingSourceKey);
        Assert.NotNull(frozen.WanCounterFrozenSinceMs);
        Assert.Equal(frozen.WanCounterFrozenSinceMs, stillFrozen.WanCounterFrozenSinceMs);
        Assert.Equal("wan:upnp", restarted.AccountingSourceKey);
        Assert.Null(restarted.WanCounterFrozenSinceMs);
        Assert.Contains(restarted.Events, e => e.Contains("moving again", StringComparison.Ordinal));

        var total = store.GetTotals(wanTotal, "2000-01-01", "2100-12-31");
        Assert.Equal(200_000_000L + (max - 4_200_000_000) + 5_000_000, total.DownloadBytes);
        Assert.True(store.GetMissingSeconds(wanTotal, 0, TimeUtil.ToMs(clock.UtcNow)) >= 120);
        Assert.Single(store.GetEvents(500), e => (e.Detail ?? string.Empty).Contains("stopped at 4294967295", StringComparison.Ordinal));
        Assert.True(string.IsNullOrEmpty(store.GetValue("state.unusable_sources")));
    }

    [Fact]
    public async Task SourceDisabledByTheOldFrozenCounterRuleIsUsedAgain()
    {
        var store = TestSupport.CreateStore();
        store.SetValue("state.unusable_sources", "wan:upnp");
        var clock = new ManualClock(TestSupport.Start);
        var settings = TestSupport.Settings();
        var wan = new ScriptedWanSource { Down = 1_000_000, Up = 1_000, SessionSeconds = 600 };
        var engine = new CollectionEngine(store, new IDataSource[] { wan }, () => settings, clock, null, "test-collector");

        var first = await engine.RunCycleAsync(CancellationToken.None);

        Assert.Equal("wan:upnp", first.AccountingSourceKey);
        Assert.Contains(first.Events, e => e.Contains("used again", StringComparison.Ordinal));
        Assert.True(string.IsNullOrEmpty(store.GetValue("state.unusable_sources")));
    }

    [Fact]
    public async Task UsageMeasuredWhileTheOldRuleHadDisabledTheSourceIsRestoredOnce()
    {
        var store = TestSupport.CreateStore();
        var clock = new ManualClock(TestSupport.Start);
        var settings = TestSupport.Settings();
        var wan = new ScriptedWanSource { Down = 1_000_000_000, Up = 10_000_000, SessionSeconds = 100_000 };
        var engine = new CollectionEngine(store, new IDataSource[] { wan }, () => settings, clock, null, "test-collector");
        var wanTotal = store.WanTotalSourceId();
        long down = 1_000_000_000;
        long session = 100_000;

        async Task<CycleResult> Step(long addDown)
        {
            clock.Advance(TimeSpan.FromSeconds(60));
            down += addDown;
            session += 60;
            (wan.Down, wan.SessionSeconds) = (down, session);
            return await engine.RunCycleAsync(CancellationToken.None);
        }

        await engine.RunCycleAsync(CancellationToken.None); // baseline; becomes the accounting source
        await Step(50_000_000);                              // counted in the total

        // What version 1 did after seeing the counter frozen: the source kept recording, the total did not.
        store.SetValue("state.unusable_sources", "wan:upnp");
        var disabled = await Step(70_000_000);
        await Step(30_000_000);
        Assert.Null(disabled.AccountingSourceKey);
        Assert.Equal(50_000_000, store.GetTotals(wanTotal, "2000-01-01", "2100-12-31").DownloadBytes);

        // Upgrade to version 2 of the rules.
        store.SetValue("state.accounting_rules", "1");
        var upgraded = await Step(10_000_000);
        await Step(5_000_000);

        Assert.Equal("wan:upnp", upgraded.AccountingSourceKey);
        Assert.Contains(upgraded.Events, e => e.StartsWith("Restored", StringComparison.Ordinal));
        Assert.Equal(165_000_000, store.GetTotals(wanTotal, "2000-01-01", "2100-12-31").DownloadBytes);
    }
}

