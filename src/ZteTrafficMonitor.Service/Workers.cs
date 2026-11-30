using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Core.Settings;

namespace ZteTrafficMonitor.Service;

/// <summary>Runs the collection loop for the lifetime of the service.</summary>
public sealed class CollectorWorker : BackgroundService
{
    private readonly ServiceRuntime _runtime;
    private readonly ILogger<CollectorWorker> _logger;

    public CollectorWorker(ServiceRuntime runtime, ILogger<CollectorWorker> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _runtime.CheckMonitoringGapAtStartup();
        _runtime.Store.AddEvent("service", "Monitoring service started (" + AppInfo.BuildVersion + ").");
        _logger.LogInformation("Collector loop starting.");
        await _runtime.Collector.RunAsync(stoppingToken).ConfigureAwait(false);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        _runtime.Store.ReleaseLease("service@" + Environment.MachineName);
        _runtime.Store.AddEvent("service", "Monitoring service stopped.");
        _logger.LogInformation("Collector loop stopped.");
    }
}

/// <summary>
/// Local named-pipe server used by the desktop app and the tray notifier. The pipe is limited
/// to this computer: network logons are explicitly denied, interactive users may read/write.
/// One JSON request and one JSON response per connection.
/// </summary>
public sealed class IpcServerWorker : BackgroundService
{
    private readonly ServiceRuntime _runtime;
    private readonly ILogger<IpcServerWorker> _logger;

    public IpcServerWorker(ServiceRuntime runtime, ILogger<IpcServerWorker> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    private static PipeSecurity CreateSecurity()
    {
        var security = new PipeSecurity();
        var me = WindowsIdentity.GetCurrent().User;
        if (me is not null)
        {
            security.AddAccessRule(new PipeAccessRule(me, PipeAccessRights.FullControl, AccessControlType.Allow));
        }

        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        return security;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    AppInfo.PipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    0,
                    0,
                    CreateSecurity());
                await server.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);
                var connected = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connected, stoppingToken), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning("IPC listener error: {Message}", ex.Message);
                await Task.Delay(1000, stoppingToken).ConfigureAwait(false);
            }
            finally
            {
                server?.Dispose();
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var request = await IpcJson.ReadMessageAsync<IpcRequest>(pipe, timeout.Token).ConfigureAwait(false);
                if (request is null)
                {
                    return;
                }

                IpcResponse response;
                try
                {
                    response = Dispatch(request);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    response = IpcResponse.Failure(ex.Message);
                }

                await IpcJson.WriteMessageAsync(pipe, response, timeout.Token).ConfigureAwait(false);
            }
            catch (IOException)
            {
            }
            catch (JsonException)
            {
            }
            catch (InvalidDataException)
            {
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private IpcResponse Dispatch(IpcRequest request)
    {
        switch (request.Command)
        {
            case IpcCommands.Ping:
                return IpcResponse.Success("pong");

            case IpcCommands.GetStatus:
            {
                var status = _runtime.Collector.Status.GetStatus();
                status.CredentialsConfigured = CredentialVault.Exists(AppPaths.MachineCredentialFile);
                status.CredentialProblem = status.CredentialsConfigured ? _runtime.CredentialProblem : null;
                return IpcResponse.Success(status);
            }

            case IpcCommands.GetLive:
                return IpcResponse.Success(_runtime.Collector.Status.GetLive());

            case IpcCommands.GetNotifications:
            {
                var payload = IpcJson.Read<GetNotificationsPayload>(request.Payload) ?? new GetNotificationsPayload();
                var list = _runtime.Store.GetAlertsAfter(payload.AfterId)
                    .Select(a => new NotificationDto
                    {
                        Id = a.Id,
                        CreatedUtc = TimeUtil.FromMs(a.CreatedMs),
                        Kind = a.Kind,
                        Severity = (int)a.Severity,
                        Title = a.Title,
                        Message = a.Message,
                    })
                    .ToList();
                var acknowledged = _runtime.Store.GetAlerts(200).Where(a => a.Acknowledged).Select(a => a.Id).ToHashSet();
                return IpcResponse.Success(list.Where(n => !acknowledged.Contains(n.Id)).ToList());
            }

            case IpcCommands.SetCredentials:
            {
                var payload = IpcJson.Read<SetCredentialsPayload>(request.Payload);
                if (payload is null || string.IsNullOrWhiteSpace(payload.Username) || string.IsNullOrEmpty(payload.Password))
                {
                    return IpcResponse.Failure("Username and password are required.");
                }

                _runtime.SaveCredentials(new RouterCredentials(payload.Username.Trim(), payload.Password));
                _runtime.Collector.TriggerNow();
                return IpcResponse.Success();
            }

            case IpcCommands.ClearCredentials:
                _runtime.ClearCredentials();
                return IpcResponse.Success();

            case IpcCommands.ReloadSettings:
                _runtime.ForceSettingsReload();
                _runtime.ReloadVendors();
                _runtime.Collector.TriggerNow();
                return IpcResponse.Success();

            case IpcCommands.CollectNow:
                _runtime.Collector.TriggerNow();
                return IpcResponse.Success();

            case IpcCommands.PauseCollection:
            {
                var payload = IpcJson.Read<PausePayload>(request.Payload) ?? new PausePayload();
                _runtime.Collector.Pause(TimeSpan.FromMinutes(Math.Clamp(payload.Minutes, 1, 240)));
                _runtime.Store.AddEvent("pause", "Monitoring paused for " + payload.Minutes + " minutes by the user.");
                return IpcResponse.Success();
            }

            case IpcCommands.ResumeCollection:
                _runtime.Collector.Resume();
                _runtime.Store.AddEvent("pause", "Monitoring resumed by the user.");
                return IpcResponse.Success();

            case IpcCommands.BackupNow:
                return IpcResponse.Success(_runtime.Backups.CreateBackup("manual"));

            case IpcCommands.RestoreBackup:
            {
                var payload = IpcJson.Read<RestorePayload>(request.Payload);
                if (payload is null || string.IsNullOrWhiteSpace(payload.BackupFile))
                {
                    return IpcResponse.Failure("No backup file given.");
                }

                var full = Path.GetFullPath(payload.BackupFile);
                var backupRoot = Path.GetFullPath(AppPaths.BackupDir) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(backupRoot, StringComparison.OrdinalIgnoreCase))
                {
                    return IpcResponse.Failure("Only files inside the backup folder can be restored.");
                }

                _runtime.Collector.Pause(TimeSpan.FromMinutes(2));
                Thread.Sleep(1500);
                var safety = _runtime.Database.RestoreFrom(full, AppPaths.BackupDir);
                _runtime.Store.AddEvent("restore", "Database restored from " + Path.GetFileName(full) + "; previous database kept as " + Path.GetFileName(safety) + ".");
                _runtime.ForceSettingsReload();
                _runtime.Collector.Resume();
                return IpcResponse.Success(safety);
            }

            default:
                return IpcResponse.Failure("Unknown command: " + request.Command);
        }
    }
}

/// <summary>Backups, retention, database optimisation and billing-cycle housekeeping.</summary>
public sealed class MaintenanceWorker : BackgroundService
{
    private readonly ServiceRuntime _runtime;
    private readonly ILogger<MaintenanceWorker> _logger;
    private DateTime _lastOptimizeUtc = DateTime.UtcNow;

    public MaintenanceWorker(ServiceRuntime runtime, ILogger<MaintenanceWorker> logger)
    {
        _runtime = runtime;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken).ConfigureAwait(false);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                RunOnce(_runtime.Settings);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Maintenance failed: {Message}", ex.Message);
            }

            await Task.Delay(TimeSpan.FromHours(1), stoppingToken).ConfigureAwait(false);
        }
    }

    private void RunOnce(AppSettings settings)
    {
        _runtime.Usage.EnsureCycles(settings);

        if (settings.Backup.AutomaticBackup)
        {
            var last = _runtime.Backups.LastBackupUtc();
            if (last is null || DateTime.UtcNow - last.Value > TimeSpan.FromHours(settings.Backup.IntervalHours))
            {
                var file = _runtime.Backups.CreateBackup("auto");
                var removed = _runtime.Backups.Rotate(settings.Backup.KeepCount);
                _runtime.Store.AddEvent("backup", "Automatic backup " + Path.GetFileName(file) + " created; " + removed + " old backup(s) removed.");
            }
        }

        var nowMs = TimeUtil.ToMs(DateTimeOffset.UtcNow);
        if (settings.Collection.RawSampleRetentionDays > 0)
        {
            _runtime.Store.PruneRawSamples(nowMs - (settings.Collection.RawSampleRetentionDays * 86_400_000L));
        }

        if (settings.Collection.IntervalRetentionDays > 0)
        {
            _runtime.Store.PruneIntervals(nowMs - (settings.Collection.IntervalRetentionDays * 86_400_000L));
        }

        _runtime.Store.PruneLogs(nowMs - (400L * 86_400_000L));

        if (_runtime.Vendors.Count > 0)
        {
            _runtime.Store.UpdateMissingVendors(mac => _runtime.Vendors.Lookup(mac));
        }

        if (DateTime.UtcNow - _lastOptimizeUtc > TimeSpan.FromDays(1))
        {
            _lastOptimizeUtc = DateTime.UtcNow;
            _runtime.Store.Optimize();
        }
    }
}
