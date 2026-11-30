using System.Globalization;
using System.Text;

namespace ZteTrafficMonitor.Core;

/// <summary>MAC address helpers. MAC is the primary identity of a device.</summary>
public static class MacAddress
{
    /// <summary>Returns "AA:BB:CC:DD:EE:FF" or null when the text is not a usable unicast MAC.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var hex = new StringBuilder(12);
        foreach (var ch in raw.Trim())
        {
            if (Uri.IsHexDigit(ch))
            {
                hex.Append(char.ToUpperInvariant(ch));
            }
            else if (ch is ':' or '-' or '.' or ' ')
            {
                continue;
            }
            else
            {
                return null;
            }
        }

        if (hex.Length != 12)
        {
            return null;
        }

        var s = hex.ToString();
        if (s == "000000000000" || s == "FFFFFFFFFFFF")
        {
            return null;
        }

        var parts = new string[6];
        for (var i = 0; i < 6; i++)
        {
            parts[i] = s.Substring(i * 2, 2);
        }

        return string.Join(":", parts);
    }

    private static byte FirstOctet(string normalized) =>
        byte.Parse(normalized.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);

    /// <summary>
    /// True for "locally administered" addresses. Modern phones and Windows use these as private,
    /// randomized Wi-Fi MACs, so a manufacturer cannot be identified from them.
    /// </summary>
    public static bool IsLocallyAdministered(string normalized) => (FirstOctet(normalized) & 0x02) != 0;

    public static bool IsMulticast(string normalized) => (FirstOctet(normalized) & 0x01) != 0;

    /// <summary>First three octets, e.g. "AA:BB:CC".</summary>
    public static string OuiPrefix(string normalized) => normalized.Substring(0, 8);

    /// <summary>Masks the last three octets for privacy-safe logs: "AA:BB:CC:xx:xx:xx".</summary>
    public static string Mask(string? normalized) =>
        string.IsNullOrEmpty(normalized) || normalized.Length < 8 ? "??" : normalized.Substring(0, 8) + ":xx:xx:xx";
}
