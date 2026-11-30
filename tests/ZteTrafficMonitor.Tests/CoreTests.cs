using ZteTrafficMonitor.Accounting;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Logging;
using ZteTrafficMonitor.Core.Models;
using ZteTrafficMonitor.Core.Settings;

namespace ZteTrafficMonitor.Tests;

public class ByteUnitsTests
{
    [Fact]
    public void DecimalAndBinaryUnitsAreExact()
    {
        Assert.Equal(1_000_000_000L, ByteUnits.FromUnit(1, DisplayUnit.GB));
        Assert.Equal(1_073_741_824L, ByteUnits.FromUnit(1, DisplayUnit.GiB));
        Assert.Equal(1_000_000L, ByteUnits.FromUnit(1, DisplayUnit.MB));
        Assert.Equal(140_000_000_000L, ByteUnits.FromUnit(140, DisplayUnit.GB));
        Assert.Equal(1.0, ByteUnits.ToUnit(1_073_741_824L, DisplayUnit.GiB));
    }

    [Fact]
    public void FormatsWithInvariantDigits()
    {
        Assert.Equal("1.50 GB", ByteUnits.Format(1_500_000_000L, DisplayUnit.GB));
        Assert.Equal("1,024.0 MB", ByteUnits.Format(1_024_000_000L, DisplayUnit.MB, 1));
        Assert.Equal("8.00 Mbps", ByteUnits.FormatRate(1_000_000));
    }

    [Theory]
    [InlineData("12345", 12345L, false)]
    [InlineData("1.5 MB", 1_500_000L, true)]
    [InlineData("2 GiB", 2_147_483_648L, true)]
    [InlineData("300KB", 300_000L, true)]
    public void ParsesHumanSizes(string text, long expected, bool rounded)
    {
        Assert.True(ByteUnits.TryParseHumanSize(text, out var bytes, out var wasRounded));
        Assert.Equal(expected, bytes);
        Assert.Equal(rounded, wasRounded);
    }
}

public class MacAddressTests
{
    [Theory]
    [InlineData("aa:bb:cc:dd:ee:ff", "AA:BB:CC:DD:EE:FF")]
    [InlineData("AA-BB-CC-DD-EE-FF", "AA:BB:CC:DD:EE:FF")]
    [InlineData("aabb.ccdd.eeff", "AA:BB:CC:DD:EE:FF")]
    [InlineData("AABBCCDDEEFF", "AA:BB:CC:DD:EE:FF")]
    public void Normalizes(string raw, string expected) => Assert.Equal(expected, MacAddress.Normalize(raw));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("00:00:00:00:00:00")]
    [InlineData("FF:FF:FF:FF:FF:FF")]
    [InlineData("zz:bb:cc:dd:ee:ff")]
    [InlineData("aa:bb:cc")]
    public void RejectsInvalid(string? raw) => Assert.Null(MacAddress.Normalize(raw));

    [Fact]
    public void DetectsRandomizedAddresses()
    {
        Assert.True(MacAddress.IsLocallyAdministered("02:11:22:33:44:55"));
        Assert.True(MacAddress.IsLocallyAdministered("DA:11:22:33:44:55"));
        Assert.False(MacAddress.IsLocallyAdministered("00:11:22:33:44:55"));
    }
}

public class TimeSplitterTests
{
    [Fact]
    public void SplitKeepsTotalsExact()
    {
        var start = new DateTimeOffset(2026, 11, 1, 21, 59, 30, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var end = start + (3 * 3_600_000) + 1234;
        var slices = TimeSplitter.Split(start, end, 1_000_000_007, 33_333_333, TestSupport.Zone);
        Assert.Equal(1_000_000_007, slices.Sum(s => s.DownloadBytes));
        Assert.Equal(33_333_333, slices.Sum(s => s.UploadBytes));
        Assert.Equal(4, slices.Count);

        // 21:59:30 UTC is 23:59:30 in UTC+2, so the interval crosses local midnight.
        Assert.Contains(slices, s => s.DayKey == "2026-11-01");
        Assert.Contains(slices, s => s.DayKey == "2026-11-02");
    }

    [Fact]
    public void ZeroLengthIntervalIsOneSlice()
    {
        var t = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var slices = TimeSplitter.Split(t, t, 5, 6, TestSupport.Zone);
        Assert.Single(slices);
        Assert.Equal(5, slices[0].DownloadBytes);
    }
}

public class BillingCycleTests
{
    private static BillingSettings Auto(int day) => new() { AutomaticMonthlyCycle = true, CycleStartDay = day };

    [Fact]
    public void FirstOfMonthCycle()
    {
        var p = BillingCycleCalculator.GetPeriod(new DateOnly(2026, 11, 30), Auto(1));
        Assert.Equal(new DateOnly(2026, 11, 1), p.Start);
        Assert.Equal(new DateOnly(2026, 11, 30), p.End);
    }

    [Fact]
    public void MidMonthCycle()
    {
        var p = BillingCycleCalculator.GetPeriod(new DateOnly(2026, 11, 10), Auto(15));
        Assert.Equal(new DateOnly(2026, 10, 15), p.Start);
        Assert.Equal(new DateOnly(2026, 11, 14), p.End);
    }

    [Fact]
    public void StartDayIsClampedInShortMonthsAndCyclesAreContiguous()
    {
        var feb = BillingCycleCalculator.GetPeriod(new DateOnly(2027, 2, 28), Auto(31));
        Assert.Equal(new DateOnly(2027, 2, 28), feb.Start);
        Assert.Equal(new DateOnly(2027, 3, 30), feb.End);
        var next = BillingCycleCalculator.GetPeriod(feb.End.AddDays(1), Auto(31));
        Assert.Equal(feb.End.AddDays(1), next.Start);
        var previous = BillingCycleCalculator.Previous(feb, Auto(31));
        Assert.Equal(feb.Start.AddDays(-1), previous.End);
    }

    [Fact]
    public void CustomRangeRepeatsOutsideItself()
    {
        var s = new BillingSettings { AutomaticMonthlyCycle = false, CustomStart = new DateOnly(2026, 11, 5), CustomEnd = new DateOnly(2026, 12, 4) };
        Assert.Equal(new DateOnly(2026, 11, 5), BillingCycleCalculator.GetPeriod(new DateOnly(2026, 11, 20), s).Start);
        var later = BillingCycleCalculator.GetPeriod(new DateOnly(2026, 12, 10), s);
        Assert.Equal(new DateOnly(2026, 12, 5), later.Start);
        Assert.Equal(30, later.TotalDays);
    }
}

public class SettingsTests
{
    [Fact]
    public void IntervalIsClampedTo10To300Seconds()
    {
        var s = new AppSettings();
        s.Collection.IntervalSeconds = 1;
        s.Normalize();
        Assert.Equal(10, s.Collection.IntervalSeconds);
        s.Collection.IntervalSeconds = 9999;
        s.Normalize();
        Assert.Equal(300, s.Collection.IntervalSeconds);
    }

    [Fact]
    public void RoundTripsThroughJson()
    {
        var s = new AppSettings();
        s.Billing.QuotaValue = 250;
        s.Billing.QuotaUnit = DisplayUnit.GiB;
        s.Ui.Language = "ar";
        var back = SettingsSerializer.Deserialize(SettingsSerializer.Serialize(s));
        Assert.Equal(250, back.Billing.QuotaValue);
        Assert.Equal(DisplayUnit.GiB, back.Billing.QuotaUnit);
        Assert.Equal("ar", back.Ui.Language);
        Assert.Equal(250L * 1_073_741_824L, back.Billing.QuotaBytes);
    }

    [Fact]
    public void SettingsJsonNeverContainsThePassword()
    {
        var json = SettingsSerializer.Serialize(new AppSettings());
        Assert.DoesNotContain("Password", json, StringComparison.OrdinalIgnoreCase);
    }
}

public class RedactorTests
{
    [Fact]
    public void RemovesSecrets()
    {
        var text = "POST Password=abc123def&Username=admin&_sessionTOKEN=99887766 <ParaName>KeyPassphrase</ParaName><ParaValue>wifi-secret</ParaValue>";
        var redacted = Redactor.RedactSecrets(text);
        Assert.DoesNotContain("abc123def", redacted);
        Assert.DoesNotContain("99887766", redacted);
        Assert.DoesNotContain("wifi-secret", redacted);
    }

    [Fact]
    public void ShareableTextHidesMacAndIp()
    {
        var redacted = Redactor.RedactForSharing("dev 12:34:56:78:9A:BC at 192.168.1.37 via 192.168.1.1");
        Assert.DoesNotContain("78:9A:BC", redacted);
        Assert.DoesNotContain("192.168.1.37", redacted);
        Assert.Contains("192.168.1.1", redacted);
    }
}
