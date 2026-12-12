using System;
using System.Collections.Generic;
using System.Linq;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Which two readings measure a change over a period (the weekly report's rule, shared by the all-drives dashboard and
/// the space timeline): the reading nearest the start (the last one at or before it, else the first one in the period)
/// and the last one at or before the end. And how kept readings are thinned: every day's last reading for two weeks,
/// then one a week, for a year.
/// </summary>
public static class ReadingWindow
{
    /// <summary>Readings within this many days are all kept (one a day).</summary>
    public static readonly TimeSpan DailyFor = TimeSpan.FromDays(15);

    /// <summary>Readings older than this are dropped.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(371);

    /// <summary>The start and end readings for the period, or null when there are not two different ones in it.</summary>
    /// <param name="readings">Oldest first.</param>
    public static (T Start, T End)? Pick<T>(IReadOnlyList<T> readings, Func<T, DateTime> time, DateTime fromUtc, DateTime toUtc)
    {
        ArgumentNullException.ThrowIfNull(readings);
        ArgumentNullException.ThrowIfNull(time);
        var start = readings.FindLast(r => time(r) <= fromUtc, out var found);
        if (!found)
        {
            start = readings.FindFirst(r => time(r) >= fromUtc && time(r) <= toUtc, out found);
        }

        var end = readings.FindLast(r => time(r) <= toUtc, out var hasEnd);
        if (!found || !hasEnd || time(end) <= time(start) || time(end) < fromUtc)
        {
            return null;
        }

        return (start, end);
    }

    /// <summary>Keeps the last reading of each day for <see cref="DailyFor"/>, then the last of each week (weeks start
    /// on Monday), and nothing older than <see cref="KeepFor"/>. Returns the kept readings, oldest first.</summary>
    public static List<T> Thin<T>(IEnumerable<T> readings, Func<T, DateTime> time, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(readings);
        ArgumentNullException.ThrowIfNull(time);
        return readings
            .Where(r => nowUtc - time(r) <= KeepFor)
            .OrderBy(time)
            .GroupBy(r => nowUtc - time(r) <= DailyFor ? "d" + time(r).Date.Ticks : "w" + WeekStart(time(r)).Ticks)
            .Select(g => g.Last())
            .OrderBy(time)
            .ToList();
    }

    /// <summary>The Monday (00:00 UTC) of the week holding <paramref name="utc"/>.</summary>
    public static DateTime WeekStart(DateTime utc)
    {
        var day = utc.Date;
        var back = ((int)day.DayOfWeek + 6) % 7;
        return DateTime.SpecifyKind(day.AddDays(-back), DateTimeKind.Utc);
    }

    private static T FindLast<T>(this IReadOnlyList<T> list, Func<T, bool> match, out bool found)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            if (match(list[i]))
            {
                found = true;
                return list[i];
            }
        }

        found = false;
        return default!;
    }

    private static T FindFirst<T>(this IReadOnlyList<T> list, Func<T, bool> match, out bool found)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (match(list[i]))
            {
                found = true;
                return list[i];
            }
        }

        found = false;
        return default!;
    }
}
