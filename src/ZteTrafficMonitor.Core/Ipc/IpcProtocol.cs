using System.Text;
using System.Text.Json;

namespace ZteTrafficMonitor.Core.Ipc;

/// <summary>Commands understood by the background service over the local named pipe.</summary>
public static class IpcCommands
{
    public const string Ping = "Ping";
    public const string GetStatus = "GetStatus";
    public const string GetLive = "GetLive";
    public const string GetNotifications = "GetNotifications";
    public const string SetCredentials = "SetCredentials";
    public const string ClearCredentials = "ClearCredentials";
    public const string ReloadSettings = "ReloadSettings";
    public const string CollectNow = "CollectNow";
    public const string PauseCollection = "PauseCollection";
    public const string ResumeCollection = "ResumeCollection";
    public const string BackupNow = "BackupNow";
    public const string RestoreBackup = "RestoreBackup";
}

public sealed class IpcRequest
{
    public string Command { get; set; } = string.Empty;

    public JsonElement? Payload { get; set; }
}

public sealed class IpcResponse
{
    public bool Ok { get; set; }

    public string? Error { get; set; }

    public JsonElement? Data { get; set; }

    public static IpcResponse Success(object? data = null) => new()
    {
        Ok = true,
        Data = data is null ? null : JsonSerializer.SerializeToElement(data, IpcJson.Options),
    };

    public static IpcResponse Failure(string error) => new() { Ok = false, Error = error };
}

public sealed class ServiceStatusDto
{
    public string ServiceVersion { get; set; } = AppInfo.BuildVersion;

    public string Mode { get; set; } = "Service";

    public DateTimeOffset StartedUtc { get; set; }

    public bool CollectorActive { get; set; }

    public bool Paused { get; set; }

    public DateTimeOffset? PausedUntilUtc { get; set; }

    public string? LeaseOwner { get; set; }

    public DateTimeOffset? LastAttemptUtc { get; set; }

    public DateTimeOffset? LastSuccessUtc { get; set; }

    public bool RouterReachable { get; set; }

    public bool Authenticated { get; set; }

    public bool? InternetConnected { get; set; }

    public string? LastError { get; set; }

    public int IntervalSeconds { get; set; }

    public double? CurrentDownloadBps { get; set; }

    public double? CurrentUploadBps { get; set; }

    public string? AccountingSource { get; set; }

    public bool DatabaseOk { get; set; } = true;

    public string? DatabaseError { get; set; }

    public bool CredentialsConfigured { get; set; }

    /// <summary>Why a saved password cannot be used (unreadable file, decryption failure); null when fine.</summary>
    public string? CredentialProblem { get; set; }

    public int ConsecutiveFailures { get; set; }

    public long? RouterUptimeSeconds { get; set; }

    /// <summary>
    /// Since when the internet counter used for accounting has been frozen at its 32-bit maximum
    /// (traffic is not measured until it restarts); null while it counts normally.
    /// </summary>
    public DateTimeOffset? WanCounterFrozenSinceUtc { get; set; }
}

public sealed class LivePointDto
{
    public DateTimeOffset TimestampUtc { get; set; }

    public double DownloadBps { get; set; }

    public double UploadBps { get; set; }
}

public sealed class DeviceRateDto
{
    public string Mac { get; set; } = string.Empty;

    public double? DownloadBps { get; set; }

    public double? UploadBps { get; set; }

    /// <summary>"counter" when computed from per-device byte counters, "router-rate" when reported live.</summary>
    public string Origin { get; set; } = string.Empty;
}

public sealed class LiveDataDto
{
    public List<LivePointDto> Points { get; set; } = new();

    public List<DeviceRateDto> Devices { get; set; } = new();
}

public sealed class NotificationDto
{
    public long Id { get; set; }

    public DateTimeOffset CreatedUtc { get; set; }

    public string Kind { get; set; } = string.Empty;

    public int Severity { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
}

public sealed class SetCredentialsPayload
{
    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;
}

public sealed class GetNotificationsPayload
{
    public long AfterId { get; set; }
}

public sealed class PausePayload
{
    public int Minutes { get; set; } = 10;
}

public sealed class RestorePayload
{
    public string BackupFile { get; set; } = string.Empty;
}

public static class IpcJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = false,
    };

    /// <summary>Maximum size of one message (1 MiB) - protects the service from abuse.</summary>
    public const int MaxMessageBytes = 1024 * 1024;

    public static T? Read<T>(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind == JsonValueKind.Undefined || element.Value.ValueKind == JsonValueKind.Null)
        {
            return default;
        }

        return element.Value.Deserialize<T>(Options);
    }

    /// <summary>Writes one UTF-8 JSON message terminated by '\n'.</summary>
    public static async Task WriteMessageAsync<T>(Stream stream, T message, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(message, Options);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Reads one '\n'-terminated JSON message; returns null at end of stream.</summary>
    public static async Task<T?> ReadMessageAsync<T>(Stream stream, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0)
            {
                if (buffer.Length == 0)
                {
                    return default;
                }

                break;
            }

            if (one[0] == (byte)'\n')
            {
                break;
            }

            buffer.WriteByte(one[0]);
            if (buffer.Length > MaxMessageBytes)
            {
                throw new InvalidDataException("IPC message too large.");
            }
        }

        var text = Encoding.UTF8.GetString(buffer.ToArray());
        return JsonSerializer.Deserialize<T>(text, Options);
    }
}
