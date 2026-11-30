using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Sources;
using ZteTrafficMonitor.Collection;
using ZteTrafficMonitor.Data;
using ZteTrafficMonitor.Reporting;

namespace ZteTrafficMonitor.Tests;

public class DatabaseTests
{
    [Fact]
    public void SchemaIsCreatedOnceAndInitializeIsRepeatable()
    {
        var store = TestSupport.CreateStore();
        var version = store.Database.SchemaVersion();
        Assert.True(version >= 1);
        store.Database.Initialize();
        Assert.Equal(version, store.Database.SchemaVersion());
        Assert.Equal("ok", store.Database.IntegrityCheck());
        Assert.True(store.WanTotalSourceId() > 0);
    }

    [Fact]
    public void BackupAndRestoreRoundTrip()
    {
        var store = TestSupport.CreateStore("simulation-backup.db");
        var folder = Path.Combine(Path.GetDirectoryName(store.Database.FilePath)!, "backups");
        var backups = new BackupManager(store.Database, folder);

        store.SetValue("test.value", "before");
        var file = backups.CreateBackup("test");
        Assert.Contains("SIMULATION", Path.GetFileName(file), StringComparison.Ordinal);
        Assert.Equal("ok", TrafficDatabase.IntegrityCheckFile(file));

        store.SetValue("test.value", "after");
        var safety = store.Database.RestoreFrom(file, folder);
        Assert.True(File.Exists(safety));
        Assert.Equal("before", store.GetValue("test.value"));
        Assert.Equal("ok", store.Database.IntegrityCheck());
    }

    [Fact]
    public void RotationKeepsTheNewestBackups()
    {
        var store = TestSupport.CreateStore();
        var backups = new BackupManager(store.Database, Path.Combine(Path.GetDirectoryName(store.Database.FilePath)!, "backups"));
        backups.CreateBackup("one");
        backups.CreateBackup("two");
        backups.CreateBackup("three");
        Assert.Equal(2, backups.Rotate(1));
        Assert.Single(backups.ListBackups());
    }

    [Fact]
    public void NegativeTrafficIsNeverStored()
    {
        var store = TestSupport.CreateStore();
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        var source = TrafficStore.EnsureSource(c, tx, "wan:test", CounterKind.Wan, "test", 64, null, 1);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            store.AddInterval(c, tx, source.Id, new IntervalResult(1_000, 2_000, -5, 0, DataQuality.Measured, null)));
    }

    [Fact]
    public void CounterWidthIsSticky()
    {
        var store = TestSupport.CreateStore();
        using var c = store.Open();
        using var tx = c.BeginTransaction();
        Assert.Equal(64, TrafficStore.EnsureSource(c, tx, "wan:x", CounterKind.Wan, null, 64, null, 1).CounterBits);
        Assert.Equal(64, TrafficStore.EnsureSource(c, tx, "wan:x", CounterKind.Wan, null, 32, null, 2).CounterBits);
    }

    [Fact]
    public async Task DevicesAreIdentifiedByMacNotByIp()
    {
        var store = TestSupport.CreateStore();
        var clock = new ManualClock(TestSupport.Start);
        var settings = TestSupport.Settings();
        var (router, device) = TestSupport.SingleDeviceRouter(TimeUtil.ToMs(clock.UtcNow));
        var engine = new CollectionEngine(store, new IDataSource[] { new ManualSource(router, clock) }, () => settings, clock, null, "test");

        async Task Step()
        {
            clock.Advance(TimeSpan.FromMinutes(1));
            await engine.RunCycleAsync(CancellationToken.None);
        }

        await engine.RunCycleAsync(CancellationToken.None);
        device.IPv4 = "192.168.1.77";
        await Step();
        device.Online = false;
        await Step();
        router.Reconnect(device, TimeUtil.ToMs(clock.UtcNow));
        await Step();

        var row = Assert.Single(store.GetDevices());
        Assert.Equal(device.Mac, row.Mac);
        Assert.Equal(2, store.GetIpHistory(row.Id).Count);
        var sessions = store.GetSessions(row.Id);
        Assert.Equal(2, sessions.Count);
        Assert.Single(sessions, s => s.DisconnectedMs is null);
    }
}

public class ReportingTests
{
    [Theory]
    [InlineData(0, "A")]
    [InlineData(25, "Z")]
    [InlineData(26, "AA")]
    [InlineData(701, "ZZ")]
    [InlineData(702, "AAA")]
    public void ColumnNames(int index, string expected) => Assert.Equal(expected, SimpleXlsxWriter.ColumnName(index));

    [Fact]
    public void XlsxIsAValidOpenXmlPackage()
    {
        var writer = new SimpleXlsxWriter();
        var sheet = writer.AddSheet("Summary / test", rightToLeft: true);
        sheet.AddHeader("Name", "Bytes", "GB");
        sheet.AddRow("Arabic تجربة & <xml>", 1_500_000_000L, 1.5);
        sheet.AddRow("=1+1", null, -3);
        var path = Path.Combine(Path.GetTempPath(), "ztm-tests", Guid.NewGuid().ToString("N") + ".xlsx");
        writer.Save(path);

        using var zip = ZipFile.OpenRead(path);
        foreach (var part in new[] { "[Content_Types].xml", "_rels/.rels", "xl/workbook.xml", "xl/_rels/workbook.xml.rels", "xl/styles.xml", "xl/worksheets/sheet1.xml" })
        {
            var entry = zip.GetEntry(part);
            Assert.NotNull(entry);
            using var stream = entry!.Open();
            XDocument.Load(stream); // every part must be well-formed XML
        }
    }

    [Fact]
    public void CsvReportIsLabelledAsSimulationAndKeepsExactBytes()
    {
        var report = new UsageReport
        {
            From = new DateOnly(2026, 11, 1),
            To = new DateOnly(2026, 11, 30),
            GeneratedUtc = TestSupport.Start,
            Language = "en",
            Unit = DisplayUnit.GB,
            CountUpload = true,
            IsSimulation = true,
            DownloadBytes = 123_456_789_012,
            UploadBytes = 9_876_543_210,
            AccountedBytes = 133_333_332_222,
            Daily = new List<DailyUsageRow> { new("2026-11-01", 1_000, 2_000, 3_000, 0, 0) },
        };

        var path = Path.Combine(Path.GetTempPath(), "ztm-tests", Guid.NewGuid().ToString("N") + ".csv");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CsvReportExporter.Write(report, path);

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray()); // BOM so Excel shows Arabic correctly
        var text = File.ReadAllText(path);
        Assert.Contains("SIMULATED DATA", text, StringComparison.Ordinal);
        Assert.Contains("123456789012", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ArabicReportTextExistsForEveryEnglishKey()
    {
        var en = ReportText.For("en");
        var ar = ReportText.For("ar");
        foreach (var key in new[] { "title", "download", "upload", "total", "accounted", "recovered", "missing", "simulated", "daily", "monthly", "devices", "gaps" })
        {
            Assert.NotEqual(key, en(key));
            Assert.NotEqual(en(key), ar(key));
        }
    }
}

public class PredictionEngineTests
{
    private static List<DailyUsageRow> Days(DateOnly first, params long[] totals) =>
        totals.Select((v, i) => new DailyUsageRow(TimeUtil.DayKey(first.AddDays(i)), v * 9 / 10, v / 10, v, 0, 0)).ToList();

    private static CycleUsage Usage(List<DailyUsageRow> daily, long quota, double remainingDays) => new()
    {
        Period = new BillingPeriod(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 30)),
        QuotaBytes = quota,
        CountUpload = true,
        DownloadBytes = daily.Sum(d => d.DownloadBytes),
        UploadBytes = daily.Sum(d => d.UploadBytes),
        AccountedBytes = daily.Sum(d => d.DownloadBytes + d.UploadBytes),
        ElapsedDays = 30 - remainingDays,
        RemainingDays = remainingDays,
        IsCurrent = true,
        Daily = daily,
    };

    [Fact]
    public void SteadyUsageProjectsLinearlyAndFindsTheExhaustionDay()
    {
        const long gb = 1_000_000_000;
        var daily = Days(new DateOnly(2026, 11, 1), 5 * gb, 5 * gb, 5 * gb, 5 * gb, 5 * gb, 5 * gb, 5 * gb, 5 * gb, 5 * gb, 5 * gb, 2 * gb);
        var today = new DateOnly(2026, 11, 11);
        var p = PredictionEngine.Predict(Usage(daily, 140 * gb, 19.5), daily, today, 0.5);

        Assert.Equal(52 * gb, p.UsedBytes);
        Assert.Equal(10, p.DaysWithData);
        Assert.Equal(5 * gb, p.RecentAverageDailyBytes);
        Assert.InRange(p.ExpectedCycleTotalBytes, 148_900_000_000, 149_200_000_000);
        Assert.Equal(new DateOnly(2026, 11, 29), p.ExhaustionDate);
        Assert.Equal(TrendDirection.Stable, p.Trend);
        Assert.Equal(PredictionConfidence.High, p.Confidence);
        Assert.Empty(p.UnusualDays);
    }

    [Fact]
    public void UnusualDayIsDetectedWithoutFlaggingNormalDays()
    {
        const long gb = 1_000_000_000;
        var values = Enumerable.Repeat(5 * gb, 14).ToArray();
        values[8] = 25 * gb;
        var daily = Days(new DateOnly(2026, 11, 1), values);
        var p = PredictionEngine.Predict(Usage(daily, 0, 16), daily, new DateOnly(2026, 11, 15), 0);

        var unusual = Assert.Single(p.UnusualDays);
        Assert.Equal("2026-11-09", unusual.Day);
        Assert.Null(p.ExhaustionDate); // no package size configured
    }

    [Fact]
    public void NoDataGivesLowConfidenceAndNoInventedNumbers()
    {
        var daily = Days(new DateOnly(2026, 11, 1));
        var p = PredictionEngine.Predict(Usage(daily, 140_000_000_000, 29), daily, new DateOnly(2026, 11, 2), 0.1);
        Assert.Equal(0, p.UsedBytes);
        Assert.Equal(0, p.ExpectedCycleTotalBytes);
        Assert.Null(p.ExhaustionDate);
        Assert.Equal(PredictionConfidence.Low, p.Confidence);
        Assert.Equal(TrendDirection.Unknown, p.Trend);
    }
}

/// <summary>Checks the desktop string tables without starting WPF (plain XML parsing).</summary>
public class LocalizationTests
{
    private static readonly XNamespace X = "http://schemas.microsoft.com/winfx/2006/xaml";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ZteTrafficMonitor.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new DirectoryNotFoundException("Repository root (ZteTrafficMonitor.sln) not found.");
    }

    private static Dictionary<string, string> Load(string language)
    {
        var path = Path.Combine(RepoRoot(), "src", "ZteTrafficMonitor.Desktop", "Localization", $"Strings.{language}.xaml");
        return XDocument.Load(path).Root!.Elements()
            .ToDictionary(e => (string)e.Attribute(X + "Key")!, e => e.Value, StringComparer.Ordinal);
    }

    [Fact]
    public void EnglishAndArabicHaveTheSameKeysAndPlaceholders()
    {
        var en = Load("en");
        var ar = Load("ar");
        Assert.Empty(en.Keys.Except(ar.Keys));
        Assert.Empty(ar.Keys.Except(en.Keys));
        foreach (var (key, value) in en)
        {
            var pe = Regex.Matches(value, @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(v => v);
            var pa = Regex.Matches(ar[key], @"\{\d+\}").Select(m => m.Value).Distinct().OrderBy(v => v);
            Assert.True(pe.SequenceEqual(pa), "Placeholder mismatch in " + key);
            Assert.False(string.IsNullOrWhiteSpace(ar[key]), "Empty Arabic text for " + key);
        }
    }

    [Fact]
    public void EveryKeyUsedByTheDesktopAppExists()
    {
        var en = Load("en");
        var desktop = Path.Combine(RepoRoot(), "src", "ZteTrafficMonitor.Desktop");
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(desktop, "*.xaml", SearchOption.AllDirectories).Where(f => !f.Contains("Localization", StringComparison.Ordinal)))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"\{(?:Dynamic|Static)Resource\s+([A-Za-z]+_[A-Za-z0-9_]+)\}"))
            {
                used.Add(m.Groups[1].Value);
            }
        }

        foreach (var file in Directory.EnumerateFiles(desktop, "*.cs", SearchOption.AllDirectories))
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "Loc\\.[TF]\\(\"([A-Za-z0-9_]+)\""))
            {
                if (!m.Groups[1].Value.EndsWith('_'))
                {
                    used.Add(m.Groups[1].Value);
                }
            }
        }

        // Keys built from enum names at run time.
        used.UnionWith(Enum.GetNames<ConnectionType>().Select(n => "Conn_" + n));
        used.UnionWith(Enum.GetNames<DataQuality>().Select(n => "Quality_" + n));
        used.UnionWith(Enum.GetNames<CapabilityStatus>().Select(n => "Cap_" + n));
        used.UnionWith(Enum.GetNames<AlertSeverity>().Select(n => "Sev_" + n));
        used.UnionWith(Enum.GetNames<PredictionConfidence>().Select(n => "Conf_" + n));
        used.UnionWith(new[] { CounterKind.Wan, CounterKind.LanPort, CounterKind.WlanSsid, CounterKind.LocalAdapter }.Select(k => "SourceKind_" + k));

        Assert.True(used.Count > 300, "Key scan found too few keys; the scan itself is probably broken.");
        Assert.Empty(used.Where(k => !en.ContainsKey(k)).OrderBy(k => k));
    }
}
