using System.Globalization;

namespace ZteTrafficMonitor.Core;

/// <summary>
/// All timestamps are stored as UTC Unix milliseconds. Day/hour keys are computed in the
/// user's local time zone (Africa/Cairo has DST, so never assume a fixed offset).
/// </summary>
public static class TimeUtil
{
    public const string DayFormat = "yyyy-MM-dd";
    public const string HourFormat = "yyyy-MM-dd HH";

    public static long ToMs(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    public static DateTimeOffset FromMs(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);

    public static DateTime ToLocal(long ms, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime, zone);

    public static string DayKey(long ms, TimeZoneInfo zone) =>
        ToLocal(ms, zone).ToString(DayFormat, CultureInfo.InvariantCulture);

    public static string HourKey(long ms, TimeZoneInfo zone) =>
        ToLocal(ms, zone).ToString(HourFormat, CultureInfo.InvariantCulture);

    public static string DayKey(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

    public static DateOnly ParseDay(string key) =>
        DateOnly.ParseExact(key, DayFormat, CultureInfo.InvariantCulture);

    public static DateOnly LocalToday(TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, zone));

    /// <summary>UTC milliseconds of local midnight that starts the given local day.</summary>
    public static long LocalDayStartMs(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
        {
            // Midnight skipped by a DST change: use the first valid instant of the day.
            local = local.AddHours(1);
        }

        var utc = TimeZoneInfo.ConvertTimeToUtc(local, zone);
        return new DateTimeOffset(utc, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    public static string FormatDuration(long milliseconds)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        if (ts.TotalDays >= 1)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}d {1}h {2}m", (int)ts.TotalDays, ts.Hours, ts.Minutes);
        }

        if (ts.TotalHours >= 1)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0}h {1}m", (int)ts.TotalHours, ts.Minutes);
        }

        return string.Format(CultureInfo.InvariantCulture, "{0}m {1}s", ts.Minutes, ts.Seconds);
    }
}

/// <summary>Clock abstraction so the accounting logic can be tested deterministically.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public static readonly SystemClock Instance = new();

    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}

/// <summary>Clock controlled by code (tests and simulated-history generation only).</summary>
public sealed class ManualClock : IClock
{
    public ManualClock(DateTimeOffset start)
    {
        UtcNow = start;
    }

    public DateTimeOffset UtcNow { get; set; }

    public void Advance(TimeSpan by) => UtcNow = UtcNow.Add(by);
}
