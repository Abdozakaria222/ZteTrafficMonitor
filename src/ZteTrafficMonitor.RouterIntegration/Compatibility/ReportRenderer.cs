using System.Globalization;
using System.Text;
using System.Text.Json;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Logging;

namespace ZteTrafficMonitor.RouterIntegration.Compatibility;

/// <summary>Writes the compatibility report as Markdown, JSON and a privacy-safe structure dump.</summary>
public static class ReportRenderer
{
    public static string StatusLabel(CapabilityStatus status) => status switch
    {
        CapabilityStatus.FullySupported => "Fully Supported",
        CapabilityStatus.PartiallySupported => "Partially Supported",
        CapabilityStatus.NotSupported => "Not Supported",
        CapabilityStatus.RequiresAlternativeMethod => "Requires Alternative Method",
        _ => "Not Tested Yet",
    };

    public static string ToMarkdown(CompatibilityReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Router Compatibility & Accuracy Report");
        sb.AppendLine();
        sb.AppendLine($"- Tool version: {report.ToolVersion}");
        sb.AppendLine($"- Router address: {report.Host}");
        sb.AppendLine($"- Started: {report.StartedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"- Duration: {TimeUtil.FormatDuration((long)(report.FinishedUtc - report.StartedUtc).TotalMilliseconds)}");
        sb.AppendLine($"- Web console: {report.UiFamily}");
        if (report.Identity is not null)
        {
            sb.AppendLine($"- Model: {report.Identity.Model} | Hardware: {report.Identity.HardwareVersion} | Software: {report.Identity.SoftwareVersion} | Boot: {report.Identity.BootVersion}");
        }

        sb.AppendLine();
        sb.AppendLine("Every status below was produced by a live test against the router. Nothing is marked supported without being observed.");
        sb.AppendLine();
        sb.AppendLine("| Feature | Status | Method | Evidence |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var r in report.Results)
        {
            sb.AppendLine($"| {Cell(r.Title)} | **{StatusLabel(r.Status)}** | {Cell(r.Method)} | {Cell(r.Evidence)} |");
        }

        sb.AppendLine();
        if (report.Recommendations.Count > 0)
        {
            sb.AppendLine("## Recommendations");
            sb.AppendLine();
            foreach (var rec in report.Recommendations)
            {
                sb.AppendLine("- " + rec);
            }

            sb.AppendLine();
        }

        if (report.Profile is not null && report.Profile.Endpoints.Count > 0)
        {
            sb.AppendLine("## Collection profile (endpoints the collector will read)");
            sb.AppendLine();
            sb.AppendLine("| Purpose | Type | View | Tag | Object | Rx field | Tx field | Side | Direction |");
            sb.AppendLine("|---|---|---|---|---|---|---|---|---|");
            foreach (var e in report.Profile.Endpoints)
            {
                sb.AppendLine($"| {e.Purpose} | {e.Type} | {Cell(e.View)} | {Cell(e.Tag)} | {Cell(e.ObjectName)} | {Cell(e.RxField)} | {Cell(e.TxField)} | {(e.UserPerspective ? "user" : e.LanSide ? "LAN" : "WAN")} | {(e.DirectionVerified ? (e.InvertDirection ? "verified (inverted)" : "verified") : "assumed")} |");
            }

            sb.AppendLine();
        }

        sb.AppendLine("## Endpoint inventory (structure only, no values)");
        sb.AppendLine();
        sb.AppendLine("| Type | Tag | View | HTTP | Format | Records | Objects and fields | Used for |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var i in report.Inventory)
        {
            var objects = string.Join("; ", i.ObjectFields.Select(kv => kv.Key + ": " + string.Join(", ", kv.Value.Take(25)) + (kv.Value.Count > 25 ? ", ..." : string.Empty)));
            sb.AppendLine($"| {i.Type} | {Cell(i.Tag)} | {Cell(i.View)} | {i.HttpStatus} | {i.Format}{(i.RouterError is null ? string.Empty : " (" + Cell(i.RouterError) + ")")} | {i.Instances} | {Cell(objects)} | {Cell(string.Join(", ", i.Purposes))} |");
        }

        if (report.SkippedForSafety.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Skipped for safety (never requested): " + string.Join(", ", report.SkippedForSafety.Take(80)));
        }

        if (report.LoginTrace.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Login trace (no passwords, tokens or cookie values)");
            sb.AppendLine();
            sb.AppendLine("```");
            foreach (var line in report.LoginTrace)
            {
                sb.AppendLine(Redactor.RedactSecrets(line));
            }

            sb.AppendLine("```");
        }

        if (report.LoginPageAnalysis.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Login page analysis (router firmware code, token values masked)");
            sb.AppendLine();
            sb.AppendLine("```");
            foreach (var line in report.LoginPageAnalysis)
            {
                sb.AppendLine(Redactor.RedactSecrets(line));
            }

            sb.AppendLine("```");
        }

        if (report.MonitoringState.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Monitoring state on this PC (accounting source and recent internet-counter events)");
            sb.AppendLine();
            sb.AppendLine("```");
            foreach (var line in report.MonitoringState)
            {
                sb.AppendLine(Redactor.RedactSecrets(line));
            }

            sb.AppendLine("```");
        }

        sb.AppendLine();
        sb.AppendLine("## Log");
        sb.AppendLine();
        sb.AppendLine("```");
        foreach (var line in report.Log)
        {
            sb.AppendLine(Redactor.RedactSecrets(line));
        }

        sb.AppendLine("```");
        return sb.ToString();
    }

    private static string Cell(string? text) =>
        string.IsNullOrEmpty(text) ? "-" : text.Replace("|", "\\|").Replace("\r", " ").Replace("\n", " ");

    /// <summary>
    /// A file that is safe to share for support: endpoint names, field names, record counts and
    /// statuses only. MAC/IP addresses, host names and secrets are removed.
    /// </summary>
    public static string ToShareableStructureJson(CompatibilityReport report)
    {
        var shareable = new
        {
            about = "Structure of the router's management responses (no values, no MAC/IP addresses, no host names, no passwords).",
            tool = report.ToolVersion,
            generated = report.FinishedUtc,
            console = report.UiFamily,
            model = report.Identity?.Model,
            hardware = report.Identity?.HardwareVersion,
            software = report.Identity?.SoftwareVersion,
            results = report.Results.Select(r => new { r.Feature, status = StatusLabel(r.Status), r.Method }),
            endpoints = report.Inventory.Select(i => new { i.Type, i.Tag, i.View, i.HttpStatus, i.Format, i.Instances, objects = i.ObjectFields, i.Purposes }),
            skipped = report.SkippedForSafety,
            loginTrace = report.LoginTrace,
            loginPage = report.LoginPageAnalysis,
            monitoringState = report.MonitoringState,
        };
        var json = JsonSerializer.Serialize(shareable, new JsonSerializerOptions { WriteIndented = true });
        return Redactor.RedactForSharing(json);
    }

    /// <summary>Writes report files and returns their paths.</summary>
    public static (string Markdown, string Json, string Structure) WriteFiles(CompatibilityReport report, string folder)
    {
        Directory.CreateDirectory(folder);
        var stamp = report.StartedUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var md = Path.Combine(folder, $"compatibility-report-{stamp}.md");
        var json = Path.Combine(folder, $"compatibility-report-{stamp}.json");
        var structure = Path.Combine(folder, $"structure-dump-{stamp}.json");
        File.WriteAllText(md, ToMarkdown(report), new UTF8Encoding(true));
        File.WriteAllText(json, Redactor.RedactSecrets(report.ToJson()), new UTF8Encoding(false));
        File.WriteAllText(structure, ToShareableStructureJson(report), new UTF8Encoding(false));
        return (md, json, structure);
    }
}
