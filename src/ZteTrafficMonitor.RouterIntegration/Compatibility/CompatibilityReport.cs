using System.Text.Json;
using System.Text.Json.Serialization;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.RouterIntegration.Compatibility;

public sealed class CompatibilityOptions
{
    public string Host { get; init; } = AppInfo.DefaultRouterHost;

    public bool UseHttps { get; init; }

    public RouterCredentials? Credentials { get; init; }

    /// <summary>Number of counter samples (at least 2) used to test counter behaviour.</summary>
    public int Samples { get; init; } = 3;

    public int SampleIntervalSeconds { get; init; } = 15;

    /// <summary>
    /// Optional: downloads a test file (default 25 MB, counts against the internet package) so
    /// the router counters can be validated against this PC's own adapter counters.
    /// </summary>
    public bool ActiveDownloadTest { get; init; }

    public string ActiveDownloadUrl { get; init; } = "https://speed.cloudflare.com/__down?bytes=25000000";

    public bool TestUpnp { get; init; } = true;

    public bool TestSnmp { get; init; } = true;

    public string SnmpCommunity { get; init; } = "public";

    public int SnmpPort { get; init; } = 161;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Result of the compatibility diagnostic. Contains no passwords and no traffic values of other devices.</summary>
public sealed class CompatibilityReport
{
    public string ToolVersion { get; set; } = AppInfo.BuildVersion;

    public DateTimeOffset StartedUtc { get; set; }

    public DateTimeOffset FinishedUtc { get; set; }

    public string Host { get; set; } = string.Empty;

    public string UiFamily { get; set; } = "unknown";

    public RouterIdentity? Identity { get; set; }

    public List<CapabilityResult> Results { get; set; } = new();

    public List<EndpointInventoryItem> Inventory { get; set; } = new();

    public List<string> SkippedForSafety { get; set; } = new();

    public ZteProfile? Profile { get; set; }

    public string? UpnpLocation { get; set; }

    public List<string> Recommendations { get; set; } = new();

    public List<string> Log { get; set; } = new();

    /// <summary>How the router's login page logs in (endpoint references, masked code excerpts).</summary>
    public List<string> LoginPageAnalysis { get; set; } = new();

    /// <summary>Each login request and how the router answered (no passwords, tokens or cookie values).</summary>
    public List<string> LoginTrace { get; set; } = new();

    /// <summary>
    /// State of the monitoring on this PC when the diagnostic ran (accounting source, frozen
    /// counters, recent accounting events), added by the dashboard from its database.
    /// </summary>
    public List<string> MonitoringState { get; set; } = new();

    public CapabilityStatus StatusOf(string feature) =>
        Results.FirstOrDefault(r => r.Feature == feature)?.Status ?? CapabilityStatus.NotTested;

    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var o = new JsonSerializerOptions { WriteIndented = true };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
}
