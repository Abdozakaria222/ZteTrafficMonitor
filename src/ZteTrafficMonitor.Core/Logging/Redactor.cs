using System.Text.RegularExpressions;

namespace ZteTrafficMonitor.Core.Logging;

/// <summary>
/// Removes secrets and private network identifiers from text before it is logged or exported
/// in a diagnostic bundle.
/// </summary>
public static partial class Redactor
{
    [GeneratedRegex(@"(?i)(password|passwd|pwd|psk|wpakey|keypassphrase|_sessiontoken|sess_token|sessiontoken|logintoken|login_token|token|sid|cookie)(\s*[""']?\s*[:=]\s*[""']?)([^""'&\s,;<]{1,512})")]
    private static partial Regex SecretAssignment();

    [GeneratedRegex(@"(?i)<(ParaName)>(\s*)(Password|KeyPassphrase|PreSharedKey|WPAKey|WEPKey\d?|Passwd|Pwd)(\s*)</ParaName>(\s*)<ParaValue>[^<]*</ParaValue>")]
    private static partial Regex XmlSecretPair();

    [GeneratedRegex(@"\b([0-9A-Fa-f]{2}[:-]){5}[0-9A-Fa-f]{2}\b")]
    private static partial Regex MacPattern();

    [GeneratedRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|1?\d?\d)\.){3}(?:25[0-5]|2[0-4]\d|1?\d?\d)\b")]
    private static partial Regex IPv4Pattern();

    [GeneratedRegex(@"\b(?:[0-9A-Fa-f]{1,4}:){3,7}[0-9A-Fa-f]{1,4}\b|\b[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4})*::(?:[0-9A-Fa-f]{1,4}(?::[0-9A-Fa-f]{1,4})*)?")]
    private static partial Regex IPv6Pattern();

    /// <summary>Removes secrets only (keeps MAC/IP so local logs stay useful).</summary>
    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return text ?? string.Empty;
        }

        var result = XmlSecretPair().Replace(text, "<ParaName>$3</ParaName><ParaValue>***</ParaValue>");
        result = SecretAssignment().Replace(result, "$1$2***");
        return result;
    }

    /// <summary>Removes secrets and network identifiers (for files the user may share).</summary>
    public static string RedactForSharing(string? text)
    {
        var result = RedactSecrets(text);
        result = MacPattern().Replace(result, m => m.Value.Length >= 8 ? m.Value.Substring(0, 8) + ":xx:xx:xx" : "xx");
        result = IPv6Pattern().Replace(result, "<ipv6>");
        result = IPv4Pattern().Replace(result, m => KeepPrivateGatewayShape(m.Value));
        return result;
    }

    private static string KeepPrivateGatewayShape(string ip)
    {
        // Keep the router address (useful for support) but hide every other address.
        if (ip == AppInfo.DefaultRouterHost || ip == "0.0.0.0" || ip == "255.255.255.255" || ip.StartsWith("127.", StringComparison.Ordinal))
        {
            return ip;
        }

        var lastDot = ip.LastIndexOf('.');
        return lastDot > 0 ? ip.Substring(0, lastDot) + ".x" : "x.x.x.x";
    }
}
