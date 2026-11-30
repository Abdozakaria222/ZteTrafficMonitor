using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZteTrafficMonitor.Core.Settings;

/// <summary>
/// All user-configurable settings. Stored as one JSON document in the SQLite "settings" table
/// so the service and the desktop app always see the same configuration.
/// The router password is NOT part of this object (see CredentialVault).
/// </summary>
public sealed class AppSettings
{
    public RouterSettings Router { get; set; } = new();

    public CollectionSettings Collection { get; set; } = new();

    public BillingSettings Billing { get; set; } = new();

    public AlertSettings Alerts { get; set; } = new();

    public UiSettings Ui { get; set; } = new();

    public BackupSettings Backup { get; set; } = new();

    public ReportSettings Reports { get; set; } = new();

    public AppSettings Clone() => SettingsSerializer.Deserialize(SettingsSerializer.Serialize(this));

    /// <summary>Clamps values into safe ranges (interval 10..300 s etc.).</summary>
    public void Normalize()
    {
        Collection.IntervalSeconds = Math.Clamp(Collection.IntervalSeconds, 10, 300);
        Collection.MaxPlausibleMbps = Math.Clamp(Collection.MaxPlausibleMbps, 10, 10_000);
        Collection.RawSampleRetentionDays = Math.Clamp(Collection.RawSampleRetentionDays, 0, 3650);
        Collection.IntervalRetentionDays = Math.Clamp(Collection.IntervalRetentionDays, 0, 3650);
        Billing.CycleStartDay = Math.Clamp(Billing.CycleStartDay, 1, 31);
        if (Billing.QuotaValue < 0)
        {
            Billing.QuotaValue = 0;
        }

        Router.RequestTimeoutSeconds = Math.Clamp(Router.RequestTimeoutSeconds, 3, 60);
        Router.SnmpPort = Math.Clamp(Router.SnmpPort, 1, 65535);
        Backup.IntervalHours = Math.Clamp(Backup.IntervalHours, 1, 24 * 30);
        Backup.KeepCount = Math.Clamp(Backup.KeepCount, 1, 365);
        Alerts.SpikeMultiplier = Math.Clamp(Alerts.SpikeMultiplier, 1.5, 50);
        if (string.IsNullOrWhiteSpace(Router.Host))
        {
            Router.Host = AppInfo.DefaultRouterHost;
        }

        Router.Host = Router.Host.Trim();
        Alerts.UsageThresholds = (Alerts.UsageThresholds ?? new List<int>())
            .Where(t => t > 0 && t <= 200)
            .Distinct()
            .OrderBy(t => t)
            .ToList();
    }
}

public sealed class RouterSettings
{
    public string Host { get; set; } = AppInfo.DefaultRouterHost;

    public bool UseHttps { get; set; }

    public string Username { get; set; } = "admin";

    /// <summary>ZTE routers use self-signed certificates. Only the configured router host is trusted.</summary>
    public bool AcceptSelfSignedCertificate { get; set; } = true;

    /// <summary>SHA-256 thumbprint pinned on first successful HTTPS connection (trust on first use).</summary>
    public string? PinnedCertificateSha256 { get; set; }

    public int RequestTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Log out after every poll to free the router's limited admin sessions. Only honoured when
    /// the compatibility diagnostic verified that logout works on this firmware.
    /// </summary>
    public bool ReleaseSessionAfterEachPoll { get; set; }

    public bool EnableWebInterface { get; set; } = true;

    public bool EnableUpnp { get; set; } = true;

    public bool EnableSnmp { get; set; }

    public string SnmpCommunity { get; set; } = "public";

    public int SnmpPort { get; set; } = 161;

    /// <summary>Measure this PC's own adapter counters (exact for this PC, includes LAN traffic).</summary>
    public bool EnableLocalAdapter { get; set; } = true;

    /// <summary>
    /// Opt-in: integrate per-device live rates into ESTIMATED per-device usage when the router has
    /// no per-device byte counters. Estimated data is labelled and never added to measured totals.
    /// </summary>
    public bool EnableRateEstimation { get; set; }
}

public sealed class CollectionSettings
{
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>Source key forced as the accounting source; null = automatic best source.</summary>
    public string? PreferredWanSource { get; set; }

    /// <summary>Upper bound used to reject impossible counter jumps (VDSL is far below 1 Gbps).</summary>
    public int MaxPlausibleMbps { get; set; } = 1000;

    public int RawSampleRetentionDays { get; set; } = 60;

    public int IntervalRetentionDays { get; set; } = 400;

    /// <summary>When the router WAN state is unknown, probe 1.1.1.1:443 (TCP handshake only).</summary>
    public bool InternetProbeEnabled { get; set; } = true;

    public string InternetProbeHost { get; set; } = "1.1.1.1";

    public int InternetProbePort { get; set; } = 443;
}

public sealed class BillingSettings
{
    public double QuotaValue { get; set; } = 140;

    public DisplayUnit QuotaUnit { get; set; } = DisplayUnit.GB;

    /// <summary>Day of month on which a new cycle starts (1..31; clamped for short months).</summary>
    public int CycleStartDay { get; set; } = 1;

    public bool AutomaticMonthlyCycle { get; set; } = true;

    /// <summary>Used when AutomaticMonthlyCycle is false.</summary>
    public DateOnly? CustomStart { get; set; }

    public DateOnly? CustomEnd { get; set; }

    /// <summary>True = Download + Upload accounting; false = download-only accounting.</summary>
    public bool CountUpload { get; set; } = true;

    public long QuotaBytes => ByteUnits.FromUnit(QuotaValue, QuotaUnit);
}

public sealed class AlertSettings
{
    public List<int> UsageThresholds { get; set; } = new() { 50, 75, 90, 95, 100 };

    public bool UsageAlerts { get; set; } = true;

    public bool UnusualConsumption { get; set; } = true;

    public bool NewDevice { get; set; } = true;

    public bool UnknownDevice { get; set; } = true;

    public bool RouterDisconnected { get; set; } = true;

    public bool InternetDisconnected { get; set; } = true;

    public bool MonitoringStopped { get; set; } = true;

    public bool DatabaseError { get; set; } = true;

    public bool TrafficSpike { get; set; } = true;

    public bool DeviceQuota { get; set; } = true;

    /// <summary>An hour is a spike when it exceeds this multiple of the typical (median) hour.</summary>
    public double SpikeMultiplier { get; set; } = 4.0;

    /// <summary>Hours below this size are never reported as spikes.</summary>
    public long SpikeMinimumBytes { get; set; } = 1_000_000_000;

    public bool DesktopNotifications { get; set; } = true;
}

public sealed class UiSettings
{
    /// <summary>"en" or "ar".</summary>
    public string Language { get; set; } = "en";

    /// <summary>"Light" or "Dark".</summary>
    public string Theme { get; set; } = "Light";

    public DisplayUnit Unit { get; set; } = DisplayUnit.GB;
}

public sealed class BackupSettings
{
    public bool AutomaticBackup { get; set; } = true;

    public int IntervalHours { get; set; } = 24;

    public int KeepCount { get; set; } = 14;
}

public sealed class ReportSettings
{
    /// <summary>Write a report automatically when a billing cycle closes.</summary>
    public bool AutoCycleReport { get; set; } = true;

    /// <summary>"xlsx", "csv" or "pdf".</summary>
    public string AutoReportFormat { get; set; } = "xlsx";
}

public static class SettingsSerializer
{
    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
        };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public static string Serialize(AppSettings settings) => JsonSerializer.Serialize(settings, Options);

    public static AppSettings Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new AppSettings();
        }

        try
        {
            var s = JsonSerializer.Deserialize<AppSettings>(json, Options) ?? new AppSettings();
            s.Normalize();
            return s;
        }
        catch (JsonException)
        {
            return new AppSettings();
        }
    }
}
