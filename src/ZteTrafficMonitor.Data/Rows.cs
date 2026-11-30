using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Data;

public sealed record DeviceRow(
    long Id,
    string Mac,
    string? CustomName,
    string? HostName,
    string? Vendor,
    string? RouterType,
    ConnectionType Connection,
    string? InterfaceName,
    bool RandomizedMac,
    bool IsKnown,
    bool IsThisPc,
    bool Online,
    long FirstSeenMs,
    long LastSeenMs,
    string? LastIPv4,
    string? LastIPv6,
    long? QuotaBytes,
    string? Notes)
{
    public string DisplayName =>
        !string.IsNullOrWhiteSpace(CustomName) ? CustomName!
        : !string.IsNullOrWhiteSpace(HostName) ? HostName!
        : Mac;

    /// <summary>Unknown = the user has neither named the device nor marked it as known.</summary>
    public bool IsUnknown => !IsKnown && string.IsNullOrWhiteSpace(CustomName);
}

public sealed record IpHistoryRow(string Ip, int Family, long FirstSeenMs, long LastSeenMs);

public sealed record SessionRow(long ConnectedMs, long? DisconnectedMs, ConnectionType Connection, string? IPv4);

public sealed record SourceRow(long Id, string Key, CounterKind Kind, string? DisplayName, int CounterBits, long? DeviceId, long? LastSampleMs);

public sealed record SourceInfo(long Id, int CounterBits);

public sealed record DailyUsageRow(string Day, long DownloadBytes, long UploadBytes, long MeasuredBytes, long RecoveredBytes, long EstimatedBytes)
{
    public long Total(bool countUpload) => DownloadBytes + (countUpload ? UploadBytes : 0);
}

public sealed record HourlyUsageRow(string Hour, long DownloadBytes, long UploadBytes);

public sealed record DeviceUsageRow(long DeviceId, string Mac, string DisplayName, CounterKind SourceKind, long DownloadBytes, long UploadBytes)
{
    public long TotalBytes => DownloadBytes + UploadBytes;
}

public sealed record GapRow(long Id, long SourceId, long StartMs, long EndMs, string Reason, bool Recovered)
{
    public long DurationMs => Math.Max(0, EndMs - StartMs);
}

public sealed record BillingCycleRow(long Id, string StartDay, string EndDay, long QuotaBytes, bool CountUpload, long CreatedMs, long? ClosedMs);

public sealed record MonthlySummaryRow(long CycleId, long DownloadBytes, long UploadBytes, long MeasuredBytes, long RecoveredBytes, long EstimatedBytes, long MissingSeconds, long ComputedMs);

public sealed record AlertRow(long Id, long CreatedMs, string Kind, AlertSeverity Severity, string Title, string Message, string DedupKey, bool Acknowledged);

public sealed record EventRow(long Id, long TimestampMs, string Kind, string? Detail);

public sealed record LogRow(long Id, long TimestampMs, string Level, string? Category, string Message);

public sealed record CapabilityRow(string Feature, string? Title, CapabilityStatus Status, string? Method, string? Evidence, long TestedMs);

public sealed record RouterRow(long Id, string Host, string? Model, string? HardwareVersion, string? SoftwareVersion, string? BootVersion, string? UiFamily, long FirstSeenMs, long LastSeenMs);

public sealed record IntervalRow(long Id, long SourceId, long StartMs, long EndMs, long DownloadBytes, long UploadBytes, DataQuality Quality, string? Note);

public sealed record DatabaseStats(long FileBytes, long Devices, long Sources, long Samples, long Intervals, long Alerts, long Events, int SchemaVersion);

public sealed class DeviceApplyResult
{
    public List<DeviceRow> NewDevices { get; } = new();

    public List<DeviceRow> CameOnline { get; } = new();

    public List<DeviceRow> WentOffline { get; } = new();
}

/// <summary>Usage totals split by data quality. Estimated data is reported but never accounted.</summary>
public sealed class UsageTotals
{
    private readonly Dictionary<DataQuality, (long Down, long Up)> _byQuality = new();

    public void Add(DataQuality quality, long down, long up)
    {
        _byQuality.TryGetValue(quality, out var current);
        _byQuality[quality] = (current.Down + down, current.Up + up);
    }

    public (long Down, long Up) Get(DataQuality quality) =>
        _byQuality.TryGetValue(quality, out var v) ? v : (0L, 0L);

    /// <summary>Accounted download = measured + recovered (never estimated).</summary>
    public long DownloadBytes => Get(DataQuality.Measured).Down + Get(DataQuality.Recovered).Down;

    public long UploadBytes => Get(DataQuality.Measured).Up + Get(DataQuality.Recovered).Up;

    public long EstimatedDownloadBytes => Get(DataQuality.Estimated).Down;

    public long EstimatedUploadBytes => Get(DataQuality.Estimated).Up;

    public long RecoveredBytes(bool countUpload) =>
        Get(DataQuality.Recovered).Down + (countUpload ? Get(DataQuality.Recovered).Up : 0);

    public long MeasuredBytes(bool countUpload) =>
        Get(DataQuality.Measured).Down + (countUpload ? Get(DataQuality.Measured).Up : 0);

    public long Accounted(bool countUpload) => DownloadBytes + (countUpload ? UploadBytes : 0);

    public long CombinedBytes => DownloadBytes + UploadBytes;
}
