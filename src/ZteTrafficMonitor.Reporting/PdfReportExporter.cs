using System.Globalization;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using ZteTrafficMonitor.Core;

namespace ZteTrafficMonitor.Reporting;

/// <summary>PDF report (A4) rendered with QuestPDF. Arabic reports are laid out right-to-left.</summary>
public static class PdfReportExporter
{
    public static void Write(UsageReport report, string path)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var t = ReportText.For(report.Language);
        var rtl = report.Language == "ar";
        var unit = ByteUnits.Suffix(report.Unit);

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(28);
                page.DefaultTextStyle(x => x.FontSize(9).FontFamily("Arial"));
                if (rtl)
                {
                    page.ContentFromRightToLeft();
                }

                page.Header().Column(col =>
                {
                    col.Item().Text(t("title")).FontSize(16).Bold();
                    col.Item().Text(t("period") + ": " + TimeUtil.DayKey(report.From) + " .. " + TimeUtil.DayKey(report.To));
                    col.Item().Text(t("generated") + ": " + report.GeneratedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                    if (report.IsSimulation)
                    {
                        col.Item().Text(t("simulated")).Bold().FontColor(Colors.Red.Medium);
                    }
                });

                page.Content().PaddingVertical(10).Column(col =>
                {
                    col.Spacing(12);

                    col.Item().Text(t("summary")).FontSize(12).Bold();
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            c.RelativeColumn(3);
                            c.RelativeColumn(2);
                        });
                        void Pair(string label, string value)
                        {
                            table.Cell().Element(Body).Text(label);
                            table.Cell().Element(Body).Text(value);
                        }

                        Pair(t("source"), report.AccountingSource);
                        Pair(t("accounting_mode"), report.CountUpload ? t("mode_both") : t("mode_down"));
                        Pair(t("download"), report.Fmt(report.DownloadBytes));
                        Pair(t("upload"), report.Fmt(report.UploadBytes));
                        Pair(t("total"), report.Fmt(report.DownloadBytes + report.UploadBytes));
                        Pair(t("accounted"), report.Fmt(report.AccountedBytes));
                        Pair(t("recovered"), report.Fmt(report.RecoveredBytes));
                        Pair(t("missing"), TimeUtil.FormatDuration(report.MissingSeconds * 1000));
                    });

                    col.Item().Text(t("daily")).FontSize(12).Bold();
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            c.RelativeColumn(2);
                            c.RelativeColumn(2);
                            c.RelativeColumn(2);
                            c.RelativeColumn(2);
                        });
                        table.Header(h =>
                        {
                            h.Cell().Element(Head).Text(t("day"));
                            h.Cell().Element(Head).Text(t("download") + " (" + unit + ")");
                            h.Cell().Element(Head).Text(t("upload") + " (" + unit + ")");
                            h.Cell().Element(Head).Text(t("total") + " (" + unit + ")");
                        });
                        foreach (var d in report.Daily)
                        {
                            table.Cell().Element(Body).Text(d.Day + (d.RecoveredBytes > 0 ? " *" : string.Empty));
                            table.Cell().Element(Body).Text(report.Fmt(d.DownloadBytes));
                            table.Cell().Element(Body).Text(report.Fmt(d.UploadBytes));
                            table.Cell().Element(Body).Text(report.Fmt(d.DownloadBytes + d.UploadBytes));
                        }
                    });
                    col.Item().Text("* " + t("recovered")).FontSize(8).Italic();

                    if (report.Cycles.Count > 0)
                    {
                        col.Item().Text(t("monthly")).FontSize(12).Bold();
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(c =>
                            {
                                c.RelativeColumn(3);
                                c.RelativeColumn(2);
                                c.RelativeColumn(2);
                                c.RelativeColumn(1);
                            });
                            table.Header(h =>
                            {
                                h.Cell().Element(Head).Text(t("cycle"));
                                h.Cell().Element(Head).Text(t("accounted"));
                                h.Cell().Element(Head).Text(t("quota"));
                                h.Cell().Element(Head).Text(t("used_pct"));
                            });
                            foreach (var c in report.Cycles)
                            {
                                table.Cell().Element(Body).Text(c.Label);
                                table.Cell().Element(Body).Text(report.Fmt(c.AccountedBytes));
                                table.Cell().Element(Body).Text(report.Fmt(c.QuotaBytes));
                                table.Cell().Element(Body).Text(c.PercentUsed.ToString("N1", CultureInfo.InvariantCulture) + "%");
                            }
                        });
                    }

                    col.Item().Text(t("devices")).FontSize(12).Bold();
                    if (!report.HasPerDeviceCounters)
                    {
                        col.Item().Text(t("no_devices")).Italic();
                    }

                    if (report.Devices.Count > 0)
                    {
                        col.Item().Table(table =>
                        {
                            table.ColumnsDefinition(c =>
                            {
                                c.RelativeColumn(3);
                                c.RelativeColumn(2);
                                c.RelativeColumn(2);
                                c.RelativeColumn(2);
                            });
                            table.Header(h =>
                            {
                                h.Cell().Element(Head).Text(t("device"));
                                h.Cell().Element(Head).Text(t("kind"));
                                h.Cell().Element(Head).Text(t("download"));
                                h.Cell().Element(Head).Text(t("upload"));
                            });
                            foreach (var d in report.Devices.Take(40))
                            {
                                table.Cell().Element(Body).Text(d.DisplayName);
                                table.Cell().Element(Body).Text(CsvReportExporter.KindLabel(t, d.SourceKind));
                                table.Cell().Element(Body).Text(report.Fmt(d.DownloadBytes));
                                table.Cell().Element(Body).Text(report.Fmt(d.UploadBytes));
                            }
                        });
                    }

                    col.Item().Text(t("gaps")).FontSize(12).Bold();
                    col.Item().Table(table =>
                    {
                        table.ColumnsDefinition(c =>
                        {
                            c.RelativeColumn(2);
                            c.RelativeColumn(2);
                            c.RelativeColumn(1);
                            c.RelativeColumn(4);
                        });
                        table.Header(h =>
                        {
                            h.Cell().Element(Head).Text(t("from"));
                            h.Cell().Element(Head).Text(t("to"));
                            h.Cell().Element(Head).Text(t("duration"));
                            h.Cell().Element(Head).Text(t("reason"));
                        });
                        foreach (var g in report.Gaps.Take(60))
                        {
                            table.Cell().Element(Body).Text(report.FormatTime(g.StartMs));
                            table.Cell().Element(Body).Text(report.FormatTime(g.EndMs));
                            table.Cell().Element(Body).Text(TimeUtil.FormatDuration(g.DurationMs));
                            table.Cell().Element(Body).Text((g.Recovered ? "[" + t("recovered_flag") + "] " : "[" + t("unmeasured_flag") + "] ") + g.Reason);
                        }
                    });
                });

                page.Footer().AlignCenter().Text(x =>
                {
                    x.Span(AppInfo.ProductName + "  ·  ");
                    x.CurrentPageNumber();
                    x.Span(" / ");
                    x.TotalPages();
                });
            });
        }).GeneratePdf(path);
    }

    private static IContainer Head(IContainer container) =>
        container.Background(Colors.Grey.Lighten3).Padding(4);

    private static IContainer Body(IContainer container) =>
        container.BorderBottom(0.5f).BorderColor(Colors.Grey.Lighten2).Padding(3);
}
