using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Ipc;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>Talks to the background service over the local named pipe (one request per connection).</summary>
public sealed class ServiceClient
{
    public async Task<IpcResponse?> SendAsync(string command, object? payload = null, int timeoutMs = 4000)
    {
        try
        {
            using var cts = new CancellationTokenSource(timeoutMs);
            using var pipe = new NamedPipeClientStream(".", AppInfo.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await pipe.ConnectAsync(cts.Token).ConfigureAwait(false);
            var request = new IpcRequest
            {
                Command = command,
                Payload = payload is null ? null : JsonSerializer.SerializeToElement(payload, IpcJson.Options),
            };
            await IpcJson.WriteMessageAsync(pipe, request, cts.Token).ConfigureAwait(false);
            return await IpcJson.ReadMessageAsync<IpcResponse>(pipe, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<ServiceStatusDto?> GetStatusAsync()
    {
        var r = await SendAsync(IpcCommands.GetStatus, null, 2500).ConfigureAwait(false);
        return r is { Ok: true } ? IpcJson.Read<ServiceStatusDto>(r.Data) : null;
    }

    public async Task<LiveDataDto?> GetLiveAsync()
    {
        var r = await SendAsync(IpcCommands.GetLive, null, 2500).ConfigureAwait(false);
        return r is { Ok: true } ? IpcJson.Read<LiveDataDto>(r.Data) : null;
    }

    public async Task<List<NotificationDto>?> GetNotificationsAsync(long afterId)
    {
        var r = await SendAsync(IpcCommands.GetNotifications, new GetNotificationsPayload { AfterId = afterId }, 2500).ConfigureAwait(false);
        return r is { Ok: true } ? IpcJson.Read<List<NotificationDto>>(r.Data) ?? new List<NotificationDto>() : null;
    }

    public async Task<(bool Ok, string? Error)> CommandAsync(string command, object? payload = null, int timeoutMs = 8000)
    {
        var r = await SendAsync(command, payload, timeoutMs).ConfigureAwait(false);
        if (r is null)
        {
            return (false, "The monitoring service is not reachable.");
        }

        return (r.Ok, r.Error);
    }

    public async Task<(bool Ok, string? Result)> CommandWithTextAsync(string command, object? payload = null, int timeoutMs = 60000)
    {
        var r = await SendAsync(command, payload, timeoutMs).ConfigureAwait(false);
        if (r is null)
        {
            return (false, "The monitoring service is not reachable.");
        }

        return r.Ok ? (true, IpcJson.Read<string>(r.Data)) : (false, r.Error);
    }
}
