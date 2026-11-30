using System.Globalization;

namespace ZteTrafficMonitor.Core;

/// <summary>Units a user can choose for displaying consumption.</summary>
public enum DisplayUnit
{
    MB = 0,
    GB = 1,
    GiB = 2,
}

/// <summary>
/// Exact byte conversions. Decimal units follow the ISP convention used by WE Egypt
/// (1 GB = 1,000,000,000 bytes); binary units are labelled GiB (1 GiB = 1,073,741,824 bytes).
/// </summary>
public static class ByteUnits
{
    public const long BytesPerKB = 1_000L;
    public const long BytesPerMB = 1_000_000L;
    public const long BytesPerGB = 1_000_000_000L;
    public const long BytesPerTB = 1_000_000_000_000L;
    public const long BytesPerKiB = 1_024L;
    public const long BytesPerMiB = 1_048_576L;
    public const long BytesPerGiB = 1_073_741_824L;

    public static long BytesPerUnit(DisplayUnit unit) => unit switch
    {
        DisplayUnit.MB => BytesPerMB,
        DisplayUnit.GB => BytesPerGB,
        DisplayUnit.GiB => BytesPerGiB,
        _ => BytesPerGB,
    };

    public static double ToUnit(long bytes, DisplayUnit unit) => bytes / (double)BytesPerUnit(unit);

    public static long FromUnit(double value, DisplayUnit unit)
    {
        if (double.IsNaN(value) || double.IsInfinity(value) || value <= 0)
        {
            return 0;
        }

        return (long)Math.Round(value * BytesPerUnit(unit), MidpointRounding.AwayFromZero);
    }

    public static string Suffix(DisplayUnit unit) => unit switch
    {
        DisplayUnit.MB => "MB",
        DisplayUnit.GB => "GB",
        DisplayUnit.GiB => "GiB",
        _ => "GB",
    };

    public static string Format(long bytes, DisplayUnit unit, int decimals = 2)
    {
        var value = ToUnit(bytes, unit);
        return value.ToString("N" + decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
               + " " + Suffix(unit);
    }

    /// <summary>Formats with the given unit, but falls back to MB for tiny amounts so they stay readable.</summary>
    public static string FormatSmart(long bytes, DisplayUnit unit)
    {
        if (unit != DisplayUnit.MB && Math.Abs(bytes) < BytesPerUnit(unit) / 10)
        {
            return Format(bytes, DisplayUnit.MB, 1);
        }

        return Format(bytes, unit);
    }

    /// <summary>Formats a rate in bytes per second as bits per second (ISP convention).</summary>
    public static string FormatRate(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || bytesPerSecond < 0)
        {
            return "-";
        }

        var bits = bytesPerSecond * 8.0;
        if (bits >= 1_000_000_000)
        {
            return (bits / 1_000_000_000).ToString("N2", CultureInfo.InvariantCulture) + " Gbps";
        }

        if (bits >= 1_000_000)
        {
            return (bits / 1_000_000).ToString("N2", CultureInfo.InvariantCulture) + " Mbps";
        }

        return (bits / 1_000).ToString("N1", CultureInfo.InvariantCulture) + " Kbps";
    }

    /// <summary>Parses strings such as "12.5 MB", "300KB", "1.2 GiB" or a plain integer (bytes).</summary>
    public static bool TryParseHumanSize(string? text, out long bytes, out bool wasRounded)
    {
        bytes = 0;
        wasRounded = false;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var t = text.Trim();
        if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var plain))
        {
            bytes = plain;
            return plain >= 0;
        }

        var i = 0;
        while (i < t.Length && (char.IsDigit(t[i]) || t[i] == '.' || t[i] == ','))
        {
            i++;
        }

        if (i == 0)
        {
            return false;
        }

        var numberPart = t.Substring(0, i).Replace(",", string.Empty);
        var unitPart = t.Substring(i).Trim().ToUpperInvariant();
        if (!double.TryParse(numberPart, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
        {
            return false;
        }

        long factor = unitPart switch
        {
            "B" or "BYTE" or "BYTES" => 1,
            "K" or "KB" => BytesPerKB,
            "KIB" => BytesPerKiB,
            "M" or "MB" => BytesPerMB,
            "MIB" => BytesPerMiB,
            "G" or "GB" => BytesPerGB,
            "GIB" => BytesPerGiB,
            "T" or "TB" => BytesPerTB,
            _ => 0,
        };

        if (factor == 0)
        {
            return false;
        }

        bytes = (long)Math.Round(number * factor);
        wasRounded = factor > 1;
        return bytes >= 0;
    }
}
