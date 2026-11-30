using System.Globalization;
using System.Text.RegularExpressions;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.RouterIntegration.Compatibility;

/// <summary>
/// Describes how the router's own login page logs in: which endpoints its scripts reference and
/// short excerpts of the login code. This is the firmware's static code; token-like values are
/// masked. It lets support adapt the login to a firmware without access to the router.
/// Only the landing page and the static .js files it links are requested (GET, read-only).
/// </summary>
public static partial class LoginPageAnalyzer
{
    [GeneratedRegex(@"_type=([A-Za-z_]+)(?:&amp;|&)_tag=([A-Za-z0-9_.]+)")]
    private static partial Regex EndpointReference();

    [GeneratedRegex(@"(?:/[A-Za-z0-9_.-]+)+\.lua\b")]
    private static partial Regex LuaReference();

    [GeneratedRegex(@"(?i)<script[^>]+src\s*=\s*[""']([^""']+)[""']")]
    private static partial Regex ScriptSource();

    [GeneratedRegex(@"(?:\\x[0-9a-fA-F]{2}){4,}")]
    private static partial Regex HexEscapes();

    [GeneratedRegex(@"[""'][A-Za-z0-9+/=_-]{20,}[""']")]
    private static partial Regex LongLiterals();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static readonly string[] ExcerptKeys =
    {
        "login_entry", "login_token", "logintoken", "_sessionTOKEN", "sha256", "Frm_Logintoken", "UserRandomNum", "webSubmitForm",
    };

    public static async Task<List<string>> AnalyzeAsync(ZteSession session, CancellationToken ct)
    {
        var lines = new List<string>();
        var html = session.RootPageHtml ?? string.Empty;
        lines.Add("Landing page: " + html.Length.ToString(CultureInfo.InvariantCulture) + " bytes; markers: ["
                  + string.Join(",", ZteSession.PageMarkers(html)) + "]");

        var references = new SortedSet<string>(StringComparer.Ordinal);
        CollectReferences(html, references);
        var excerpts = new List<string>();
        AddExcerpts(html, "landing page", excerpts);

        var scripts = ScriptSource().Matches(html).Select(m => m.Groups[1].Value.Trim()).Distinct(StringComparer.Ordinal).Take(15).ToList();
        foreach (var src in scripts)
        {
            var path = ScriptPath(src, session.Host);
            if (path is null)
            {
                lines.Add("Script not loaded (not a static file on the router): " + Shorten(src, 80));
                continue;
            }

            try
            {
                var (status, body, _) = await session.GetAsync(path, ct).ConfigureAwait(false);
                lines.Add("Script " + Shorten(path, 80) + ": HTTP " + status.ToString(CultureInfo.InvariantCulture) + ", "
                          + body.Length.ToString(CultureInfo.InvariantCulture) + " bytes; markers: [" + string.Join(",", ZteSession.PageMarkers(body)) + "]");
                CollectReferences(body, references);
                AddExcerpts(body, Shorten(path, 60), excerpts);
            }
            catch (HttpRequestException ex)
            {
                lines.Add("Script " + Shorten(path, 80) + ": " + ex.Message);
            }
            catch (TaskCanceledException)
            {
                lines.Add("Script " + Shorten(path, 80) + ": timeout");
            }
        }

        lines.Add("Endpoint references: " + (references.Count == 0 ? "none" : string.Join(", ", references.Take(150))));
        lines.AddRange(excerpts.Take(12));
        return lines;
    }

    /// <summary>Only same-host static .js files are fetched; anything dynamic is skipped.</summary>
    private static string? ScriptPath(string src, string host)
    {
        var s = src;
        if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || !string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            s = uri.PathAndQuery;
        }
        else if (s.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        var pathOnly = s.Split('?')[0];
        if (!pathOnly.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || s.Contains("_type=", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return s.StartsWith('/') ? s : "/" + s;
    }

    private static void CollectReferences(string text, SortedSet<string> references)
    {
        foreach (Match m in EndpointReference().Matches(text))
        {
            references.Add(m.Groups[1].Value + "/" + m.Groups[2].Value);
            if (references.Count > 400)
            {
                return;
            }
        }

        // Older consoles call Lua handlers by path, e.g. /function_module/.../logintoken_lua.lua
        foreach (Match m in LuaReference().Matches(text))
        {
            references.Add("lua:" + m.Value);
            if (references.Count > 400)
            {
                return;
            }
        }
    }

    private static void AddExcerpts(string text, string source, List<string> excerpts)
    {
        foreach (var key in ExcerptKeys)
        {
            var i = text.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (i < 0 || excerpts.Count >= 16)
            {
                continue;
            }

            var start = Math.Max(0, i - 400);
            var end = Math.Min(text.Length, i + 400);
            excerpts.Add("Excerpt (" + source + ", around '" + key + "'): " + Sanitize(text[start..end]));
        }
    }

    private static string Sanitize(string code)
    {
        var masked = HexEscapes().Replace(code, "***");
        masked = LongLiterals().Replace(masked, "\"***\"");
        return Whitespace().Replace(masked, " ").Trim();
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..max] + "...";
}
