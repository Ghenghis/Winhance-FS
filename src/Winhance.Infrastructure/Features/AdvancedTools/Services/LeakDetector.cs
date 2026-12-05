using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Leak detection by measurement (plan G4). No database of leaking programs exists, so growth is measured: a leak is
/// growth that goes on steadily (it follows a straight line, with almost no drops) for long enough and fast enough. A
/// program in normal use (a browser opening and closing tabs) rises and falls, so it does not qualify.
/// </summary>
public static class LeakDetector
{
    private const double MB = 1024 * 1024;

    public sealed record Rules
    {
        /// <summary>Growth must have lasted at least this long (a leak of 1 MB a minute is flagged within 30 minutes).</summary>
        public TimeSpan MinDuration { get; init; } = TimeSpan.FromMinutes(25);

        /// <summary>Only the most recent part of the history is judged: an old leak that stopped is not one now.</summary>
        public TimeSpan Window { get; init; } = TimeSpan.FromHours(6);

        public int MinPoints { get; init; } = 6;

        /// <summary>
        /// A gap longer than this between samples means nothing was recorded (the app was closed): growth is only judged
        /// on the latest continuous recording, never across a gap, where a few samples at different levels would look
        /// like a straight line.
        /// </summary>
        public TimeSpan MaxGap { get; init; } = TimeSpan.FromMinutes(5);

        public double MinMemoryPerHour { get; init; } = 30 * MB;

        public double MinMemoryGrowth { get; init; } = 20 * MB;

        public double MinHandlesPerHour { get; init; } = 500;

        public double MinHandleGrowth { get; init; } = 1000;

        public double MinKernelPoolPerHour { get; init; } = 50 * MB;

        public TimeSpan MinKernelPoolDuration { get; init; } = TimeSpan.FromHours(1);

        /// <summary>Straight-line fit (R²) the growth must reach.</summary>
        public double MinFit { get; init; } = 0.85;

        /// <summary>Share of steps that must not drop by more than the noise allowance.</summary>
        public double MinRisingShare { get; init; } = 0.85;

        /// <summary>A drop smaller than this share of the value (or than <see cref="NoiseFloor"/>) counts as noise.</summary>
        public double NoiseShare { get; init; } = 0.01;

        public double NoiseFloor { get; init; } = 2 * MB;

        public static Rules Default { get; } = new();
    }

    /// <summary>All suspects in a range, steadiest and fastest first.</summary>
    public static IReadOnlyList<LeakSuspect> Find(MemoryHistoryRange range, Rules? rules = null)
    {
        rules ??= Rules.Default;
        var list = new List<LeakSuspect>();
        foreach (var history in range.Processes)
        {
            var recent = Recent(history.Points, p => p.Time, rules.Window);
            if (Judge(recent.Select(p => (p.Time, (double)p.PrivateBytes)).ToList(), rules.MinDuration, rules.MinMemoryPerHour, rules.MinMemoryGrowth, rules, noiseFloor: rules.NoiseFloor) is { } memory)
            {
                list.Add(new LeakSuspect(
                    LeakKind.Memory,
                    history.Process,
                    $"{history.Process.Name} ({history.Process.Id}) keeps growing",
                    $"Its memory grew by {Size(memory.Total)} in {Span(memory.Duration)} ({Size(memory.PerHour)} an hour), steadily: it looks like a memory leak. Restarting it returns the memory.",
                    memory.PerHour,
                    memory.Total,
                    memory.Duration,
                    memory.Steadiness,
                    memory.Since));
            }

            if (Judge(recent.Select(p => (p.Time, (double)p.Handles)).ToList(), rules.MinDuration, rules.MinHandlesPerHour, rules.MinHandleGrowth, rules, noiseFloor: 20) is { } handles)
            {
                list.Add(new LeakSuspect(
                    LeakKind.Handles,
                    history.Process,
                    $"{history.Process.Name} ({history.Process.Id}) keeps opening handles",
                    $"Its open handles grew by {handles.Total:N0} in {Span(handles.Duration)} ({handles.PerHour:N0} an hour) and are not released: it looks like a handle leak.",
                    handles.PerHour,
                    handles.Total,
                    handles.Duration,
                    handles.Steadiness,
                    handles.Since));
            }
        }

        var system = Recent(range.System, p => p.Time, rules.Window);
        if (Judge(system.Select(p => (p.Time, (double)p.KernelPools)).ToList(), rules.MinKernelPoolDuration, rules.MinKernelPoolPerHour, rules.MinKernelPoolPerHour, rules, noiseFloor: 4 * MB) is { } pool)
        {
            list.Add(new LeakSuspect(
                LeakKind.KernelPool,
                null,
                "The kernel's memory pools keep growing",
                $"Windows' kernel pools grew by {Size(pool.Total)} in {Span(pool.Duration)} ({Size(pool.PerHour)} an hour). This is usually a driver leak; updating or removing the driver that was added or updated last is the usual fix (Sysinternals PoolMon names it).",
                pool.PerHour,
                pool.Total,
                pool.Duration,
                pool.Steadiness,
                pool.Since));
        }

        return list.OrderByDescending(s => s.Steadiness).ThenByDescending(s => s.Kind == LeakKind.KernelPool).ThenByDescending(s => s.GrowthPerHour).ToList();
    }

    public sealed record Growth(double PerHour, double Total, TimeSpan Duration, double Steadiness, DateTime Since, double Fit, double RisingShare);

    /// <summary>
    /// The steady growth at the end of a series, or null. The series is judged from its most recent drop onward (a
    /// restart or a big release ends the previous run), so an old pattern does not hide a new leak.
    /// </summary>
    public static Growth? Judge(IReadOnlyList<(DateTime Time, double Value)> series, TimeSpan minDuration, double minPerHour, double minTotal, Rules rules, double noiseFloor)
    {
        if (series.Count < rules.MinPoints)
        {
            return null;
        }

        // Start after the last large drop (a release or a restart) or the last gap in recording, whichever is later:
        // what follows is the current, continuously measured run.
        var start = 0;
        for (var i = series.Count - 1; i > 0; i--)
        {
            var drop = series[i - 1].Value - series[i].Value;
            if (drop > Math.Max(noiseFloor, series[i - 1].Value * 0.10) || series[i].Time - series[i - 1].Time > rules.MaxGap)
            {
                start = i;
                break;
            }
        }

        var run = series.Skip(start).ToList();
        if (run.Count < rules.MinPoints)
        {
            return null;
        }

        var duration = run[^1].Time - run[0].Time;
        if (duration < minDuration)
        {
            return null;
        }

        var total = run[^1].Value - run[0].Value;
        if (total < minTotal)
        {
            return null;
        }

        var (slopePerSecond, fit) = Regression(run);
        var perHour = slopePerSecond * 3600;
        if (perHour < minPerHour || fit < rules.MinFit)
        {
            return null;
        }

        var rising = 0;
        for (var i = 1; i < run.Count; i++)
        {
            var noise = Math.Max(noiseFloor, run[i - 1].Value * rules.NoiseShare);
            if (run[i].Value >= run[i - 1].Value - noise)
            {
                rising++;
            }
        }

        var risingShare = (double)rising / (run.Count - 1);
        if (risingShare < rules.MinRisingShare)
        {
            return null;
        }

        return new Growth(perHour, total, duration, Math.Round(fit * risingShare, 3), run[0].Time, fit, risingShare);
    }

    /// <summary>Least-squares slope (per second) and R² of a series.</summary>
    public static (double Slope, double Fit) Regression(IReadOnlyList<(DateTime Time, double Value)> points)
    {
        var t0 = points[0].Time;
        var n = points.Count;
        double sx = 0, sy = 0, sxx = 0, sxy = 0, syy = 0;
        foreach (var (time, value) in points)
        {
            var x = (time - t0).TotalSeconds;
            sx += x;
            sy += value;
            sxx += x * x;
            sxy += x * value;
            syy += value * value;
        }

        var vx = (n * sxx) - (sx * sx);
        var vy = (n * syy) - (sy * sy);
        if (vx <= 0)
        {
            return (0, 0);
        }

        var slope = ((n * sxy) - (sx * sy)) / vx;
        var fit = vy <= 0 ? 0 : Math.Pow((n * sxy) - (sx * sy), 2) / (vx * vy);
        return (slope, fit);
    }

    private static List<T> Recent<T>(IReadOnlyList<T> points, Func<T, DateTime> time, TimeSpan window)
    {
        if (points.Count == 0)
        {
            return new List<T>();
        }

        var cut = time(points[^1]) - window;
        return points.Where(p => time(p) >= cut).ToList();
    }

    private static string Size(double bytes) => MemoryAdvisor.Format((ulong)Math.Max(0, bytes));

    private static string Span(TimeSpan t) => t.TotalHours >= 1 ? $"{t.TotalHours:0.#} hours" : $"{t.TotalMinutes:0} minutes";
}
