using System;
using System.Threading;
using ZteTrafficMonitor.Collection;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.RouterIntegration.Simulation;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>
/// Fills the SIMULATION database with N days of simulated history (5-minute samples, a few
/// simulated router reboots) so the dashboard can be explored before the real router is set up.
/// Refuses to run against the real database.
/// </summary>
public static class SimulationHistoryGenerator
{
    public static void Generate(TrafficStore store, AppSettings baseSettings, int days, IProgress<int>? progress, CancellationToken ct)
    {
        if (!store.Database.IsSimulation)
        {
            throw new InvalidOperationException("Simulated history can only be written to the simulation database.");
        }

        var settings = baseSettings.Clone();
        settings.Collection.IntervalSeconds = 300;
        settings.Collection.InternetProbeEnabled = false;
        settings.Router.EnableRateEstimation = false;

        var start = DateTimeOffset.UtcNow.AddDays(-days);
        var clock = new ManualClock(start);
        var router = SimulatedRouter.CreateDemo(TimeUtil.ToMs(start));
        var source = new SimulatedRouterSource(router, clock);
        var engine = new CollectionEngine(store, new IDataSource[] { source }, () => settings, clock, null, "simulation-history", useLease: false);
        var random = new Random(7);
        var steps = days * 24 * 12;
        var dayFactor = 1.0;
        for (var i = 0; i < steps; i++)
        {
            ct.ThrowIfCancellationRequested();
            clock.Advance(TimeSpan.FromMinutes(5));
            var nowMs = TimeUtil.ToMs(clock.UtcNow);
            if (i % 288 == 0)
            {
                dayFactor = 0.6 + random.NextDouble() * 0.9;
                foreach (var d in router.Devices)
                {
                    var online = random.NextDouble() > 0.15;
                    if (online && !d.Online)
                    {
                        router.Reconnect(d, nowMs);
                    }
                    else
                    {
                        d.Online = online;
                    }
                }
            }

            if (i > 0 && i % (288 * 9) == 0)
            {
                router.Reboot(nowMs);
            }

            router.NoiseFactor = 0.35;
            source.UseDailyPattern = true;
            source.ExtraFactor = dayFactor;
            engine.RunCycleAsync(ct).GetAwaiter().GetResult();
            progress?.Report((int)((i + 1) * 100L / steps));
        }
    }
}
