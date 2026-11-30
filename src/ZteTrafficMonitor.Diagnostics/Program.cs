using System.Globalization;
using System.Text;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Security;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.RouterIntegration.Compatibility;
using ZteTrafficMonitor.RouterIntegration.Zte;

namespace ZteTrafficMonitor.Diagnostics;

/// <summary>
/// ZteDiag - Router Compatibility Diagnostic (command line).
/// Read-only: it logs in with the router's own login, reads status pages and counters, and
/// writes a report. It never changes router settings and never stores the password unless
/// --save-credentials is given (DPAPI, current Windows user only).
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        var opts = ParseArgs(args);
        if (opts.ContainsKey("help") || opts.ContainsKey("?"))
        {
            PrintHelp();
            return 0;
        }

        var host = opts.GetValueOrDefault("router") ?? AppInfo.DefaultRouterHost;
        var user = opts.GetValueOrDefault("user") ?? "admin";
        var https = opts.ContainsKey("https");
        var samples = int.TryParse(opts.GetValueOrDefault("samples"), out var s) ? Math.Clamp(s, 2, 20) : 3;
        var interval = int.TryParse(opts.GetValueOrDefault("interval"), out var iv) ? Math.Clamp(iv, 5, 120) : 15;
        var outDir = opts.GetValueOrDefault("out") ?? AppPaths.DiagnosticsDir;

        Console.WriteLine("==============================================================");
        Console.WriteLine(" ZTE Traffic Monitor - Router Compatibility Diagnostic " + AppInfo.BuildVersion);
        Console.WriteLine(" Target: " + AppInfo.TargetRouterModel + " at " + host);
        Console.WriteLine(" Read-only test. Router settings are never changed.");
        Console.WriteLine("==============================================================");
        Console.WriteLine();

        RouterCredentials? creds = null;
        if (opts.ContainsKey("use-saved-credentials"))
        {
            creds = CredentialVault.Load(CredentialScope.CurrentUser, AppPaths.UserCredentialFile);
            if (creds is null)
            {
                Console.WriteLine("No saved credentials for this Windows user were found.");
            }
        }

        if (creds is null && !opts.ContainsKey("no-login"))
        {
            Console.Write($"Router username [{user}]: ");
            var typed = Console.ReadLine();
            if (!string.IsNullOrWhiteSpace(typed))
            {
                user = typed.Trim();
            }

            Console.Write("Router password (hidden): ");
            var password = ReadHidden();
            Console.WriteLine();
            creds = new RouterCredentials(user, password);
            if (opts.ContainsKey("save-credentials"))
            {
                CredentialVault.Save(creds, CredentialScope.CurrentUser, AppPaths.UserCredentialFile);
                Console.WriteLine("Credentials saved for this Windows user (DPAPI encrypted).");
            }
        }

        var active = opts.ContainsKey("active-test");
        if (active)
        {
            Console.WriteLine("Active test enabled: about 25 MB will be downloaded and counted against your package.");
        }

        var options = new CompatibilityOptions
        {
            Host = host,
            UseHttps = https,
            Credentials = creds,
            Samples = samples,
            SampleIntervalSeconds = interval,
            ActiveDownloadTest = active,
            ActiveDownloadUrl = opts.GetValueOrDefault("active-url") ?? new CompatibilityOptions().ActiveDownloadUrl,
            TestUpnp = !opts.ContainsKey("no-upnp"),
            TestSnmp = !opts.ContainsKey("no-snmp"),
            SnmpCommunity = opts.GetValueOrDefault("community") ?? "public",
        };

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        CompatibilityReport report;
        try
        {
            var progress = new Progress<string>(m => Console.WriteLine("  - " + m));
            report = await new CompatibilityTester().RunAsync(options, progress, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Cancelled.");
            return 2;
        }

        Console.WriteLine();
        Console.WriteLine("RESULTS");
        Console.WriteLine("-------");
        foreach (var r in report.Results)
        {
            Console.ForegroundColor = r.Status switch
            {
                CapabilityStatus.FullySupported => ConsoleColor.Green,
                CapabilityStatus.PartiallySupported => ConsoleColor.Yellow,
                CapabilityStatus.RequiresAlternativeMethod => ConsoleColor.Cyan,
                CapabilityStatus.NotSupported => ConsoleColor.Red,
                _ => ConsoleColor.Gray,
            };
            Console.Write(ReportRenderer.StatusLabel(r.Status).PadRight(30));
            Console.ResetColor();
            Console.WriteLine(r.Title);
            Console.WriteLine("    " + r.Evidence);
        }

        if (report.Recommendations.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("RECOMMENDATIONS");
            foreach (var rec in report.Recommendations)
            {
                Console.WriteLine(" * " + rec);
            }
        }

        var (md, json, structure) = ReportRenderer.WriteFiles(report, outDir);
        Console.WriteLine();
        Console.WriteLine("Report:          " + md);
        Console.WriteLine("Full JSON:       " + json);
        Console.WriteLine("Shareable dump:  " + structure + "   (no MAC/IP/passwords - safe to send for support)");

        if (opts.ContainsKey("save-profile"))
        {
            try
            {
                AppPaths.EnsureDataFolders();
                var db = new TrafficDatabase(AppPaths.DatabaseFile);
                db.Initialize();
                var store = new TrafficStore(db);
                if (report.Profile is not null && report.Profile.Endpoints.Count > 0)
                {
                    store.SetValue(ZteProfile.SettingsKey, report.Profile.ToJson());
                }

                if (report.UpnpLocation is not null)
                {
                    store.SetValue(RouterIntegration.Upnp.UpnpSource.CachedLocationKey, report.UpnpLocation);
                }

                store.SaveCapabilities(report.Results, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                store.AddEvent("diagnostic", "Compatibility diagnostic saved a collection profile (" + report.Profile?.Endpoints.Count.ToString(CultureInfo.InvariantCulture) + " endpoints).");
                Console.WriteLine("Profile and capabilities saved to " + db.FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {
                Console.WriteLine("Could not save the profile: " + ex.Message + " (run as administrator after installing, or use the desktop app).");
            }
        }

        return 0;
    }

    private static Dictionary<string, string?> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal) && !a.StartsWith('/'))
            {
                continue;
            }

            var key = a.TrimStart('-', '/');
            string? value = null;
            var eq = key.IndexOf('=');
            if (eq > 0)
            {
                value = key.Substring(eq + 1);
                key = key.Substring(0, eq);
            }
            else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                value = args[i + 1];
                i++;
            }

            map[key] = value;
        }

        return map;
    }

    private static string ReadHidden()
    {
        var sb = new StringBuilder();
        if (Console.IsInputRedirected)
        {
            return Console.ReadLine() ?? string.Empty;
        }

        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                {
                    sb.Length--;
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                sb.Append(key.KeyChar);
            }
        }

        return sb.ToString();
    }

    private static void PrintHelp()
    {
        Console.WriteLine("ZteDiag - Router Compatibility Diagnostic");
        Console.WriteLine();
        Console.WriteLine("Usage: ZteDiag [--router 192.168.1.1] [--user admin] [--https] [--samples 3] [--interval 15]");
        Console.WriteLine("               [--active-test] [--no-upnp] [--no-snmp] [--community public] [--out folder]");
        Console.WriteLine("               [--save-profile] [--save-credentials] [--use-saved-credentials] [--no-login]");
        Console.WriteLine();
        Console.WriteLine("  --active-test     download ~25 MB to validate the counters (uses package data)");
        Console.WriteLine("  --save-profile    store the verified collection profile in the application database");
    }
}
