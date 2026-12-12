using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Shared wording of the weekly report's lines.</summary>
internal static class ReportText
{
    /// <summary>Lines listed one by one per section before "and N more".</summary>
    public const int MaxListed = 5;

    public static string Size(long bytes) => SpaceWatchService.Size(bytes);

    /// <summary>"Mon 8 Dec" in local time.</summary>
    public static string Day(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture);

    public static string Plural(int count, string one, string many) =>
        count.ToString("N0", CultureInfo.CurrentCulture) + " " + (count == 1 ? one : many);

    public static bool In(DateTime utc, DateTime fromUtc, DateTime toUtc) => utc >= fromUtc && utc <= toUtc;

    /// <summary>The first <see cref="MaxListed"/> lines and an "and N more" line.</summary>
    public static IEnumerable<WeeklyReportLine> Listed<T>(IReadOnlyList<T> items, Func<T, string> text, WeeklyReportLink link)
    {
        foreach (var item in items.Take(MaxListed))
        {
            yield return new WeeklyReportLine(text(item), link);
        }

        if (items.Count > MaxListed)
        {
            yield return new WeeklyReportLine($"and {items.Count - MaxListed:N0} more", link);
        }
    }

    public static Task<IReadOnlyList<WeeklyReportLine>> Done(List<WeeklyReportLine> lines) =>
        Task.FromResult<IReadOnlyList<WeeklyReportLine>>(lines);
}

/// <summary>
/// Drive space (Space watch, Z5): each fixed drive's free space at the start and the end of the week, from the
/// readings Space watch keeps, and the warnings it gave in the week.
/// </summary>
public sealed class SpaceReportSource : IWeeklyReportSource
{
    /// <summary>A change smaller than this reads as "held".</summary>
    public const long Unchanged = 100L * 1024 * 1024;

    private readonly Func<CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>> _readHistory;
    private readonly NoticeLog? _notices;

    public SpaceReportSource(Func<CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>> readHistory, NoticeLog? notices = null)
    {
        _readHistory = readHistory ?? throw new ArgumentNullException(nameof(readHistory));
        _notices = notices;
    }

    public string Id => "space";

    public string Title => "Drive space";

    public int Order => 10;

    public async Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var history = await _readHistory(cancellationToken).ConfigureAwait(false);
        var lines = new List<WeeklyReportLine>();
        foreach (var (root, samples) in history.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
        {
            // The reading nearest the start (the last one before it, else the first in the week) and the last one.
            var start = samples.LastOrDefault(s => s.Time <= fromUtc);
            if (start == default)
            {
                start = samples.FirstOrDefault(s => ReportText.In(s.Time, fromUtc, toUtc));
            }

            var end = samples.LastOrDefault(s => s.Time <= toUtc);
            if (start == default || end == default || end.Time <= start.Time || end.Time < fromUtc)
            {
                continue;
            }

            var drive = root.TrimEnd('\\');
            var change = end.Free - start.Free;
            var span = $"{ReportText.Size(start.Free)} free on {ReportText.Day(start.Time)}, {ReportText.Size(end.Free)} on {ReportText.Day(end.Time)}";
            var text = Math.Abs(change) < Unchanged
                ? $"{drive} free space held ({span})"
                : change > 0
                    ? $"{drive} has {ReportText.Size(change)} more free space ({span})"
                    : $"{drive} has {ReportText.Size(-change)} less free space ({span})";
            lines.Add(new WeeklyReportLine(text, WeeklyReportLink.DriveAtlas));
        }

        if (lines.Count == 0)
        {
            lines.Add(new WeeklyReportLine("No free-space readings this week: Space watch reads the drives while Winhance is open."));
        }

        var warnings = _notices?.Between(fromUtc, toUtc)
            .Where(n => n.Kind is NoticeKind.SpaceRunningOut or NoticeKind.FolderGrewFast)
            .Reverse()
            .ToList() ?? new List<NoticeLogEntry>();
        lines.AddRange(ReportText.Listed(warnings, n => $"Space watch warned on {ReportText.Day(n.TimeUtc)}: {n.Title}", WeeklyReportLink.DriveAtlas));
        return lines;
    }
}

/// <summary>Space returned by clean-ups (Cleanup suggestions, Clean Selected), from the notices they posted.</summary>
public sealed class CleanupReportSource : IWeeklyReportSource
{
    private readonly NoticeLog _notices;

    public CleanupReportSource(NoticeLog notices) => _notices = notices ?? throw new ArgumentNullException(nameof(notices));

    public string Id => "cleanups";

    public string Title => "Space returned by clean-ups";

    public int Order => 20;

    public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var cleans = _notices.Between(fromUtc, toUtc).Where(n => n.Kind == NoticeKind.CleanFinished).Reverse().ToList();
        var lines = new List<WeeklyReportLine>();
        if (cleans.Count > 0)
        {
            var measured = cleans.Where(c => c.Bytes != null).ToList();
            lines.Add(new WeeklyReportLine(
                measured.Count > 0
                    ? $"{ReportText.Plural(cleans.Count, "clean-up", "clean-ups")} removed {ReportText.Size(measured.Sum(c => c.Bytes!.Value))}"
                    : $"{ReportText.Plural(cleans.Count, "clean-up", "clean-ups")} finished",
                WeeklyReportLink.CleanupSuggestions));
            lines.AddRange(ReportText.Listed(cleans, c => $"{ReportText.Day(c.TimeUtc)}: {c.Message}", WeeklyReportLink.CleanupSuggestions));
        }

        return ReportText.Done(lines);
    }
}

/// <summary>
/// Leaks found (memory history, G3/G4): the leak detector run over the week's memory history, a six-hour window
/// every three hours (how it looks at a live recording), each program listed once with its largest growth.
/// </summary>
public sealed class LeakReportSource : IWeeklyReportSource
{
    /// <summary>The detector judges the last six hours; windows end every three hours so none is missed.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromHours(6);

    public static readonly TimeSpan Step = TimeSpan.FromHours(3);

    private readonly IMemoryHistoryService _history;

    public LeakReportSource(IMemoryHistoryService history) => _history = history ?? throw new ArgumentNullException(nameof(history));

    public string Id => "leaks";

    public string Title => "Leaks found";

    public int Order => 30;

    public async Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        // Memory history keeps local times.
        var from = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).ToLocalTime();
        var to = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc).ToLocalTime();
        // Whether the week was recorded is read from the week's history itself (the recorder's own state says only
        // what it sampled since this start of Winhance).
        var recorded = false;
        var found = new Dictionary<(LeakKind, HistoryProcess?), LeakSuspect>();
        for (var day = from; day < to; day = day.AddDays(1))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var dayEnd = day.AddDays(1) < to ? day.AddDays(1) : to;
            var range = await _history.ReadAsync(day - Window, dayEnd, cancellationToken).ConfigureAwait(false);
            recorded |= range.System.Any(p => p.Time >= from && p.Time <= to) || range.Processes.Any(h => h.Points.Any(p => p.Time >= from && p.Time <= to));
            for (var end = day + Step; ; end += Step)
            {
                if (end > dayEnd)
                {
                    end = dayEnd;
                }

                foreach (var suspect in _history.FindLeaks(Slice(range, end - Window, end)))
                {
                    // The look-back reaches before the week: a growth that ended before it is not this week's.
                    if (suspect.Since + suspect.Duration < from)
                    {
                        continue;
                    }

                    var key = (suspect.Kind, suspect.Process);
                    if (!found.TryGetValue(key, out var known) || suspect.TotalGrowth > known.TotalGrowth)
                    {
                        found[key] = suspect;
                    }
                }

                if (end >= dayEnd)
                {
                    break;
                }
            }
        }

        if (!recorded)
        {
            return new[] { new WeeklyReportLine("Memory history recorded nothing this week: it records while Winhance is open and its switch in Memory Cleaner is on.", WeeklyReportLink.MemoryCleaner) };
        }

        var list = found.Values.OrderByDescending(s => s.Kind == LeakKind.KernelPool).ThenByDescending(s => s.TotalGrowth).ToList();
        var lines = new List<WeeklyReportLine>();
        if (list.Count == 0)
        {
            lines.Add(new WeeklyReportLine("No program grew steadily enough to look like a leak.", WeeklyReportLink.MemoryCleaner));
            return lines;
        }

        lines.AddRange(ReportText.Listed(list, Describe, WeeklyReportLink.MemoryCleaner));
        return lines;
    }

    /// <summary>"chrome.exe (1234) keeps growing: +600 MB in 5 h, from Tue 9 Dec".</summary>
    internal static string Describe(LeakSuspect s)
    {
        var growth = s.Kind == LeakKind.Handles
            ? $"+{s.TotalGrowth.ToString("N0", CultureInfo.CurrentCulture)} handles"
            : "+" + ReportText.Size((long)s.TotalGrowth);
        var hours = s.Duration.TotalHours < 1 ? $"{s.Duration.TotalMinutes:0} min" : $"{s.Duration.TotalHours:0.#} h";
        return $"{s.Title}: {growth} in {hours}, from {s.Since.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture)}";
    }

    /// <summary>The points of a range after <paramref name="from"/> up to <paramref name="to"/>.</summary>
    internal static MemoryHistoryRange Slice(MemoryHistoryRange range, DateTime from, DateTime to) => new(
        from,
        to,
        range.System.Where(p => p.Time > from && p.Time <= to).ToList(),
        range.Processes
            .Select(h => new ProcessHistory(h.Process, h.Points.Where(p => p.Time > from && p.Time <= to).ToList()))
            .Where(h => h.Points.Count > 1)
            .ToList());
}

/// <summary>Downloads that were copies of files already on the PC (Duplicate watch, Z6), found in the week.</summary>
public sealed class DuplicateReportSource : IWeeklyReportSource
{
    private readonly IDuplicateWatchService _watch;
    private readonly NoticeLog? _notices;

    /// <param name="notices">The notice log: every duplicate found is noted there, also one deleted or dismissed since.</param>
    public DuplicateReportSource(IDuplicateWatchService watch, NoticeLog? notices = null)
    {
        _watch = watch ?? throw new ArgumentNullException(nameof(watch));
        _notices = notices;
    }

    public string Id => "duplicates";

    public string Title => "Downloads you already had";

    public int Order => 40;

    public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var found = _watch.GetFound().Where(d => ReportText.In(d.FoundUtc, fromUtc, toUtc)).OrderByDescending(d => d.Size).ToList();

        // Counted from what was found (the notice log keeps it); the list names those still there to act on.
        var noted = _notices?.Between(fromUtc, toUtc).Where(n => n.Kind == NoticeKind.DuplicateDownload).ToList() ?? new List<NoticeLogEntry>();
        var count = Math.Max(found.Count, noted.Count);
        var bytes = Math.Max(found.Sum(d => d.Size), noted.Sum(n => n.Bytes ?? 0));
        var lines = new List<WeeklyReportLine>();
        if (count > 0)
        {
            lines.Add(new WeeklyReportLine(
                $"{ReportText.Plural(count, "new download was an exact copy", "new downloads were exact copies")} of files already on the PC"
                    + (bytes > 0 ? $" ({ReportText.Size(bytes)})" : string.Empty)
                    + (found.Count < count ? $"; {(count - found.Count).ToString("N0", CultureInfo.CurrentCulture)} dealt with since" : string.Empty),
                WeeklyReportLink.DuplicateFinder));
            lines.AddRange(ReportText.Listed(
                found,
                d => $"{System.IO.Path.GetFileName(d.Path)} ({ReportText.Size(d.Size)}), same as {d.Copies.FirstOrDefault()}",
                WeeklyReportLink.DuplicateFinder));
        }

        return ReportText.Done(lines);
    }
}

/// <summary>Deleted files (Z8): what the safety net saw deleted in the week, and the files recovered.</summary>
public sealed class DeletedReportSource : IWeeklyReportSource
{
    private readonly IDeletedFileWatch? _watch;
    private readonly NoticeLog? _notices;

    public DeletedReportSource(IDeletedFileWatch? watch, NoticeLog? notices = null)
    {
        _watch = watch;
        _notices = notices;
    }

    public string Id => "deleted";

    public string Title => "Deleted files";

    public int Order => 50;

    public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var lines = new List<WeeklyReportLine>();
        var recoveries = _notices?.Between(fromUtc, toUtc).Where(n => n.Kind == NoticeKind.FilesRecovered).Reverse().ToList() ?? new List<NoticeLogEntry>();
        if (recoveries.Count > 0)
        {
            var files = recoveries.Sum(r => r.Items ?? 0);
            var bytes = recoveries.Sum(r => r.Bytes ?? 0);
            lines.Add(new WeeklyReportLine(
                files > 0
                    ? $"You recovered {ReportText.Plural(files, "deleted file", "deleted files")}" + (bytes > 0 ? $" ({ReportText.Size(bytes)})" : string.Empty)
                    : $"You recovered deleted files {ReportText.Plural(recoveries.Count, "time", "times")}",
                WeeklyReportLink.RecentlyDeleted));
        }

        if (_watch != null)
        {
            var deleted = _watch.Current.Files
                .Where(f => f.File.Deleted is { } d && ReportText.In(DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime(), fromUtc, toUtc))
                .ToList();
            if (deleted.Count > 0)
            {
                var recoverable = deleted.Count(f => f.File.CanRecover);
                lines.Add(new WeeklyReportLine(
                    $"{ReportText.Plural(deleted.Count, "file was", "files were")} deleted outside the Recycle Bin ({ReportText.Size(deleted.Sum(f => f.File.Size))}); {recoverable.ToString("N0", CultureInfo.CurrentCulture)} can still be recovered",
                    WeeklyReportLink.RecentlyDeleted));
            }
            else if (!_watch.AutoCheck)
            {
                lines.Add(new WeeklyReportLine("The automatic check of deleted files is off.", WeeklyReportLink.RecentlyDeleted));
            }
        }

        return ReportText.Done(lines);
    }
}

/// <summary>Downloads tidy (Z9): files it sorted and moves undone in the week, or what its dry run would do.</summary>
public sealed class DownloadsTidyReportSource : IWeeklyReportSource
{
    private readonly IDownloadsTidyService _tidy;

    public DownloadsTidyReportSource(IDownloadsTidyService tidy) => _tidy = tidy ?? throw new ArgumentNullException(nameof(tidy));

    public string Id => "tidy";

    public string Title => "Downloads tidy";

    public int Order => 60;

    public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var lines = new List<WeeklyReportLine>();
        var moves = _tidy.Moves;
        var moved = moves.Where(m => ReportText.In(m.MovedUtc, fromUtc, toUtc)).ToList();
        if (moved.Count > 0)
        {
            var folders = string.Join(", ", moved.GroupBy(m => m.Folder, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => $"{g.Key} {g.Count().ToString("N0", CultureInfo.CurrentCulture)}"));
            lines.Add(new WeeklyReportLine(
                $"Sorted {ReportText.Plural(moved.Count, "download", "downloads")} ({ReportText.Size(moved.Sum(m => m.Size))}) into folders: {folders}",
                WeeklyReportLink.DownloadsTidy));
        }

        var undone = moves.Count(m => m.UndoneUtc is { } u && ReportText.In(u, fromUtc, toUtc));
        if (undone > 0)
        {
            lines.Add(new WeeklyReportLine($"{ReportText.Plural(undone, "move was", "moves were")} undone", WeeklyReportLink.DownloadsTidy));
        }

        if (_tidy.State is DownloadsTidyState.Trial or DownloadsTidyState.TrialReady)
        {
            var planned = _tidy.TrialReport.Count(p => ReportText.In(p.SeenUtc, fromUtc, toUtc));
            lines.Add(new WeeklyReportLine(
                $"Dry run: it would have sorted {ReportText.Plural(planned, "download", "downloads")}" +
                (_tidy.State == DownloadsTidyState.TrialReady ? "; the report waits for Accept or Cancel" : string.Empty),
                WeeklyReportLink.DownloadsTidy));
        }

        return ReportText.Done(lines);
    }
}

/// <summary>Drive catalogs (Z7): USB disks and other drives catalogued (or brought up to date) in the week.</summary>
public sealed class CatalogReportSource : IWeeklyReportSource
{
    private readonly IDriveCatalogService _catalogs;

    public CatalogReportSource(IDriveCatalogService catalogs) => _catalogs = catalogs ?? throw new ArgumentNullException(nameof(catalogs));

    public string Id => "catalogs";

    public string Title => "Drive catalogs";

    public int Order => 70;

    public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var built = _catalogs.Catalogs.Where(c => ReportText.In(c.BuiltUtc, fromUtc, toUtc)).OrderByDescending(c => c.BuiltUtc).ToList();
        var lines = new List<WeeklyReportLine>();
        if (built.Count > 0)
        {
            lines.Add(new WeeklyReportLine(
                $"{ReportText.Plural(built.Count, "drive was", "drives were")} catalogued: their files stay searchable when unplugged",
                WeeklyReportLink.DriveCatalogs));
            lines.AddRange(ReportText.Listed(
                built,
                c => $"{(c.Label.Length > 0 ? c.Label : c.Root.TrimEnd('\\'))} ({c.Serial}): {ReportText.Plural((int)Math.Min(c.Files, int.MaxValue), "file", "files")}, {ReportText.Day(c.BuiltUtc)}",
                WeeklyReportLink.DriveCatalogs));
        }

        return ReportText.Done(lines);
    }
}

/// <summary>What Memory Autopilot (plan Z10) did, would have done (watch-only rules) and had undone in the week.</summary>
public sealed class AutopilotReportSource : IWeeklyReportSource
{
    private readonly Winhance.Core.Features.AdvancedTools.Interfaces.IAutopilotService _autopilot;

    public AutopilotReportSource(Winhance.Core.Features.AdvancedTools.Interfaces.IAutopilotService autopilot) =>
        _autopilot = autopilot ?? throw new ArgumentNullException(nameof(autopilot));

    public string Id => "autopilot";

    public string Title => "Memory Autopilot";

    public int Order => 80;

    public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
    {
        var lines = new List<WeeklyReportLine>();
        var actions = _autopilot.GetActions(fromUtc).Where(a => ReportText.In(a.TimeUtc, fromUtc, toUtc)).ToList();

        var done = actions.Where(a => a.Status == Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionStatus.Done).ToList();
        if (done.Count > 0)
        {
            var kinds = string.Join(", ", done.GroupBy(a => a.Action).OrderByDescending(g => g.Count())
                .Select(g => $"{Describe(g.Key)} {g.Count().ToString("N0", CultureInfo.CurrentCulture)}"));
            var programs = string.Join(", ", done.Select(a => a.Program).Distinct(StringComparer.OrdinalIgnoreCase).Take(5));
            lines.Add(new WeeklyReportLine(
                $"Acted {ReportText.Plural(done.Count, "time", "times")} ({kinds}) on {programs}",
                WeeklyReportLink.MemoryCleaner));
        }

        // An action taken before the week can be undone in it.
        var undone = _autopilot.GetActions(DateTime.MinValue).Count(a => a.UndoneUtc is { } u && ReportText.In(u, fromUtc, toUtc));
        if (undone > 0)
        {
            lines.Add(new WeeklyReportLine($"{ReportText.Plural(undone, "action was", "actions were")} undone", WeeklyReportLink.MemoryCleaner));
        }

        var would = actions.Count(a => a.Status == Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionStatus.WouldHave);
        if (would > 0)
        {
            lines.Add(new WeeklyReportLine(
                $"Rules still watching noted {ReportText.Plural(would, "action", "actions")} they would have taken (nothing was done)",
                WeeklyReportLink.MemoryCleaner));
        }

        var failed = actions.Count(a => a.Status is Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionStatus.Failed
            or Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionStatus.Interrupted);
        if (failed > 0)
        {
            lines.Add(new WeeklyReportLine($"{ReportText.Plural(failed, "action", "actions")} did not complete", WeeklyReportLink.MemoryCleaner));
        }

        // Plan G14: what the actions returned, from the check five minutes after each one.
        var checkedActions = done.Where(a => a.CheckedUtc != null && (a.MemoryChecked > 0 || a.ReturnedBytes != 0) && ReturnsMemory(a.Action)).ToList();
        if (checkedActions.Count > 0)
        {
            var returned = checkedActions.Sum(a => Math.Max(0, a.ReturnedBytes));
            lines.Add(new WeeklyReportLine(
                $"Memory returned, checked five minutes after each action: {ReportText.Size(returned)} ({ReportText.Plural(checkedActions.Count, "action", "actions")})",
                WeeklyReportLink.MemoryCleaner));
        }

        var cameBack = done.Count(a => a.CameBack == true);
        if (cameBack > 0)
        {
            lines.Add(new WeeklyReportLine(
                $"{ReportText.Plural(cameBack, "program", "programs")} ended or restarted ran again five minutes later",
                WeeklyReportLink.MemoryCleaner));
        }

        // Rules switched on that matched nothing all week: candidates to change or switch off.
        var never = (_autopilot.Rules ?? Array.Empty<Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotRule>())
            .Where(r => r.Enabled && (_autopilot.LastMatchedUtc(r.Id) is not { } last || last < fromUtc))
            .Select(r => r.Name)
            .ToList();
        if (never.Count > 0)
        {
            lines.Add(new WeeklyReportLine(
                $"{ReportText.Plural(never.Count, "rule", "rules")} never matched: {string.Join("; ", never.Take(5))}{(never.Count > 5 ? $" and {never.Count - 5} more" : string.Empty)}",
                WeeklyReportLink.MemoryCleaner));
        }

        return Task.FromResult<IReadOnlyList<WeeklyReportLine>>(lines);
    }

    /// <summary>Actions whose point is to give memory back (the others change priority or CPU).</summary>
    private static bool ReturnsMemory(Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind kind) =>
        kind is Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.Trim
            or Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.MemoryCap
            or Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.Restart
            or Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.End;

    private static string Describe(Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind kind) => kind switch
    {
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.Trim => "trimmed",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.EfficiencyMode => "Efficiency mode",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.LowerPriority => "lower priority",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.Restart => "restarted",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.End => "ended",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.MemoryCap => "memory capped",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.CpuLimit => "CPU limited",
        Winhance.Core.Features.AdvancedTools.Interfaces.AutopilotActionKind.BackgroundBalance => "lowered while a game was in front",
        _ => kind.ToString(),
    };
}
