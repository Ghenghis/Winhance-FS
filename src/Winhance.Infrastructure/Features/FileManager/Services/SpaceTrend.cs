using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>One reading of a drive: when (UTC), its free space and its size, in bytes.</summary>
public readonly record struct SpaceSample(DateTime Time, long Free, long Total);

/// <summary>
/// The forecast behind Space watch (plan Z5): how fast a drive fills, from its free-space samples.
/// <para>The fit is a least-squares line through the used space over the last three days (fourteen when the PC
/// was off most of that time), against calendar time, so a PC that runs a few hours a day gets a per-day rate,
/// not a per-running-hour one. Gaps need no special care: nothing is assumed about the time between samples, and
/// a change across a gap (the app was closed, the PC was off) counts as gradual.</para>
/// <para>A single big copy or delete (a step of 2 GB or 0.5 % of the drive, whichever is larger, between two
/// samples taken close together) is left out of the rate: the forecast starts from the free space after it, at
/// the rate seen around it. Steps that keep coming (three or more the same way in the window) are the trend and
/// count.</para>
/// </summary>
public static class SpaceTrend
{
    public const long GB = 1024L * 1024 * 1024;

    /// <summary>The usual window of the fit.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(3);

    /// <summary>The window used when the usual one holds too little history (after a holiday).</summary>
    public static readonly TimeSpan LongWindow = TimeSpan.FromDays(14);

    /// <summary>A forecast needs this much history.</summary>
    public static readonly TimeSpan MinHistory = TimeSpan.FromHours(20);

    public const int MinSamples = 6;

    /// <summary>A step is a single copy or delete only when its two samples are this close (one missed sample).</summary>
    public static readonly TimeSpan CloseSamples = TimeSpan.FromMinutes(75);

    /// <summary>Steps the same way that make a pattern rather than a one-off.</summary>
    public const int RecurringSteps = 3;

    /// <summary>A forecast past this many days is "steady".</summary>
    public const double Horizon = 365;

    /// <summary>"Full": 1 GB or 2 % of the drive, whichever is larger.</summary>
    public static long FloorOf(long total) => Math.Max(GB, total / 50);

    /// <summary>The size of a step that counts as one big copy or delete.</summary>
    public static long JumpOf(long total) => Math.Max(2 * GB, total / 200);

    /// <summary>Changes slower than this (100 MB a day, or 0.01 % of the drive a day) are "steady".</summary>
    public static double SteadyRateOf(long total) => Math.Max(100.0 * 1024 * 1024, total / 10_000.0);

    /// <summary>The trend of one drive from its samples (any order). The newest sample gives the size and free space.</summary>
    public static DriveTrend Fit(string root, IEnumerable<SpaceSample> samples)
    {
        var all = samples.Where(s => s.Total > 0).OrderBy(s => s.Time).ToList();
        if (all.Count == 0)
        {
            return new DriveTrend(root, 0, 0, 0, null, SpaceTrendState.Learning, GB, TimeSpan.Zero);
        }

        var last = all[^1];
        var floor = FloorOf(last.Total);

        // A drive that changed size (resized, or another disk took the letter) starts again.
        var same = all.Where(s => Math.Abs(s.Total - last.Total) <= last.Total / 100).ToList();
        var window = same.Where(s => s.Time >= last.Time - Window).ToList();
        if (window.Count < MinSamples || last.Time - window[0].Time < MinHistory)
        {
            window = same.Where(s => s.Time >= last.Time - LongWindow).ToList();
        }

        var history = last.Time - window[0].Time;
        if (window.Count < MinSamples || history < MinHistory)
        {
            return new DriveTrend(root, last.Total, last.Free, 0, null, SpaceTrendState.Learning, floor, history);
        }

        var rate = RatePerDay(window, JumpOf(last.Total));
        var steady = SteadyRateOf(last.Total);
        if (rate > steady)
        {
            var days = Math.Max(0, (last.Free - floor) / rate);
            if (days <= Horizon)
            {
                return new DriveTrend(root, last.Total, last.Free, rate, days, SpaceTrendState.Filling, floor, history);
            }
        }

        var state = rate < -steady ? SpaceTrendState.Freeing : SpaceTrendState.Steady;
        return new DriveTrend(root, last.Total, last.Free, rate, null, state, floor, history);
    }

    /// <summary>The slope of the used space in bytes per day, one-off jumps left out (see the class notes).</summary>
    internal static double RatePerDay(IReadOnlyList<SpaceSample> window, long jump)
    {
        var steps = new long[window.Count];
        var oneOff = new bool[window.Count];
        int up = 0, down = 0;
        for (var i = 1; i < window.Count; i++)
        {
            // Used space = total - free; its change is the fall in free space.
            steps[i] = window[i - 1].Free - window[i].Free;
            if (Math.Abs(steps[i]) >= jump && window[i].Time - window[i - 1].Time <= CloseSamples)
            {
                oneOff[i] = true;
                if (steps[i] > 0)
                {
                    up++;
                }
                else
                {
                    down++;
                }
            }
        }

        // The used space with the one-off jumps taken out, against days since the first sample.
        var t0 = window[0].Time;
        var x = new double[window.Count];
        var y = new double[window.Count];
        double used = 0;
        for (var i = 0; i < window.Count; i++)
        {
            if (i > 0)
            {
                var keep = !oneOff[i] || (steps[i] > 0 ? up >= RecurringSteps : down >= RecurringSteps);
                if (keep)
                {
                    used += steps[i];
                }
            }

            x[i] = (window[i].Time - t0).TotalDays;
            y[i] = used;
        }

        var mx = x.Average();
        var my = y.Average();
        double sxy = 0, sxx = 0;
        for (var i = 0; i < x.Length; i++)
        {
            sxy += (x[i] - mx) * (y[i] - my);
            sxx += (x[i] - mx) * (x[i] - mx);
        }

        return sxx > 0 ? sxy / sxx : 0;
    }
}
