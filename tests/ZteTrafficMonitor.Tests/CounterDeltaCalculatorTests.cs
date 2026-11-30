using ZteTrafficMonitor.Collection;
using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;

namespace ZteTrafficMonitor.Tests;

public class CounterDeltaCalculatorTests
{
    private const long T0 = 1_780_000_000_000;
    private const long Minute = 60_000;

    private static DeltaContext Ctx(int bits = 64, long? rebootMs = null, bool session = false) =>
        new(bits, 125_000_000, Minute, rebootMs, ResetsOnRouterReboot: true, SessionTimeMeansCounterStart: session);

    private static CounterState S(long ms, long? down, long? up, long? session = null, int epoch = 0) => new(ms, down, up, session, epoch);

    [Fact]
    public void FirstSampleOnlyEstablishesBaseline()
    {
        var r = CounterDeltaCalculator.Compute(null, S(T0, 5_000, 1_000), Ctx());
        Assert.Empty(r.Intervals);
        Assert.True(r.Accepted);
    }

    [Fact]
    public void NormalDeltaIsMeasured()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1_000_000, 200_000), S(T0 + Minute, 3_500_000, 260_000), Ctx());
        var i = Assert.Single(r.Intervals);
        Assert.Equal(2_500_000, i.DownloadBytes);
        Assert.Equal(60_000, i.UploadBytes);
        Assert.Equal(DataQuality.Measured, i.Quality);
        Assert.Empty(r.Gaps);
    }

    [Fact]
    public void GapIsRecoveredExactlyFromCumulativeCounter()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1_000, 1_000), S(T0 + 6 * 3_600_000, 9_001_000, 501_000), Ctx());
        var i = Assert.Single(r.Intervals);
        Assert.Equal(DataQuality.Recovered, i.Quality);
        Assert.Equal(9_000_000, i.DownloadBytes);
        var gap = Assert.Single(r.Gaps);
        Assert.True(gap.Recovered);
    }

    [Fact]
    public void RouterRebootResetsCounterAndMarksPreRebootPeriodMissing()
    {
        var reboot = T0 + 30_000;
        var r = CounterDeltaCalculator.Compute(S(T0, 50_000_000, 5_000_000), S(T0 + Minute, 700_000, 70_000), Ctx(rebootMs: reboot));
        Assert.True(r.ResetDetected);
        var interval = Assert.Single(r.Intervals);
        Assert.Equal(reboot, interval.StartMs);
        Assert.Equal(700_000, interval.DownloadBytes);
        Assert.Equal(70_000, interval.UploadBytes);
        var gap = Assert.Single(r.Gaps);
        Assert.False(gap.Recovered);
        Assert.Equal(T0, gap.StartMs);
        Assert.Equal(reboot, gap.EndMs);
        Assert.Equal(1, r.Epoch);
    }

    [Fact]
    public void ResetWithoutEvidenceCountsFromZeroAndFlagsPartialLoss()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 50_000_000, 5_000_000), S(T0 + Minute, 400_000, 1_000), Ctx());
        Assert.True(r.ResetDetected);
        var interval = Assert.Single(r.Intervals);
        Assert.Equal(400_000, interval.DownloadBytes);
        Assert.Contains(r.Gaps, g => !g.Recovered);
    }

    [Fact]
    public void ThirtyTwoBitWrapIsHandled()
    {
        var prev = CounterDeltaCalculator.Max32 - 1_000_000;
        var r = CounterDeltaCalculator.Compute(S(T0, prev, 10), S(T0 + Minute, 4_000_000, 20), Ctx(bits: 32));
        Assert.True(r.WrapDetected);
        Assert.False(r.ResetDetected);
        var i = Assert.Single(r.Intervals);
        Assert.Equal(5_000_001, i.DownloadBytes);
        Assert.Equal(10, i.UploadBytes);
    }

    [Fact]
    public void SixtyFourBitDecreaseIsAResetNotAWrap()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 4_294_000_000, 10), S(T0 + Minute, 4_000_000, 20), Ctx(bits: 64));
        Assert.True(r.ResetDetected);
        Assert.False(r.WrapDetected);
    }

    [Fact]
    public void ImplausibleJumpIsRejected()
    {
        // 100 GB in one minute is far beyond the 1 Gbps plausibility cap.
        var r = CounterDeltaCalculator.Compute(S(T0, 0, 0), S(T0 + Minute, 100_000_000_000, 0), Ctx());
        Assert.Empty(r.Intervals);
        Assert.Single(r.Gaps);
        Assert.Equal(1, r.Epoch);
    }

    [Fact]
    public void SaturatedCounterIsDetected()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, CounterDeltaCalculator.Max32, 5), S(T0 + Minute, CounterDeltaCalculator.Max32, 9), Ctx(bits: 32));
        Assert.True(r.Saturated);
        Assert.Empty(r.Intervals);
    }

    [Fact]
    public void DeviceSessionRestartUsesSessionStart()
    {
        // Device reconnected 20 s before the sample; its counter restarted from zero.
        var current = S(T0 + Minute, 300_000, 30_000, session: 20);
        var r = CounterDeltaCalculator.Compute(S(T0, 9_000_000, 900_000, session: 3_600), current, Ctx(session: true));
        Assert.True(r.ResetDetected);
        var i = Assert.Single(r.Intervals);
        Assert.Equal(T0 + Minute - 20_000, i.StartMs);
        Assert.Equal(300_000, i.DownloadBytes);
    }

    [Fact]
    public void RebootWithoutCounterDecreaseIsTreatedAsContinuous()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1_000_000, 100), S(T0 + Minute, 1_500_000, 200), Ctx(rebootMs: T0 + 10_000));
        Assert.False(r.ResetDetected);
        Assert.True(r.SurvivedRouterReboot);
        Assert.Equal(500_000, Assert.Single(r.Intervals).DownloadBytes);
    }

    [Fact]
    public void ClockGoingBackwardsDoesNotCountAnything()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1_000, 1_000), S(T0 - 5_000, 2_000, 2_000), Ctx());
        Assert.Empty(r.Intervals);
        Assert.Equal(1, r.Epoch);
    }

    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(5L, 3L)]
    [InlineData(1_000_000L, 0L)]
    public void ResultsAreNeverNegative(long down, long up)
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 10_000, 10_000), S(T0 + Minute, down, up), Ctx());
        Assert.All(r.Intervals, i =>
        {
            Assert.True(i.DownloadBytes >= 0);
            Assert.True(i.UploadBytes >= 0);
        });
    }

    [Fact]
    public void ResetOnAnIdleLineIsNotMistakenForAWrap()
    {
        // 32-bit counter at 3 GB drops to 10 MB while the line has been nearly idle: a wrap would
        // imply 1.3 GB in one minute, which this line never does, so it is treated as a reset.
        var ctx = Ctx(bits: 32) with { RecentMaxBytesPerSecond = 50_000 };
        var r = CounterDeltaCalculator.Compute(S(T0, 3_000_000_000, 10), S(T0 + Minute, 10_000_000, 20), ctx);
        Assert.False(r.WrapDetected);
        Assert.True(r.ResetDetected);
        Assert.Equal(10_000_000, Assert.Single(r.Intervals).DownloadBytes);
    }

    [Fact]
    public void WrapDuringHeavyUseIsAccepted()
    {
        var ctx = Ctx(bits: 32) with { RecentMaxBytesPerSecond = 10_000_000 };
        var r = CounterDeltaCalculator.Compute(S(T0, 4_290_000_000, 10), S(T0 + Minute, 400_000_000, 20), ctx);
        Assert.True(r.WrapDetected);
        Assert.Equal(404_967_296, Assert.Single(r.Intervals).DownloadBytes);
    }

    [Fact]
    public void LongGapOnA32BitCounterIsFlaggedAsPossiblyIncomplete()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1_000, 1_000), S(T0 + (2 * 3_600_000), 2_000_000_000, 5_000), Ctx(bits: 32));
        Assert.Equal(DataQuality.Recovered, Assert.Single(r.Intervals).Quality);
        Assert.Contains(r.Gaps, g => g.Recovered);
        Assert.Contains(r.Gaps, g => !g.Recovered && g.Reason.Contains("4 GB", StringComparison.Ordinal));
    }

    [Fact]
    public void LongGapOnA64BitCounterIsExact()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1_000, 1_000), S(T0 + (2 * 3_600_000), 2_000_000_000, 5_000), Ctx(bits: 64));
        Assert.All(r.Gaps, g => Assert.True(g.Recovered));
    }

    [Fact]
    public void EmptyReadingIsNotAccepted()
    {
        var r = CounterDeltaCalculator.Compute(S(T0, 1, 1), S(T0 + Minute, null, null), Ctx());
        Assert.False(r.Accepted);
    }
}
