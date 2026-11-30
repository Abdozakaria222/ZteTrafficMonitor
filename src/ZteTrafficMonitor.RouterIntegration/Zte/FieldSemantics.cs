using System.Globalization;
using System.Text.RegularExpressions;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.RouterIntegration.Zte;

/// <summary>
/// Knowledge about the field names used by ZTE firmwares (and TR-098/TR-181 data models).
/// Field names are matched case-insensitively. Nothing here is assumed to exist on a given
/// firmware: the discovery step records which of these names were actually returned.
/// </summary>
public static partial class FieldSemantics
{
    /// <summary>Byte counters seen from the router interface's point of view (RX = received by the router).</summary>
    public static readonly string[] RouterRxBytes =
    {
        "BytesReceived", "ReceivedBytes", "RxBytes", "RecvBytes", "RcvBytes", "InBytes", "InOctets", "BytesRcvd",
        "TotalBytesReceived", "RxByte", "RecvByte", "Rx_Bytes", "IfInOctets", "BytesRecv", "RxTotalBytes", "rx_bytes",
    };

    public static readonly string[] RouterTxBytes =
    {
        "BytesSent", "BytesSend", "SentBytes", "SendBytes", "TxBytes", "OutBytes", "OutOctets", "TotalBytesSent",
        "TxByte", "SendByte", "Tx_Bytes", "IfOutOctets", "TxTotalBytes", "tx_bytes",
    };

    /// <summary>Counters already expressed from the user's side (download / upload).</summary>
    public static readonly string[] UserDownloadBytes =
    {
        "DownloadBytes", "DownBytes", "DownFlow", "DownTraffic", "TotalDownload", "DlBytes", "DownloadTraffic", "DownTotal",
    };

    public static readonly string[] UserUploadBytes =
    {
        "UploadBytes", "UpBytes", "UpFlow", "UpTraffic", "TotalUpload", "UlBytes", "UploadTraffic", "UpTotal",
    };

    public static readonly string[] RateFields =
    {
        "UpRate", "DownRate", "TxRate", "RxRate", "UpSpeed", "DownSpeed", "CurrentUpRate", "CurrentDownRate",
        "RealUpRate", "RealDownRate", "UploadSpeed", "DownloadSpeed", "up_rate", "down_rate",
    };

    public static readonly string[] MacFields =
    {
        "MACAddress", "MacAddr", "MACAddr", "MAC", "Mac", "HostMAC", "StaMac", "DevMac", "AssociatedDeviceMACAddress", "mac_addr", "PhysAddress",
    };

    public static readonly string[] IPv4Fields =
    {
        "IPAddress", "IPAddr", "IpAddr", "IP", "IPv4Address", "IPV4Address", "HostIP", "StaIP", "AssociatedDeviceIPAddress", "ip_addr",
    };

    public static readonly string[] IPv6Fields =
    {
        "IPv6Address", "IPV6Address", "IPv6Addr", "IPv6GUA", "IPV6GuaAddr", "ipv6_gua", "Ipv6Addr", "IPv6", "IPV6", "IPv6GlobalAddress",
    };

    public static readonly string[] HostNameFields =
    {
        "HostName", "Hostname", "DevName", "DeviceName", "Name", "hostname", "ClientName",
    };

    public static readonly string[] OnlineFields = { "Active", "Online", "IsOnline", "Connected", "OnlineStatus" };

    public static readonly string[] OnlineSecondsFields = { "OnlineTime", "LinkTime", "OnlineDuration", "AssociatedTime", "Duration", "ConnectedTime" };

    public static readonly string[] InterfaceFields =
    {
        "Interface", "Port", "AliasName", "ConnType", "NetworkType", "SSID", "ESSID", "Band", "WLANName", "LinkType", "AccessType", "IfType", "iface_type",
    };

    public static readonly string[] RouterUptimeFields = { "PowerOnTime", "SysUpTime", "DeviceUpTime", "DevUpTime", "RunTime", "SystemUpTime" };

    public static readonly string[] ModelFields = { "ModelName", "Model", "DevModel", "ProductClass", "ProductName", "DeviceType" };

    public static readonly string[] HardwareFields = { "HardwareVer", "HardwareVersion", "HWVer", "HwVersion" };

    public static readonly string[] SoftwareFields = { "SoftwareVer", "SoftwareVersion", "SWVer", "SwVersion", "FirmwareVersion", "FirmwareVer" };

    public static readonly string[] BootFields = { "BootVer", "BootVersion", "BootLoaderVersion" };

    public static readonly string[] SerialFields = { "SerialNumber", "SerialNo", "SN", "Serial" };

    public static readonly string[] WanStatusFields = { "ConnStatus", "ConnectionStatus", "IPv4ConnStatus", "WANStatus", "LinkStatus" };

    public static readonly string[] WanNameFields = { "WANCName", "ConnName", "WANName", "Name", "ConnectionName" };

    public static readonly string[] WanUptimeFields = { "UpTime", "Uptime", "OnlineTime", "ConnectionTime", "OnlineDuration" };

    public static readonly string[] WanIpFields = { "IPAddress", "ExternalIPAddress", "IPv4Address", "WanIP", "IPAddr" };

    public static readonly string[] StatusFields = { "Status", "LinkStatus", "Enable" };

    public static readonly string[] InstanceIdFields = { "_InstID", "InstID", "Alias", "AliasName", "Name", "ESSID", "SSID" };

    public static string? FindField(IReadOnlyDictionary<string, string> instance, IEnumerable<string> candidates)
    {
        foreach (var c in candidates)
        {
            foreach (var key in instance.Keys)
            {
                if (string.Equals(key, c, StringComparison.OrdinalIgnoreCase))
                {
                    return key;
                }
            }
        }

        return null;
    }

    public static bool HasAny(IReadOnlyDictionary<string, string> instance, IEnumerable<string> candidates) =>
        FindField(instance, candidates) is not null;

    public static long? ParseLong(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var v = value.Trim();
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
        {
            return l;
        }

        if (ulong.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ul))
        {
            // Values above long.MaxValue cannot occur for real traffic; clamp defensively.
            return ul > long.MaxValue ? long.MaxValue : (long)ul;
        }

        return null;
    }

    /// <summary>True when the text is a plain non-negative integer (a real byte counter, not "1.2 GB").</summary>
    public static bool IsPlainCounter(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim().All(char.IsDigit);

    public static bool? ParseOnline(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var v = value.Trim().ToLowerInvariant();
        return v switch
        {
            "1" or "true" or "yes" or "up" or "online" or "connected" or "active" or "on" or "linkup" or "link up" => true,
            "0" or "false" or "no" or "down" or "offline" or "disconnected" or "inactive" or "off" or "nolink" or "no link"
                or "linkdown" or "link down" or "unplugged" or "notpresent" => false,
            _ => null,
        };
    }

    [GeneratedRegex(@"(?i)^\s*(?:(?<d>\d+)\s*(?:days?|d)[\s,]*)?(?<h>\d{1,2}):(?<m>\d{1,2}):(?<s>\d{1,2})\s*$")]
    private static partial Regex DayClock();

    [GeneratedRegex(@"(?i)(?<n>\d+)\s*(?<u>days?|d|hours?|hrs?|h|minutes?|mins?|m|seconds?|secs?|s)\b")]
    private static partial Regex UnitParts();

    /// <summary>Parses uptime strings: "12345", "1 days 02:03:04", "02:03:04", "1d 2h 3m 4s", "3 hours 2 min".</summary>
    public static long? ParseDurationSeconds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var v = value.Trim();
        if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plain))
        {
            return plain >= 0 ? plain : null;
        }

        var dc = DayClock().Match(v);
        if (dc.Success)
        {
            long days = dc.Groups["d"].Success ? long.Parse(dc.Groups["d"].Value, CultureInfo.InvariantCulture) : 0;
            return days * 86400
                   + long.Parse(dc.Groups["h"].Value, CultureInfo.InvariantCulture) * 3600
                   + long.Parse(dc.Groups["m"].Value, CultureInfo.InvariantCulture) * 60
                   + long.Parse(dc.Groups["s"].Value, CultureInfo.InvariantCulture);
        }

        long total = 0;
        var any = false;
        foreach (Match m in UnitParts().Matches(v))
        {
            any = true;
            var n = long.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            var u = m.Groups["u"].Value.ToLowerInvariant();
            if (u.StartsWith('d'))
            {
                total += n * 86400;
            }
            else if (u.StartsWith('h'))
            {
                total += n * 3600;
            }
            else if (u.StartsWith('m'))
            {
                total += n * 60;
            }
            else
            {
                total += n;
            }
        }

        return any ? total : null;
    }

    public static ConnectionType GuessConnection(string? objectName, IReadOnlyDictionary<string, string> instance)
    {
        var hints = new List<string>();
        if (!string.IsNullOrEmpty(objectName))
        {
            hints.Add(objectName);
        }

        foreach (var f in InterfaceFields)
        {
            var key = FindField(instance, new[] { f });
            if (key is not null && !string.IsNullOrWhiteSpace(instance[key]))
            {
                hints.Add(instance[key]);
            }
        }

        var text = string.Join(" ", hints).ToLowerInvariant();
        if (text.Contains("5g") || text.Contains("5 g") || text.Contains("wlan5") || text.Contains("ssid5") || text.Contains("5ghz"))
        {
            return ConnectionType.Wifi5;
        }

        if (text.Contains("2.4") || text.Contains("24g") || text.Contains("2g"))
        {
            return ConnectionType.Wifi24;
        }

        if (text.Contains("wlan") || text.Contains("wifi") || text.Contains("wi-fi") || text.Contains("ssid") || text.Contains("wireless"))
        {
            return ConnectionType.Wifi;
        }

        if (text.Contains("usb"))
        {
            return ConnectionType.Usb;
        }

        if (text.Contains("lan") || text.Contains("eth") || text.Contains("wired") || text.Contains("landev"))
        {
            return ConnectionType.Ethernet;
        }

        return ConnectionType.Unknown;
    }

    public static bool LooksLikeWan(string context) =>
        Regex.IsMatch(context, @"(?i)(wan|dsl|ptm|atm|internet|sfp|pon|ppp|uplink|\.WD\d|WANDevice)");

    public static bool LooksLikeWlan(string context) =>
        Regex.IsMatch(context, @"(?i)(wlan|ssid|wifi|wireless|\.WD\d?\.WLAN|AccessPoint)");

    public static bool LooksLikeLan(string context) =>
        Regex.IsMatch(context, @"(?i)(lan|eth|landev|localnet)");
}
