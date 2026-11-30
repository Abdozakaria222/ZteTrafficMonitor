namespace ZteTrafficMonitor.Core.Models;

/// <summary>
/// One reading of a cumulative counter pair, already normalised to the home-network user's
/// perspective: Download = bytes delivered towards the home/device, Upload = bytes sent by it.
/// Connectors are responsible for mapping router fields (BytesReceived/BytesSent etc.) correctly.
/// </summary>
public sealed record CounterReading(
    string SourceKey,
    CounterKind Kind,
    string DisplayName,
    long? DownloadBytes,
    long? UploadBytes,
    int CounterBits,
    long? SessionSeconds = null,
    string? DeviceMac = null,
    string? Origin = null);

/// <summary>A device seen in a router device table (DHCP/LAN/WLAN list).</summary>
public sealed record DeviceObservation(
    string Mac,
    string? IPv4,
    IReadOnlyList<string> IPv6,
    string? HostName,
    ConnectionType Connection,
    string? InterfaceName,
    bool Online,
    long? OnlineSeconds = null,
    double? DownloadRateBytesPerSecond = null,
    double? UploadRateBytesPerSecond = null,
    string? RouterDeviceType = null,
    string? Origin = null);

public sealed record RouterIdentity(
    string? Model,
    string? HardwareVersion,
    string? SoftwareVersion,
    string? BootVersion,
    string? SerialNumber,
    string UiFamily);

public sealed record WanStatus(
    bool? Connected,
    string? ConnectionName,
    string? ExternalIPv4,
    long? ConnectionUptimeSeconds,
    string? Detail,
    string? Uplink = null);

/// <summary>Everything collected from all data sources in one polling cycle.</summary>
public sealed class RouterSnapshot
{
    public DateTimeOffset TimestampUtc { get; set; }

    public bool RouterReachable { get; set; }

    public bool Authenticated { get; set; }

    /// <summary>Seconds since the router booted, if any source exposes it (used for reboot detection).</summary>
    public long? RouterUptimeSeconds { get; set; }

    public string? RouterUptimeOrigin { get; set; }

    public RouterIdentity? Identity { get; set; }

    public WanStatus? Wan { get; set; }

    public bool? InternetReachable { get; set; }

    public List<CounterReading> Counters { get; } = new();

    public List<DeviceObservation> Devices { get; } = new();

    /// <summary>This PC's own adapters (IP address, cable or Wi-Fi); used when the router's list does not describe it.</summary>
    public List<DeviceObservation> ThisPc { get; } = new();

    /// <summary>
    /// True when at least one complete device table was read. Only then may devices that are
    /// missing from the list be marked offline.
    /// </summary>
    public bool DeviceListComplete { get; set; }

    public List<string> Errors { get; } = new();

    public List<string> Notes { get; } = new();

    public bool IsSimulation { get; set; }
}

/// <summary>Outcome of one compatibility test.</summary>
public sealed record CapabilityResult(
    string Feature,
    string Title,
    CapabilityStatus Status,
    string Method,
    string Evidence);
