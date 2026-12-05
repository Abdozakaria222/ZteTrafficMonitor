using Microsoft.Data.Sqlite;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Core.Settings;

namespace ZteTrafficMonitor.Collection;

/// <summary>Thread-safe live state shared with the IPC server / desktop app.</summary>
public sealed class CollectorStatus
{
    private readonly object _lock = new();
    private readonly LinkedList<LivePointDto> _points = new();
    private Dictionary<string, (double? Down, double? Up, string Origin)> _deviceRates = new(StringComparer.Ordinal);
    private ServiceStatusDto _status = new() { StartedUtc = DateTimeOffset.UtcNow };

    public int MaxPoints { get; set; } = 720;

    public ServiceStatusDto GetStatus()
    {
        lock (_lock)
        {
            return new ServiceStatusDto
            {
                ServiceVersion = _status.ServiceVersion,
                Mode = _status.Mode,
                StartedUtc = _status.StartedUtc,
                CollectorActive = _status.CollectorActive,
                Paused = _status.Paused,
                PausedUntilUtc = _status.PausedUntilUtc,
                LeaseOwner = _status.LeaseOwner,
                LastAttemptUtc = _status.LastAttemptUtc,
                LastSuccessUtc = _status.LastSuccessUtc,
                RouterReachable = _status.RouterReachable,
                Authenticated = _status.Authenticated,
                InternetConnected = _status.InternetConnected,
                LastError = _status.LastError,
                IntervalSeconds = _status.IntervalSeconds,
                CurrentDownloadBps = _status.CurrentDownloadBps,
                CurrentUploadBps = _status.CurrentUploadBps,
                AccountingSource = _status.AccountingSource,
                DatabaseOk = _status.DatabaseOk,
                DatabaseError = _status.DatabaseError,
                CredentialsConfigured = _status.CredentialsConfigured,
                CredentialProblem = _status.CredentialProblem,
                ConsecutiveFailures = _status.ConsecutiveFailures,
                RouterUptimeSeconds = _status.RouterUptimeSeconds,
                WanCounterFrozenSinceUtc = _status.WanCounterFrozenSinceUtc,
            };
        }
    }

    public void Update(Action<ServiceStatusDto> change)
    {
        lock (_lock)
        {
            change(_status);
        }
    }

    public void AddPoint(LivePointDto point, Dictionary<string, (double? Down, double? Up, string Origin)> deviceRates)
    {
        lock (_lock)
        {
            _points.AddLast(point);
            while (_points.Count > MaxPoints)
            {
                _points.RemoveFirst();
            }

            _deviceRates = new Dictionary<string, (double? Down, double? Up, string Origin)>(deviceRates, StringComparer.Ordinal);
        }
    }

    public LiveDataDto GetLive()
    {
        lock (_lock)
        {
            return new LiveDataDto
            {
                Points = _points.ToList(),
                Devices = _deviceRates.Select(kv => new DeviceRateDto { Mac = kv.Key, DownloadBps = kv.Value.Down, UploadBps = kv.Value.Up, Origin = kv.Value.Origin }).ToList(),
            };
        }
    }
}

/// <summary>
/// Runs the collection loop: one cycle per configured interval (10-300 s), immediate cycles on
/// request, pause/resume, and resilient error handling (the loop never dies on a bad cycle).
/// </summary>
public sealed class CollectorHost
{
    private readonly Func<CollectionEngine> _engineFactory;
    private readonly Func<AppSettings> _settings;
    private readonly Func<bool> _credentialsConfigured;
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private CollectionEngine? _engine;
    private DateTimeOffset? _pausedUntil;
    private volatile bool _rebuildRequested;

    public CollectorHost(Func<CollectionEngine> engineFactory, Func<AppSettings> settings, Func<bool> credentialsConfigured, string mode)
    {
        _engineFactory = engineFactory;
        _settings = settings;
        _credentialsConfigured = credentialsConfigured;
        Status.Update(s => s.Mode = mode);
    }

    public CollectorStatus Status { get; } = new();

    /// <summary>Raised after every cycle (on the collector thread). Used for alerts.</summary>
    public event Action<CycleResult>? CycleCompleted;

    /// <summary>Raised when a database error occurs (used for the "database error" alert).</summary>
    public event Action<Exception>? DatabaseFailed;

    public event Func<CancellationToken, Task>? Pausing;

    public void TriggerNow() => _wake.Release();

    /// <summary>Recreates the data sources (after credentials or router settings changed).</summary>
    public void RequestRebuild()
    {
        _rebuildRequested = true;
        _wake.Release();
    }

    public void Pause(TimeSpan duration)
    {
        _pausedUntil = DateTimeOffset.UtcNow + duration;
        Status.Update(s =>
        {
            s.Paused = true;
            s.PausedUntilUtc = _pausedUntil;
        });
        _wake.Release();
    }

    public void Resume()
    {
        _pausedUntil = null;
        Status.Update(s =>
        {
            s.Paused = false;
            s.PausedUntilUtc = null;
        });
        _wake.Release();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        Status.Update(s => s.CollectorActive = true);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var settings = _settings();
                Status.Update(s =>
                {
                    s.IntervalSeconds = settings.Collection.IntervalSeconds;
                    s.CredentialsConfigured = _credentialsConfigured();
                });

                if (_pausedUntil is { } until)
                {
                    if (DateTimeOffset.UtcNow < until)
                    {
                        if (Pausing is not null)
                        {
                            await Pausing.Invoke(ct).ConfigureAwait(false);
                        }

                        await WaitAsync(until - DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
                        continue;
                    }

                    Resume();
                }

                await RunOneAsync(ct).ConfigureAwait(false);
                await WaitAsync(TimeSpan.FromSeconds(settings.Collection.IntervalSeconds), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            Status.Update(s => s.CollectorActive = false);
        }
    }

    public async Task RunOneAsync(CancellationToken ct)
    {
        try
        {
            if (_engine is null || _rebuildRequested)
            {
                _rebuildRequested = false;
                _engine = _engineFactory();
            }

            var result = await _engine.RunCycleAsync(ct).ConfigureAwait(false);
            Status.Update(s =>
            {
                s.LastAttemptUtc = result.TimestampUtc;
                s.DatabaseOk = true;
                s.DatabaseError = null;
                if (result.LeaseHeldByOther)
                {
                    s.LeaseOwner = result.LeaseOwner;
                    s.LastError = "Another collector is active (" + result.LeaseOwner + "); this one is on standby to avoid double counting.";
                    return;
                }

                s.LeaseOwner = _engine.OwnerId;
                s.RouterReachable = result.Snapshot.RouterReachable;
                s.Authenticated = result.Snapshot.Authenticated;
                s.InternetConnected = result.Snapshot.InternetReachable;
                s.RouterUptimeSeconds = result.Snapshot.RouterUptimeSeconds;
                s.AccountingSource = result.AccountingSourceKey;
                s.WanCounterFrozenSinceUtc = result.WanCounterFrozenSinceMs is { } frozen ? TimeUtil.FromMs(frozen) : null;
                s.CurrentDownloadBps = result.DownloadBps;
                s.CurrentUploadBps = result.UploadBps;
                if (result.Success)
                {
                    s.LastSuccessUtc = result.TimestampUtc;
                    s.ConsecutiveFailures = 0;
                    s.LastError = result.Snapshot.Errors.Count > 0 ? result.Snapshot.Errors[0] : null;
                }
                else
                {
                    s.ConsecutiveFailures++;
                    s.LastError = result.Snapshot.Errors.Count > 0 ? string.Join(" | ", result.Snapshot.Errors.Take(3)) : "No data received from any source.";
                }
            });

            if (!result.LeaseHeldByOther && result.DownloadBps is not null)
            {
                Status.AddPoint(
                    new LivePointDto { TimestampUtc = result.TimestampUtc, DownloadBps = result.DownloadBps ?? 0, UploadBps = result.UploadBps ?? 0 },
                    result.DeviceRates);
            }

            CycleCompleted?.Invoke(result);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            Status.Update(s =>
            {
                s.DatabaseOk = false;
                s.DatabaseError = ex.Message;
                s.LastError = "Database error: " + ex.Message;
            });
            DatabaseFailed?.Invoke(ex);
        }
        catch (Exception ex)
        {
            Status.Update(s =>
            {
                s.ConsecutiveFailures++;
                s.LastError = ex.GetBaseException().Message;
            });
        }
    }

    private async Task WaitAsync(TimeSpan delay, CancellationToken ct)
    {
        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        await _wake.WaitAsync(delay, ct).ConfigureAwait(false);
    }
}
