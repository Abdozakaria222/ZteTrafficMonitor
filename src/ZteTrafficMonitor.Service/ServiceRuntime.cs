using System.Globalization;
using Microsoft.Extensions.Logging;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Collection;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Core.Settings;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Reporting;
using ZteTrafficMonitor.RouterIntegration;
using ZteTrafficMonitor.RouterIntegration.Vendors;

namespace ZteTrafficMonitor.Service;

/// <summary>Everything the background service owns: database, settings, collector, alerts and backups.</summary>
public sealed class ServiceRuntime
{
    private readonly ILogger<ServiceRuntime> _logger;
    private readonly object _settingsLock = new();
    private AppSettings _settings;
    private long _settingsVersion;
    private DateTime _settingsCheckedUtc = DateTime.MinValue;
    private List<IDataSource> _sources = new();
    private string? _routerSignature;

    public ServiceRuntime(ILogger<ServiceRuntime> logger)
    {
        _logger = logger;
        AppPaths.EnsureDataFolders();
        Database = new TrafficDatabase(AppPaths.DatabaseFile);
        Database.Initialize();
        Store = new TrafficStore(Database);
        _settings = Store.LoadSettings();
        _settingsVersion = Store.GetSettingsVersion();
        _routerSignature = RouterSignature(_settings);
        Usage = new UsageService(Store, SystemClock.Instance);
        Alerts = new AlertEvaluator(Store, Usage);
        Backups = new BackupManager(Database, AppPaths.BackupDir);
        Vendors = OuiVendorLookup.LoadOrEmpty(AppPaths.OuiFile);
        Collector = new CollectorHost(CreateEngine, () => Settings, () => CredentialVault.Exists(AppPaths.MachineCredentialFile), "Service");
        Collector.CycleCompleted += OnCycleCompleted;
        Collector.DatabaseFailed += ex => Alerts.RaiseDatabaseError(ex.Message, TimeUtil.ToMs(DateTimeOffset.UtcNow), Settings);
        Collector.Pausing += ReleaseRouterSessionsAsync;
        _logger.LogInformation("Service runtime started. Data folder: {Folder}", AppPaths.Root);
    }

    public TrafficDatabase Database { get; }

    public TrafficStore Store { get; }

    public UsageService Usage { get; }

    public AlertEvaluator Alerts { get; }

    public BackupManager Backups { get; }

    public OuiVendorLookup Vendors { get; private set; }

    public CollectorHost Collector { get; }

    /// <summary>Settings are re-read from the database (at most every 5 s) so desktop changes apply without restarting.</summary>
    public AppSettings Settings
    {
        get
        {
            lock (_settingsLock)
            {
                if (DateTime.UtcNow - _settingsCheckedUtc > TimeSpan.FromSeconds(5))
                {
                    _settingsCheckedUtc = DateTime.UtcNow;
                    try
                    {
                        var version = Store.GetSettingsVersion();
                        if (version != _settingsVersion)
                        {
                            _settingsVersion = version;
                            _settings = Store.LoadSettings();
                            var signature = RouterSignature(_settings);
                            if (signature != _routerSignature)
                            {
                                _routerSignature = signature;
                                Collector.RequestRebuild();
                            }
                        }
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex)
                    {
                        _logger.LogWarning("Could not reload settings: {Message}", ex.Message);
                    }
                }

                return _settings;
            }
        }
    }

    public void ForceSettingsReload()
    {
        lock (_settingsLock)
        {
            _settingsCheckedUtc = DateTime.MinValue;
        }

        _ = Settings;
        Collector.RequestRebuild();
    }

    private static string RouterSignature(AppSettings s) =>
        string.Join("|", s.Router.Host, s.Router.UseHttps, s.Router.Username, s.Router.EnableWebInterface, s.Router.EnableUpnp,
            s.Router.EnableSnmp, s.Router.SnmpCommunity, s.Router.SnmpPort, s.Router.EnableLocalAdapter, s.Router.ReleaseSessionAfterEachPoll,
            s.Router.AcceptSelfSignedCertificate, s.Router.PinnedCertificateSha256, s.Router.RequestTimeoutSeconds);

    /// <summary>Why the saved password could not be used (null when it loaded or none is saved).</summary>
    public string? CredentialProblem { get; private set; }

    public RouterCredentials? LoadCredentials()
    {
        var creds = CredentialVault.Load(CredentialScope.Machine, AppPaths.MachineCredentialFile, out var problem);
        if (problem != CredentialProblem)
        {
            CredentialProblem = problem;
            if (problem is not null)
            {
                _logger.LogWarning("The saved router password could not be used: {Problem}", problem);
            }
        }

        if (creds is null)
        {
            return null;
        }

        // The username field in the settings wins if the user changed it without re-entering the password.
        return creds;
    }

    public void SaveCredentials(RouterCredentials credentials)
    {
        CredentialVault.Save(credentials, CredentialScope.Machine, AppPaths.MachineCredentialFile);

        // Read it back the way the collector will, so a file the service cannot use is reported
        // to the user right away instead of failing silently later.
        var check = LoadCredentials();
        Store.AddEvent("credentials", "Router credentials were updated (the password is never logged).");
        Collector.RequestRebuild();
        if (check is null)
        {
            throw new InvalidOperationException("The password was saved but the service cannot read it back: " + (CredentialProblem ?? "unknown reason") + ".");
        }

        _logger.LogInformation("Router credentials saved; the service can read them.");
    }

    public void ClearCredentials()
    {
        CredentialVault.Delete(AppPaths.MachineCredentialFile);
        Store.AddEvent("credentials", "Router credentials were removed.");
        Collector.RequestRebuild();
    }

    public void ReloadVendors() => Vendors = OuiVendorLookup.LoadOrEmpty(AppPaths.OuiFile);

    private CollectionEngine CreateEngine()
    {
        foreach (var old in _sources)
        {
            try
            {
                old.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(5));
            }
            catch (AggregateException)
            {
            }
        }

        var settings = Settings;
        _sources = DataSourceFactory.CreateReal(settings, LoadCredentials, key => Store.GetValue(key), (key, value) => Store.SetValue(key, value), () => CredentialProblem);
        _logger.LogInformation("Data sources: {Sources}", string.Join(", ", _sources.Select(s => s.Name)));
        return new CollectionEngine(Store, _sources, () => Settings, SystemClock.Instance, mac => Vendors.Lookup(mac), "service@" + Environment.MachineName);
    }

    private async Task ReleaseRouterSessionsAsync(CancellationToken ct)
    {
        foreach (var s in _sources)
        {
            try
            {
                await s.ReleaseAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogDebug("Release failed: {Message}", ex.Message);
            }
        }
    }

    private void OnCycleCompleted(CycleResult result)
    {
        if (result.LeaseHeldByOther)
        {
            return;
        }

        LogCycle(result);
        var settings = Settings;
        try
        {
            var status = Collector.Status.GetStatus();
            var observation = new CycleObservation(
                TimeUtil.ToMs(result.TimestampUtc),
                result.Snapshot.RouterReachable,
                result.Snapshot.InternetReachable,
                status.ConsecutiveFailures,
                result.Devices?.NewDevices ?? new List<DeviceRow>(),
                result.Devices?.CameOnline ?? new List<DeviceRow>(),
                result.RouterRebootDetected);
            Alerts.Evaluate(observation, settings);

            foreach (var closed in Usage.EnsureCycles(settings))
            {
                if (settings.Reports.AutoCycleReport)
                {
                    WriteCycleReport(closed, settings);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Post-cycle processing failed: {Message}", ex.Message);
        }
    }

    private string _lastCycleNotes = string.Empty;

    /// <summary>
    /// Writes what matters for support to the service log: accounting decisions and counter
    /// events, and the sources' notes and errors whenever they change (not every cycle).
    /// </summary>
    private void LogCycle(CycleResult result)
    {
        foreach (var e in result.Events)
        {
            _logger.LogInformation("Accounting: {Event}", Core.Logging.Redactor.RedactSecrets(e));
        }

        var notes = string.Join(" | ", result.Snapshot.Errors.Concat(result.Snapshot.Notes).Distinct(StringComparer.Ordinal));
        if (!string.Equals(notes, _lastCycleNotes, StringComparison.Ordinal))
        {
            _lastCycleNotes = notes;
            if (notes.Length == 0)
            {
                _logger.LogInformation("Collection: no problems reported (accounting source {Source}).", result.AccountingSourceKey ?? "none");
            }
            else
            {
                _logger.LogWarning("Collection: {Notes} (accounting source {Source}).", Core.Logging.Redactor.RedactSecrets(notes), result.AccountingSourceKey ?? "none");
            }
        }
    }

    private void WriteCycleReport(BillingCycleRow cycle, AppSettings settings)
    {
        try
        {
            var from = TimeUtil.ParseDay(cycle.StartDay);
            var to = TimeUtil.ParseDay(cycle.EndDay);
            var report = ReportBuilder.Build(Store, Usage, settings, from, to);
            var name = "cycle-" + cycle.StartDay + "_" + cycle.EndDay;
            var folder = AppPaths.ReportDir;
            Directory.CreateDirectory(folder);
            switch (settings.Reports.AutoReportFormat.ToLowerInvariant())
            {
                case "pdf":
                    PdfReportExporter.Write(report, Path.Combine(folder, name + ".pdf"));
                    break;
                case "csv":
                    CsvReportExporter.Write(report, Path.Combine(folder, name + ".csv"));
                    break;
                default:
                    XlsxReportExporter.Write(report, Path.Combine(folder, name + ".xlsx"));
                    break;
            }

            Store.AddEvent("report", "Automatic report written for cycle " + cycle.StartDay + " .. " + cycle.EndDay + ".");
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Automatic report failed: {Message}", ex.Message);
        }
    }

    /// <summary>Raises the "monitoring stopped" alert when the previous run ended long ago.</summary>
    public void CheckMonitoringGapAtStartup()
    {
        var last = Store.GetValue("state.last_cycle_ms");
        if (!long.TryParse(last, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lastMs))
        {
            return;
        }

        var nowMs = TimeUtil.ToMs(DateTimeOffset.UtcNow);
        var settings = Settings;
        if (nowMs - lastMs > (3L * settings.Collection.IntervalSeconds * 1000) + 120_000)
        {
            Alerts.RaiseMonitoringGap(lastMs, nowMs, settings);
            Store.AddEvent("monitoring-gap", "Monitoring was not running for " + TimeUtil.FormatDuration(nowMs - lastMs) + ".");
        }
    }
}
