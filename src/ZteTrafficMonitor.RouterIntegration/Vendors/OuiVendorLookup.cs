using System.Text;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.RouterIntegration.Vendors;

/// <summary>
/// Manufacturer lookup from the official IEEE OUI registry (oui.csv). The registry is not
/// bundled; the user can download it from the app (Settings) or place it in the data folder.
/// Randomized (locally administered) MAC addresses are reported as such instead of guessing.
/// </summary>
public sealed class OuiVendorLookup
{
    public const string RegistryUrl = "https://standards-oui.ieee.org/oui/oui.csv";
    public const string PrivateAddressLabel = "Private / randomized MAC";

    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _map.Count;

    public static OuiVendorLookup LoadOrEmpty(string path)
    {
        var lookup = new OuiVendorLookup();
        try
        {
            if (File.Exists(path))
            {
                lookup.LoadCsv(File.ReadAllLines(path, Encoding.UTF8));
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return lookup;
    }

    /// <summary>Parses IEEE "Registry,Assignment,Organization Name,Organization Address" rows.</summary>
    public void LoadCsv(IEnumerable<string> lines)
    {
        foreach (var line in lines.Skip(1))
        {
            var fields = SplitCsv(line);
            if (fields.Count < 3)
            {
                continue;
            }

            var assignment = fields[1].Trim();
            if (assignment.Length == 6)
            {
                _map[assignment.ToUpperInvariant()] = fields[2].Trim();
            }
        }
    }

    public string? Lookup(string mac)
    {
        var normalized = MacAddress.Normalize(mac);
        if (normalized is null)
        {
            return null;
        }

        if (MacAddress.IsLocallyAdministered(normalized))
        {
            return PrivateAddressLabel;
        }

        var key = normalized.Replace(":", string.Empty).Substring(0, 6);
        return _map.TryGetValue(key, out var vendor) ? vendor : null;
    }

    private static List<string> SplitCsv(string line)
    {
        var result = new List<string>();
        var sb = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (quoted)
            {
                if (c == '"' && i + 1 < line.Length && line[i + 1] == '"')
                {
                    sb.Append('"');
                    i++;
                }
                else if (c == '"')
                {
                    quoted = false;
                }
                else
                {
                    sb.Append(c);
                }
            }
            else if (c == '"')
            {
                quoted = true;
            }
            else if (c == ',')
            {
                result.Add(sb.ToString());
                sb.Clear();
            }
            else
            {
                sb.Append(c);
            }
        }

        result.Add(sb.ToString());
        return result;
    }
}
