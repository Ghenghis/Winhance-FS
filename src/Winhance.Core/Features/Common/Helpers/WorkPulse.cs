using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.Common.Helpers;

/// <summary>What a running task is really doing.</summary>
public enum PulseState
{
    /// <summary>It reported something new a moment ago.</summary>
    Working,

    /// <summary>It said nothing for a while, but Winhance is still computing, reading or writing: a hard part.</summary>
    Busy,

    /// <summary>It said nothing for a while and Winhance does nothing either: it probably hangs.</summary>
    Stopped,
}

/// <param name="Remaining">The time left, or null when it cannot be known honestly.</param>
/// <param name="Quiet">How long ago the last news came.</param>
public sealed record PulseReading(PulseState State, TimeSpan Elapsed, TimeSpan? Remaining, TimeSpan Quiet);

/// <summary>
/// Follows one task: how long it has run, how long it still needs (from the speed of the last half minute, not from a
/// guess), and whether it works or hangs. It never moves a progress bar by itself. Not thread-safe.
/// </summary>
public sealed class WorkPulse
{
    /// <summary>Silence shorter than this is normal.</summary>
    public static readonly TimeSpan QuietAfter = TimeSpan.FromSeconds(10);

    /// <summary>Silence this long, with nothing being computed, read or written either, means it hangs.</summary>
    public static readonly TimeSpan StoppedAfter = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan Enough = TimeSpan.FromSeconds(3);

    private readonly Queue<(TimeSpan At, double Done)> _samples = new();
    private readonly TimeSpan _start;
    private TimeSpan _lastNews;
    private TimeSpan _lastWork;
    private TimeSpan _lastLook;

    public WorkPulse(TimeSpan now) => _start = _lastNews = _lastWork = _lastLook = now;

    /// <summary>The task reported. <paramref name="done"/> is 0 to 1, or null when it cannot be measured.</summary>
    public void Report(TimeSpan now, double? done)
    {
        _lastNews = _lastWork = now;
        if (done is not { } share || !double.IsFinite(share))
        {
            _samples.Clear();
            return;
        }

        share = Math.Clamp(share, 0, 1);
        if (_samples.Count > 0 && share < Last().Done)
        {
            _samples.Clear(); // a next step that counts from the start again
        }

        _samples.Enqueue((now, share));
        while (_samples.Count > 2 && now - _samples.Peek().At > Window)
        {
            _samples.Dequeue();
        }
    }

    /// <param name="ownWork">Whether Winhance itself is computing, reading or writing now.</param>
    public PulseReading Look(TimeSpan now, bool ownWork)
    {
        // Nobody looked for a while (the window was hidden, the PC slept): what happened then is not known, so the wait begins anew.
        if (ownWork || now - _lastLook > QuietAfter)
        {
            _lastWork = now;
        }

        _lastLook = now;

        var quiet = now - _lastNews;
        var state = quiet < QuietAfter ? PulseState.Working
            : now - _lastWork >= StoppedAfter ? PulseState.Stopped
            : PulseState.Busy;
        return new PulseReading(state, now - _start, state == PulseState.Stopped ? null : Remaining(now), quiet);
    }

    private TimeSpan? Remaining(TimeSpan now)
    {
        if (_samples.Count < 2)
        {
            return null;
        }

        var first = _samples.Peek();
        var last = Last();
        // Measured up to now: when nothing comes any more, the time left grows instead of counting down to a lie.
        var span = now - first.At;
        var gained = last.Done - first.Done;
        if (span < Enough || gained < 0.005)
        {
            return null;
        }

        var seconds = (1 - last.Done) * span.TotalSeconds / gained;
        return seconds < TimeSpan.FromDays(2).TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private (TimeSpan At, double Done) Last()
    {
        (TimeSpan, double) last = default;
        foreach (var sample in _samples)
        {
            last = sample;
        }

        return last;
    }

    /// <summary>"about 40 s", "about 3 min", "about 1 h 20 min": as precise as an estimate can be.</summary>
    public static string About(TimeSpan time)
    {
        var s = Math.Max(0, time.TotalSeconds);
        if (s < 5)
        {
            return "a few seconds";
        }

        if (s < 57.5)
        {
            return $"about {Math.Round(s / 5) * 5:0} s";
        }

        var minutes = (int)Math.Max(1, Math.Round(s / 60));
        return minutes < 60 ? $"about {minutes} min" : $"about {minutes / 60} h {minutes % 60} min";
    }
}
