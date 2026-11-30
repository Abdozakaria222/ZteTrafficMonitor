using System.Globalization;
using System.Text;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Reporting;

public static class CsvReportExporter
{
    /// <summary>One UTF-8 (with BOM, so Excel shows Arabic correctly) CSV file with clearly labelled sections.</summary>
    public static void Write(UsageReport report, string path)
    {
        var t = ReportText.For(report.Language);
        var sb = new StringBuilder();
        void Row(params object?[] cells) => sb.AppendLine(string.Join(",", cells.Select(Cell)));

        Row(t("title"));
        if (report.IsSimulation)
        {
            Row(t("simulated"));
        }

        Row(t("period"), TimeUtil.DayKey(report.From), TimeUtil.DayKey(report.To));
        Row(t("generated"), report.GeneratedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        Row(t("source"), report.AccountingSource);
        Row(t("accounting_mode"), report.CountUpload ? t("mode_both") : t("mode_down"));
        sb.AppendLine();

        Row(t("summary"), "bytes", ByteUnits.Suffix(report.Unit));
        Row(t("download"), report.DownloadBytes, Unit(report, report.DownloadBytes));
        Row(t("upload"), report.UploadBytes, Unit(report, report.UploadBytes));
        Row(t("total"), report.DownloadBytes + report.UploadBytes, Unit(report, report.DownloadBytes + report.UploadBytes));
        Row(t("accounted"), report.AccountedBytes, Unit(report, report.AccountedBytes));
        Row(t("recovered"), report.RecoveredBytes, Unit(report, report.RecoveredBytes));
        Row(t("missing"), TimeUtil.FormatDuration(report.MissingSeconds * 1000));
        sb.AppendLine();

        Row(t("daily"));
        Row(t("day"), t("download") + " (bytes)", t("upload") + " (bytes)", t("total") + " (" + ByteUnits.Suffix(report.Unit) + ")", t("recovered_flag") + " (bytes)");
        foreach (var d in report.Daily)
        {
            Row(d.Day, d.DownloadBytes, d.UploadBytes, Unit(report, d.DownloadBytes + d.UploadBytes), d.RecoveredBytes);
        }

        sb.AppendLine();
        Row(t("weekly"));
        Row(t("week"), t("download") + " (bytes)", t("upload") + " (bytes)", t("total") + " (" + ByteUnits.Suffix(report.Unit) + ")");
        foreach (var w in report.Weekly)
        {
            Row(w.WeekStart, w.DownloadBytes, w.UploadBytes, Unit(report, w.DownloadBytes + w.UploadBytes));
        }

        sb.AppendLine();
        Row(t("monthly"));
        Row(t("cycle"), t("download") + " (bytes)", t("upload") + " (bytes)", t("accounted") + " (bytes)", t("quota") + " (bytes)", t("used_pct") + " %", t("recovered_flag") + " (bytes)", t("missing"));
        foreach (var c in report.Cycles)
        {
            Row(c.Label, c.DownloadBytes, c.UploadBytes, c.AccountedBytes, c.QuotaBytes, Math.Round(c.PercentUsed, 2), c.RecoveredBytes, TimeUtil.FormatDuration(c.MissingSeconds * 1000));
        }

        sb.AppendLine();
        Row(t("devices"));
        if (!report.HasPerDeviceCounters)
        {
            Row(t("no_devices"));
        }

        Row(t("device"), t("mac"), t("kind"), t("download") + " (bytes)", t("upload") + " (bytes)", t("total") + " (" + ByteUnits.Suffix(report.Unit) + ")");
        foreach (var d in report.Devices)
        {
            Row(d.DisplayName, d.Mac, KindLabel(t, d.SourceKind), d.DownloadBytes, d.UploadBytes, Unit(report, d.TotalBytes));
        }

        sb.AppendLine();
        Row(t("gaps"));
        Row(t("from"), t("to"), t("duration"), t("recovered_flag"), t("reason"));
        foreach (var g in report.Gaps)
        {
            Row(report.FormatTime(g.StartMs), report.FormatTime(g.EndMs), TimeUtil.FormatDuration(g.DurationMs), g.Recovered ? t("yes") : t("no"), g.Reason);
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
    }

    internal static string KindLabel(Func<string, string> t, CounterKind kind) => kind switch
    {
        CounterKind.EstimatedDevice => t("estimated"),
        CounterKind.LocalAdapter => t("this_pc"),
        _ => t("measured"),
    };

    private static double Unit(UsageReport report, long bytes) =>
        Math.Round(ByteUnits.ToUnit(bytes, report.Unit), 3);

    private static string Cell(object? value)
    {
        var s = value switch
        {
            null => string.Empty,
            double d => d.ToString("0.###", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };

        // Neutralise spreadsheet formula injection (values starting with = + - @).
        if (s.Length > 0 && (s[0] == '=' || s[0] == '+' || s[0] == '@') || (s.StartsWith('-') && !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)))
        {
            s = "'" + s;
        }

        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
        {
            s = "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        return s;
    }
}

public static class XlsxReportExporter
{
    public static void Write(UsageReport report, string path)
    {
        var t = ReportText.For(report.Language);
        var rtl = report.Language == "ar";
        var unit = ByteUnits.Suffix(report.Unit);
        var x = new SimpleXlsxWriter();

        var summary = x.AddSheet(rtl ? "الملخص" : "Summary", rtl);
        summary.ColumnWidths.AddRange(new double[] { 46, 22, 18 });
        summary.AddHeader(t("title"));
        if (report.IsSimulation)
        {
            summary.AddHeader(t("simulated"));
        }

        summary.AddRow(t("period"), TimeUtil.DayKey(report.From) + " .. " + TimeUtil.DayKey(report.To));
        summary.AddRow(t("generated"), report.GeneratedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        summary.AddRow(t("source"), report.AccountingSource);
        summary.AddRow(t("accounting_mode"), report.CountUpload ? t("mode_both") : t("mode_down"));
        summary.AddBlank();
        summary.AddHeader(t("summary"), "bytes", unit);
        summary.AddRow(t("download"), report.DownloadBytes, ByteUnits.ToUnit(report.DownloadBytes, report.Unit));
        summary.AddRow(t("upload"), report.UploadBytes, ByteUnits.ToUnit(report.UploadBytes, report.Unit));
        summary.AddRow(t("total"), report.DownloadBytes + report.UploadBytes, ByteUnits.ToUnit(report.DownloadBytes + report.UploadBytes, report.Unit));
        summary.AddRow(t("accounted"), report.AccountedBytes, ByteUnits.ToUnit(report.AccountedBytes, report.Unit));
        summary.AddRow(t("recovered"), report.RecoveredBytes, ByteUnits.ToUnit(report.RecoveredBytes, report.Unit));
        summary.AddRow(t("missing"), TimeUtil.FormatDuration(report.MissingSeconds * 1000));
        if (!report.HasPerDeviceCounters)
        {
            summary.AddBlank();
            summary.AddRow(t("notes"), t("no_devices"));
        }

        var daily = x.AddSheet(rtl ? "يومي" : "Daily", rtl);
        daily.AddHeader(t("day"), t("download") + " (bytes)", t("upload") + " (bytes)", t("total") + " (" + unit + ")", t("measured") + " (bytes)", t("recovered_flag") + " (bytes)");
        foreach (var d in report.Daily)
        {
            daily.AddRow(d.Day, d.DownloadBytes, d.UploadBytes, ByteUnits.ToUnit(d.DownloadBytes + d.UploadBytes, report.Unit), d.MeasuredBytes, d.RecoveredBytes);
        }

        var weekly = x.AddSheet(rtl ? "أسبوعي" : "Weekly", rtl);
        weekly.AddHeader(t("week"), t("download") + " (bytes)", t("upload") + " (bytes)", t("total") + " (" + unit + ")");
        foreach (var w in report.Weekly)
        {
            weekly.AddRow(w.WeekStart, w.DownloadBytes, w.UploadBytes, ByteUnits.ToUnit(w.DownloadBytes + w.UploadBytes, report.Unit));
        }

        var monthly = x.AddSheet(rtl ? "الدورات" : "Cycles", rtl);
        monthly.ColumnWidths.Add(26);
        monthly.AddHeader(t("cycle"), t("download") + " (" + unit + ")", t("upload") + " (" + unit + ")", t("accounted") + " (" + unit + ")", t("quota") + " (" + unit + ")", t("used_pct") + " %", t("recovered_flag") + " (" + unit + ")", t("missing"));
        foreach (var c in report.Cycles)
        {
            monthly.AddRow(c.Label, ByteUnits.ToUnit(c.DownloadBytes, report.Unit), ByteUnits.ToUnit(c.UploadBytes, report.Unit), ByteUnits.ToUnit(c.AccountedBytes, report.Unit),
                ByteUnits.ToUnit(c.QuotaBytes, report.Unit), Math.Round(c.PercentUsed, 2), ByteUnits.ToUnit(c.RecoveredBytes, report.Unit), TimeUtil.FormatDuration(c.MissingSeconds * 1000));
        }

        var devices = x.AddSheet(rtl ? "الأجهزة" : "Devices", rtl);
        devices.ColumnWidths.AddRange(new double[] { 30, 20, 26 });
        if (!report.HasPerDeviceCounters)
        {
            devices.AddRow(t("no_devices"));
        }

        devices.AddHeader(t("device"), t("mac"), t("kind"), t("download") + " (" + unit + ")", t("upload") + " (" + unit + ")", t("total") + " (" + unit + ")");
        foreach (var d in report.Devices)
        {
            devices.AddRow(d.DisplayName, d.Mac, CsvReportExporter.KindLabel(t, d.SourceKind), ByteUnits.ToUnit(d.DownloadBytes, report.Unit), ByteUnits.ToUnit(d.UploadBytes, report.Unit), ByteUnits.ToUnit(d.TotalBytes, report.Unit));
        }

        var gaps = x.AddSheet(rtl ? "فترات مفقودة" : "Missing periods", rtl);
        gaps.ColumnWidths.AddRange(new double[] { 18, 18, 14, 12, 80 });
        gaps.AddHeader(t("from"), t("to"), t("duration"), t("recovered_flag"), t("reason"));
        foreach (var g in report.Gaps)
        {
            gaps.AddRow(report.FormatTime(g.StartMs), report.FormatTime(g.EndMs), TimeUtil.FormatDuration(g.DurationMs), g.Recovered ? t("yes") : t("no"), g.Reason);
        }

        x.Save(path);
    }
}
