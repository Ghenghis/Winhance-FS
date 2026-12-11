using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Thresholds of the ransomware tripwire; tests use their own.</summary>
/// <param name="Window">Files counted within this long of each other make one burst.</param>
/// <param name="MinFiles">Distinct files with scrambled contents in one window that raise the alarm.</param>
/// <param name="MinRenames">Distinct documents renamed to one unknown extension in one window that raise the alarm.</param>
/// <param name="IncidentQuiet">An alarm stays open (later files join it, no second notice) until nothing was counted
/// for this long.</param>
public sealed record TripwireThresholds(TimeSpan Window, int MinFiles, int MinRenames, TimeSpan IncidentQuiet)
{
    /// <summary>20 files in 60 s; an alarm closes after 5 quiet minutes.</summary>
    public static TripwireThresholds Default { get; } = new(TimeSpan.FromSeconds(60), 20, 20, TimeSpan.FromMinutes(5));
}

/// <summary>One file counted by the tripwire.</summary>
/// <param name="Key">The document it was (its path before a rename or an appended extension), for counting distinct files.</param>
/// <param name="File">What was seen.</param>
/// <param name="Scrambled">Its contents now look random where its format promises otherwise.</param>
/// <param name="RenamedTo">The unknown extension it was renamed to, or null.</param>
internal sealed record TripwireHit(string Key, TripwireFile File, bool Scrambled, string? RenamedTo);

/// <summary>
/// The sliding window of the tripwire: counts distinct files with scrambled contents, and distinct documents renamed
/// to the same unknown extension, seen within <see cref="TripwireThresholds.Window"/>. Re-saving one file many times
/// counts once. Not thread-safe (the tripwire calls it under its lock).
/// </summary>
internal sealed class TripwireWindow
{
    private readonly TripwireThresholds _t;
    private readonly Dictionary<string, TripwireHit> _hits = new(StringComparer.OrdinalIgnoreCase);

    public TripwireWindow(TripwireThresholds thresholds) => _t = thresholds;

    /// <summary>Gets the files counted in the window now.</summary>
    public IReadOnlyCollection<TripwireHit> Hits => _hits.Values;

    /// <summary>Counts a file (a second hit for the same document replaces the first, it is still one file).</summary>
    public void Add(TripwireHit hit)
    {
        if (_hits.TryGetValue(hit.Key, out var before))
        {
            // Once scrambled or renamed, it stays so for this window.
            hit = hit with { Scrambled = hit.Scrambled || before.Scrambled, RenamedTo = hit.RenamedTo ?? before.RenamedTo };
        }

        _hits[hit.Key] = hit;
    }

    /// <summary>Drops files seen longer than the window before <paramref name="now"/>.</summary>
    public void Expire(DateTime now)
    {
        foreach (var key in _hits.Where(h => now - h.Value.File.TimeUtc > _t.Window).Select(h => h.Key).ToList())
        {
            _hits.Remove(key);
        }
    }

    /// <summary>
    /// Whether the files in the window raise the alarm: <see cref="TripwireThresholds.MinFiles"/> scrambled ones, or
    /// <see cref="TripwireThresholds.MinRenames"/> renamed to one unknown extension. Returns the trigger, the files
    /// that make it and the new extension of a mass rename.
    /// </summary>
    public (TripwireTrigger Trigger, IReadOnlyList<TripwireHit> Files, string? Extension)? Evaluate(DateTime now)
    {
        Expire(now);
        var scrambled = _hits.Values.Where(h => h.Scrambled).OrderBy(h => h.File.TimeUtc).ToList();
        if (scrambled.Count >= _t.MinFiles)
        {
            return (TripwireTrigger.RandomContents, scrambled, MostCommonExtension(scrambled));
        }

        var renamed = _hits.Values.Where(h => h.RenamedTo != null)
            .GroupBy(h => h.RenamedTo!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        if (renamed != null && renamed.Count() >= _t.MinRenames)
        {
            return (TripwireTrigger.MassRename, renamed.OrderBy(h => h.File.TimeUtc).ToList(), renamed.Key);
        }

        return null;
    }

    public void Clear() => _hits.Clear();

    /// <summary>The unknown extension most of the files now have (<c>.locked</c>), when at least half have one.</summary>
    private static string? MostCommonExtension(IReadOnlyList<TripwireHit> hits)
    {
        var top = hits.Select(h => TripwireFormats.ExtensionOf(h.File.Path))
            .Where(e => !TripwireFormats.IsKnownExtension(e))
            .GroupBy(e => e, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        return top != null && top.Count() * 2 >= hits.Count ? top.Key : null;
    }
}
