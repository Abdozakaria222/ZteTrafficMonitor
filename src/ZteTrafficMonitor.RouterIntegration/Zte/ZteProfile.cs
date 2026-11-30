using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZteTrafficMonitor.RouterIntegration.Zte;

/// <summary>What an endpoint is used for during collection.</summary>
public enum EndpointPurpose
{
    DeviceInfo,
    RouterUptime,
    WanStatus,
    WanCounters,
    LanCounters,
    WlanCounters,
    Devices,
    OtherCounters,
}

/// <summary>
/// One endpoint the collector reads every cycle, as discovered and verified on THIS router.
/// Classic consoles need the menuView ("View") to be requested before its menuData tag.
/// </summary>
public sealed class ZteEndpointUse
{
    public string? View { get; set; }

    /// <summary>menuData, vueData, vuejsonData or hiddenData.</summary>
    public string Type { get; set; } = "menuData";

    /// <summary>Data tag including any extra query, e.g. "wan_internet_lua.lua&amp;TypeUplink=2&amp;pageType=1".</summary>
    public string Tag { get; set; } = string.Empty;

    public EndpointPurpose Purpose { get; set; }

    public string? ObjectName { get; set; }

    /// <summary>Field holding bytes received by the router interface (or the user download for user-perspective fields).</summary>
    public string? RxField { get; set; }

    public string? TxField { get; set; }

    /// <summary>True when the fields already mean download/upload from the user's side.</summary>
    public bool UserPerspective { get; set; }

    /// <summary>
    /// True for counters measured on the LAN side of the router (ports, SSIDs, devices): bytes the
    /// router RECEIVES there are the device's UPLOAD.
    /// </summary>
    public bool LanSide { get; set; }

    /// <summary>Set by the active/passive direction validation when the firmware labels are reversed.</summary>
    public bool InvertDirection { get; set; }

    public bool DirectionVerified { get; set; }

    public int CounterBits { get; set; } = 64;

    public string? InstanceKeyField { get; set; }

    public bool CountersAreRounded { get; set; }

    /// <summary>Per-device live-rate fields (only used once their unit has been validated).</summary>
    public string? DownRateField { get; set; }

    public string? UpRateField { get; set; }

    /// <summary>Bytes per second represented by one unit of the rate fields; 0 = unit not validated (rates ignored).</summary>
    public double RateBytesPerUnit { get; set; }
}

public sealed class ZteProfile
{
    public const string SettingsKey = "router.zte.profile";

    /// <summary>
    /// Version of the rules that turned discovered pages into endpoint uses. A profile made by
    /// older rules is discovered again automatically (version 2: interface tables with only a
    /// port MAC are counters, not connected devices).
    /// </summary>
    public const int CurrentClassifierVersion = 2;

    /// <summary>Profiles saved before this field existed read as version 1.</summary>
    public int ClassifierVersion { get; set; } = 1;

    public string UiFamily { get; set; } = "unknown";

    public string? FirmwareVersion { get; set; }

    public DateTimeOffset CreatedUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool LogoutVerified { get; set; }

    public List<ZteEndpointUse> Endpoints { get; set; } = new();

    public bool HasPurpose(EndpointPurpose purpose) => Endpoints.Any(e => e.Purpose == purpose);

    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions { WriteIndented = true, PropertyNameCaseInsensitive = true };
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    public static ZteProfile? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<ZteProfile>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
