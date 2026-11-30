using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Collection;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.RouterIntegration;
using ZteTrafficMonitor.RouterIntegration.Simulation;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>
/// Runs the same collection engine inside the desktop app: (a) "portable mode" when the Windows
/// service is not installed (collects only while the app is running), or (b) the clearly labelled
/// simulation mode, which writes to a separate simulation.db.
/// A database lease guarantees that the service and the app never account traffic twice.
/// </summary>
public sealed class PortableCollector : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly List<IDataSource> _sources;
    private readonly TrafficStore _store;
    private Task? _task;

    private PortableCollector(CollectorHost host, List<IDataSource> sources, TrafficStore store, bool simulation, string owner)
    {
        Host = host;
        _sources = sources;
        _store = store;
        IsSimulation = simulation;
        Owner = owner;
    }

    public CollectorHost Host { get; }

    public bool IsSimulation { get; }

    public string Owner { get; }

    public static PortableCollector CreateReal(TrafficStore store, Func<AppSettings> settings)
    {
        var sources = new List<IDataSource>();
        var owner = "desktop@" + Environment.MachineName;
        CollectionEngine Factory()
        {
            foreach (var s in sources)
            {
                try
                {
                    s.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
                }
                catch (AggregateException)
                {
                }
            }

            sources.Clear();
            string? credentialProblem = null;
            sources.AddRange(DataSourceFactory.CreateReal(
                settings(),
                () =>
                {
                    var creds = CredentialVault.Load(CredentialScope.CurrentUser, AppPaths.UserCredentialFile, out var problem);
                    credentialProblem = problem;
                    return creds;
                },
                key => store.GetValue(key),
                (key, value) => store.SetValue(key, value),
                () => credentialProblem));
            return new CollectionEngine(store, sources, settings, SystemClock.Instance, AppState.VendorLookup, owner);
        }

        var host = new CollectorHost(Factory, settings, () => CredentialVault.Exists(AppPaths.UserCredentialFile), "Portable (app)");
        var collector = new PortableCollector(host, sources, store, false, owner);
        collector.WireAlerts();
        return collector;
    }

    public static PortableCollector CreateSimulation(TrafficStore store, Func<AppSettings> settings)
    {
        if (!store.Database.IsSimulation)
        {
            throw new InvalidOperationException("Simulation may only write to the simulation database.");
        }

        var sources = new List<IDataSource>();
        const string owner = "simulation";
        CollectionEngine Factory()
        {
            sources.Clear();
            var router = SimulatedRouter.CreateDemo(TimeUtil.ToMs(DateTimeOffset.UtcNow));
            sources.Add(new SimulatedRouterSource(router, SystemClock.Instance));
            return new CollectionEngine(store, sources, settings, SystemClock.Instance, AppState.VendorLookup, owner);
        }

        var host = new CollectorHost(Factory, settings, () => true, "SIMULATION");
        var collector = new PortableCollector(host, sources, store, true, owner);
        collector.WireAlerts();
        return collector;
    }

    private void WireAlerts()
    {
        Host.CycleCompleted += result =>
        {
            if (result.LeaseHeldByOther)
            {
                return;
            }

            try
            {
                var status = Host.Status.GetStatus();
                AppState.Alerts.Evaluate(new CycleObservation(
                    TimeUtil.ToMs(result.TimestampUtc),
                    result.Snapshot.RouterReachable,
                    result.Snapshot.InternetReachable,
                    status.ConsecutiveFailures,
                    (IReadOnlyList<DeviceRow>?)result.Devices?.NewDevices ?? Array.Empty<DeviceRow>(),
                    (IReadOnlyList<DeviceRow>?)result.Devices?.CameOnline ?? Array.Empty<DeviceRow>(),
                    result.RouterRebootDetected), AppState.Settings);
                AppState.Usage.EnsureCycles(AppState.Settings);
            }
            catch (Exception)
            {
                // Alerts are best effort in portable mode.
            }
        };
    }

    public void Start()
    {
        _task ??= Task.Run(() => Host.RunAsync(_cts.Token));
    }

    public void Stop()
    {
        _cts.Cancel();
        try
        {
            _task?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
        }

        foreach (var s in _sources)
        {
            try
            {
                s.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            }
            catch (AggregateException)
            {
            }
        }

        _store.ReleaseLease(Owner);
    }

    public void Dispose()
    {
        Stop();
        _cts.Dispose();
    }
}
