using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Models;

namespace ZteTrafficMonitor.Collection;

/// <summary>Information needed to interpret the change between two samples of one counter.</summary>
/// <param name="CounterBits">32 or 64. 32-bit counters may wrap at 2^32.</param>
/// <param name="MaxBytesPerSecond">Physical upper bound; larger jumps are rejected as glitches.</param>
/// <param name="NominalIntervalMs">Configured polling interval.</param>
/// <param name="RouterRebootMs">Time of a router reboot detected between the two samples (from router uptime), if any.</param>
/// <param name="ResetsOnRouterReboot">Whether a router reboot can reset this counter (false for this PC's own adapter).</param>
/// <param name="SessionTimeMeansCounterStart">True when SessionSeconds is the age of the counter (device online time, PC uptime, WAN connection time).</param>
/// <param name="RecentMaxBytesPerSecond">
/// Highest rate measured for this counter recently (null when unknown). Used only for 32-bit
/// counters to tell a wrap-around from a reset: a wrap is accepted only if the traffic it
/// implies is consistent with how fast this line has actually been running.
/// </param>
public sealed record DeltaContext(
    int CounterBits,
    double MaxBytesPerSecond,
    long NominalIntervalMs,
    long? RouterRebootMs,
    bool ResetsOnRouterReboot,
    bool SessionTimeMeansCounterStart,
    double? RecentMaxBytesPerSecond = null);

public sealed class DeltaResult
{
    public List<IntervalResult> Intervals { get; } = new();

    public List<GapResult> Gaps { get; } = new();

    public List<string> Events { get; } = new();

    public int Epoch { get; set; }

    /// <summary>False when the reading is unusable and must not become the next baseline.</summary>
    public bool Accepted { get; set; } = true;

    public bool ResetDetected { get; set; }

    public bool WrapDetected { get; set; }

    public bool Saturated { get; set; }

    public bool SurvivedRouterReboot { get; set; }
}

/// <summary>
/// The accounting core: turns two raw cumulative counter samples into traffic for the elapsed
/// interval. Principles:
/// <list type="bullet">
/// <item>Traffic is only ever derived from counter differences - never estimated.</item>
/// <item>A counter is considered reset only when it actually decreased (and was not a 32-bit wrap).</item>
/// <item>After a reset the new value is traffic since the reset; the period between the last
/// sample and the reset is recorded as Missing (nothing is invented for it).</item>
/// <item>Deltas spanning a monitoring gap are exact in total and labelled Recovered.</item>
/// <item>Impossible jumps (faster than the link) are rejected, never stored.</item>
/// <item>Results are never negative.</item>
/// </list>
/// </summary>
public static class CounterDeltaCalculator
{
    public const long Wrap32 = 4_294_967_296L;
    public const long Max32 = 4_294_967_295L;

    /// <summary>Lowest rate (20 Mbps) assumed when judging whether a 32-bit wrap-around is plausible.</summary>
    public const double MinimumWrapRateBytesPerSecond = 2_500_000;

    /// <summary>Samples further apart than this are treated as a monitoring gap.</summary>
    public static long GapThresholdMs(long nominalIntervalMs) =>
        Math.Max(nominalIntervalMs * 5 / 2, nominalIntervalMs + 30_000);

    public static DeltaResult Compute(CounterState? previous, CounterState current, DeltaContext ctx)
    {
        var r = new DeltaResult { Epoch = previous?.Epoch ?? 0 };
        if (current.DownloadRaw is null && current.UploadRaw is null)
        {
            r.Accepted = false;
            r.Events.Add("Empty counter reading ignored.");
            return r;
        }

        if (current.DownloadRaw < 0 || current.UploadRaw < 0)
        {
            r.Accepted = false;
            r.Events.Add("Negative counter value rejected.");
            return r;
        }

        if (previous is null || (previous.DownloadRaw is null && previous.UploadRaw is null))
        {
            r.Events.Add("Baseline established (first sample; no traffic counted yet).");
            return r;
        }

        var elapsed = current.TimestampMs - previous.TimestampMs;
        if (elapsed <= 0)
        {
            r.Epoch++;
            r.Events.Add("Timestamp did not advance (system clock changed?); new baseline, nothing counted.");
            return r;
        }

        var gapThreshold = GapThresholdMs(ctx.NominalIntervalMs);
        long Allowed(long ms) => (long)(ctx.MaxBytesPerSecond / 1000.0 * Math.Max(ms, 0) * 1.10) + 2_000_000;

        // Realistic upper bound for 32-bit counters: the configured link maximum, tightened to
        // 3x the recently measured rate (at least 20 Mbps). Misreading a reset as a wrap would
        // invent up to 4 GB, so a wrap must be consistent with how the line actually runs.
        long AllowedWrap(long ms)
        {
            var allowed = Allowed(ms);
            if (ctx.RecentMaxBytesPerSecond is { } recent && recent >= 0)
            {
                var rate = Math.Max(recent * 3.0, MinimumWrapRateBytesPerSecond);
                allowed = Math.Min(allowed, (long)(rate / 1000.0 * Math.Max(ms, 0) * 1.10) + 2_000_000);
            }

            return allowed;
        }

        // A 32-bit counter can wrap more than once during a long gap; the recovered value is then too low.
        void FlagPossibleMultipleWraps(long fromMs, long toMs)
        {
            if (ctx.CounterBits <= 32 && AllowedWrap(toMs - fromMs) >= Wrap32)
            {
                r.Gaps.Add(new GapResult(fromMs, toMs,
                    "32-bit counter: more than 4 GB could have passed during this gap, so the recovered total may be incomplete", false));
            }
        }

        // A 32-bit counter stuck at its maximum is unusable (some firmwares saturate instead of wrapping).
        if (ctx.CounterBits <= 32 && (Stuck(previous.DownloadRaw, current.DownloadRaw) || Stuck(previous.UploadRaw, current.UploadRaw)))
        {
            r.Saturated = true;
            r.Epoch++;
            r.Gaps.Add(new GapResult(previous.TimestampMs, current.TimestampMs, "Counter saturated at 4294967295 - not usable for accounting", false));
            r.Events.Add("Counter saturated at 4294967295.");
            return r;
        }

        // Evidence about WHEN a reset could have happened.
        long? evidenceMs = null;
        var evidenceReason = string.Empty;
        if (ctx.RouterRebootMs is { } reboot && ctx.ResetsOnRouterReboot && reboot > previous.TimestampMs - 1000 && reboot <= current.TimestampMs)
        {
            evidenceMs = Math.Max(reboot, previous.TimestampMs);
            evidenceReason = "router reboot";
        }

        if (ctx.SessionTimeMeansCounterStart && current.SessionSeconds is { } sessionSeconds && sessionSeconds >= 0)
        {
            var start = current.TimestampMs - (sessionSeconds * 1000);
            if (start > previous.TimestampMs + 2000 && start <= current.TimestampMs && (evidenceMs is null || start > evidenceMs))
            {
                evidenceMs = start;
                evidenceReason = "counter restart";
            }
        }

        var downDec = Decreased(previous.DownloadRaw, current.DownloadRaw);
        var upDec = Decreased(previous.UploadRaw, current.UploadRaw);
        var wrapDown = false;
        var wrapUp = false;
        if ((downDec || upDec) && evidenceMs is null && ctx.CounterBits <= 32)
        {
            wrapDown = downDec && WrapPlausible(previous.DownloadRaw!.Value, current.DownloadRaw!.Value, AllowedWrap(elapsed));
            wrapUp = upDec && WrapPlausible(previous.UploadRaw!.Value, current.UploadRaw!.Value, AllowedWrap(elapsed));
        }

        var reset = (downDec && !wrapDown) || (upDec && !wrapUp);

        if (!reset)
        {
            var dDown = Delta(previous.DownloadRaw, current.DownloadRaw, wrapDown);
            var dUp = Delta(previous.UploadRaw, current.UploadRaw, wrapUp);
            if (dDown > Allowed(elapsed) || dUp > Allowed(elapsed))
            {
                r.Epoch++;
                r.Gaps.Add(new GapResult(previous.TimestampMs, current.TimestampMs, "Implausible counter jump rejected (faster than the link allows)", false));
                r.Events.Add($"Implausible jump rejected: +{dDown} / +{dUp} bytes in {elapsed} ms.");
                return r;
            }

            if (wrapDown || wrapUp)
            {
                r.WrapDetected = true;
                r.Events.Add("32-bit counter wrap-around handled.");
            }

            var quality = elapsed <= gapThreshold ? DataQuality.Measured : DataQuality.Recovered;
            string? note = null;
            if (evidenceMs is not null)
            {
                r.SurvivedRouterReboot = evidenceReason == "router reboot";
                note = "A " + evidenceReason + " happened in this interval but the counter did not decrease; counted as continuous.";
                r.Events.Add(note);
            }

            r.Intervals.Add(new IntervalResult(previous.TimestampMs, current.TimestampMs, dDown, dUp, quality, note));
            if (quality == DataQuality.Recovered)
            {
                r.Gaps.Add(new GapResult(previous.TimestampMs, current.TimestampMs, "Monitoring gap - total recovered exactly from the cumulative router counter", true));
                FlagPossibleMultipleWraps(previous.TimestampMs, current.TimestampMs);
            }

            return r;
        }

        // ---------------------------------------------------------------- counter reset
        r.Epoch++;
        r.ResetDetected = true;
        var newDown = current.DownloadRaw ?? 0;
        var newUp = current.UploadRaw ?? 0;
        if (evidenceMs is { } resetAt)
        {
            if (resetAt > previous.TimestampMs)
            {
                r.Gaps.Add(new GapResult(previous.TimestampMs, resetAt,
                    "Counter reset (" + evidenceReason + "): traffic between the last sample and the reset could not be measured", false));
            }

            var since = current.TimestampMs - resetAt;
            if (newDown > Allowed(since) || newUp > Allowed(since))
            {
                r.Gaps.Add(new GapResult(resetAt, current.TimestampMs, "Implausible value after reset rejected", false));
                r.Events.Add("Implausible counter value after reset rejected.");
                return r;
            }

            var q = since <= gapThreshold ? DataQuality.Measured : DataQuality.Recovered;
            r.Intervals.Add(new IntervalResult(resetAt, current.TimestampMs, newDown, newUp, q, "Counted from zero after " + evidenceReason + "."));
            if (q == DataQuality.Recovered)
            {
                r.Gaps.Add(new GapResult(resetAt, current.TimestampMs, "Monitoring gap after reset - total recovered from the counter", true));
                FlagPossibleMultipleWraps(resetAt, current.TimestampMs);
            }

            r.Events.Add("Counter reset detected (" + evidenceReason + ").");
            return r;
        }

        if (newDown > Allowed(elapsed) || newUp > Allowed(elapsed))
        {
            r.Gaps.Add(new GapResult(previous.TimestampMs, current.TimestampMs, "Counter reset with implausible new value - interval rejected", false));
            r.Events.Add("Counter reset with implausible value; nothing counted.");
            return r;
        }

        var quality2 = elapsed <= gapThreshold ? DataQuality.Measured : DataQuality.Recovered;
        r.Intervals.Add(new IntervalResult(previous.TimestampMs, current.TimestampMs, newDown, newUp, quality2,
            "Counter reset at an unknown moment; counted from zero (traffic just before the reset is missing)."));
        r.Gaps.Add(new GapResult(previous.TimestampMs, current.TimestampMs, "Counter reset at an unknown moment - part of this period may be unmeasured", false));
        r.Events.Add("Counter reset detected (no uptime evidence).");
        return r;
    }

    private static bool Stuck(long? a, long? b) => a == Max32 && b == Max32;

    private static bool Decreased(long? previous, long? current) =>
        previous is not null && current is not null && current < previous;

    private static bool WrapPlausible(long previous, long current, long allowed) =>
        previous <= Max32 && current <= Max32 && previous >= Wrap32 / 2 && (current + Wrap32 - previous) <= allowed;

    private static long Delta(long? previous, long? current, bool wrapped)
    {
        if (previous is null || current is null)
        {
            return 0;
        }

        var d = wrapped ? current.Value + Wrap32 - previous.Value : current.Value - previous.Value;
        return Math.Max(0, d);
    }
}
