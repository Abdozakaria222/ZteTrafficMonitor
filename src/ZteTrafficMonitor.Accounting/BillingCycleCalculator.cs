using ZteTrafficMonitor.Core;
using ZteTrafficMonitor.Core.Settings;

namespace ZteTrafficMonitor.Accounting;

/// <summary>An accounting period expressed in local calendar days (both ends inclusive).</summary>
public sealed record BillingPeriod(DateOnly Start, DateOnly End)
{
    public int TotalDays => End.DayNumber - Start.DayNumber + 1;

    public string StartKey => TimeUtil.DayKey(Start);

    public string EndKey => TimeUtil.DayKey(End);

    public bool Contains(DateOnly day) => day >= Start && day <= End;

    public override string ToString() => StartKey + " .. " + EndKey;
}

public static class BillingCycleCalculator
{
    /// <summary>
    /// Returns the billing period containing <paramref name="day"/>. With an automatic monthly
    /// cycle that starts on day N, the period runs from day N of one month to day N-1 of the
    /// next. Start days that do not exist in a month (29-31) are clamped to the month's last day.
    /// </summary>
    public static BillingPeriod GetPeriod(DateOnly day, BillingSettings settings)
    {
        if (!settings.AutomaticMonthlyCycle && settings.CustomStart is { } cs && settings.CustomEnd is { } ce && ce >= cs)
        {
            if (day >= cs && day <= ce)
            {
                return new BillingPeriod(cs, ce);
            }

            // Outside the custom range: repeat the custom length so history still has periods.
            var length = ce.DayNumber - cs.DayNumber + 1;
            var offset = (int)Math.Floor((day.DayNumber - cs.DayNumber) / (double)length);
            var start = DateOnly.FromDayNumber(cs.DayNumber + offset * length);
            return new BillingPeriod(start, start.AddDays(length - 1));
        }

        var startDay = Math.Clamp(settings.CycleStartDay, 1, 31);
        var thisMonthStart = StartInMonth(day.Year, day.Month, startDay);
        DateOnly periodStart;
        if (day >= thisMonthStart)
        {
            periodStart = thisMonthStart;
        }
        else
        {
            var prev = new DateOnly(day.Year, day.Month, 1).AddMonths(-1);
            periodStart = StartInMonth(prev.Year, prev.Month, startDay);
        }

        var next = new DateOnly(periodStart.Year, periodStart.Month, 1).AddMonths(1);
        var nextStart = StartInMonth(next.Year, next.Month, startDay);
        return new BillingPeriod(periodStart, nextStart.AddDays(-1));
    }

    private static DateOnly StartInMonth(int year, int month, int startDay) =>
        new(year, month, Math.Min(startDay, DateTime.DaysInMonth(year, month)));

    public static BillingPeriod Previous(BillingPeriod period, BillingSettings settings) =>
        GetPeriod(period.Start.AddDays(-1), settings);

    /// <summary>The current period and the <paramref name="count"/>-1 periods before it (newest first).</summary>
    public static List<BillingPeriod> Recent(DateOnly today, BillingSettings settings, int count)
    {
        var list = new List<BillingPeriod>();
        var p = GetPeriod(today, settings);
        for (var i = 0; i < count; i++)
        {
            list.Add(p);
            p = Previous(p, settings);
        }

        return list;
    }
}
