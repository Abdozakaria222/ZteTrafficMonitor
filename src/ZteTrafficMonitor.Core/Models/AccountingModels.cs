namespace ZteTrafficMonitor.Core.Models;

/// <summary>A persisted raw counter sample (values exactly as normalised from the router).</summary>
public sealed record CounterState(
    long TimestampMs,
    long? DownloadRaw,
    long? UploadRaw,
    long? SessionSeconds,
    int Epoch);

/// <summary>Traffic attributed to a time interval for one counter source.</summary>
public sealed record IntervalResult(
    long StartMs,
    long EndMs,
    long DownloadBytes,
    long UploadBytes,
    DataQuality Quality,
    string? Note);

/// <summary>A period that could not be measured (or was recovered from a cumulative counter).</summary>
public sealed record GapResult(
    long StartMs,
    long EndMs,
    string Reason,
    bool Recovered);

/// <summary>One slice of an interval that falls inside a single local hour.</summary>
public sealed record TimeSlice(string DayKey, string HourKey, long DownloadBytes, long UploadBytes);

public static class TimeSplitter
{
    /// <summary>
    /// Splits an interval at UTC hour boundaries and labels each piece with its local day/hour.
    /// Bytes are apportioned by duration; integer remainders go to the last slice so that the
    /// sum of the slices is exactly equal to the interval total (no bytes are created or lost).
    /// </summary>
    public static List<TimeSlice> Split(long startMs, long endMs, long down, long up, TimeZoneInfo zone)
    {
        var result = new List<TimeSlice>();
        if (endMs <= startMs)
        {
            result.Add(new TimeSlice(TimeUtil.DayKey(endMs, zone), TimeUtil.HourKey(endMs, zone), down, up));
            return result;
        }

        const long hourMs = 3_600_000L;
        var total = endMs - startMs;
        var pieces = new List<(long Start, long End)>();
        var t = startMs;
        while (t < endMs)
        {
            var nextBoundary = (t / hourMs + 1) * hourMs;
            var pieceEnd = Math.Min(endMs, nextBoundary);
            pieces.Add((t, pieceEnd));
            t = pieceEnd;
        }

        long usedDown = 0;
        long usedUp = 0;
        for (var i = 0; i < pieces.Count; i++)
        {
            var (s, e) = pieces[i];
            long d;
            long u;
            if (i == pieces.Count - 1)
            {
                d = down - usedDown;
                u = up - usedUp;
            }
            else
            {
                var fraction = (double)(e - s) / total;
                d = (long)Math.Floor(down * fraction);
                u = (long)Math.Floor(up * fraction);
            }

            usedDown += d;
            usedUp += u;
            result.Add(new TimeSlice(TimeUtil.DayKey(s, zone), TimeUtil.HourKey(s, zone), d, u));
        }

        return result;
    }
}
