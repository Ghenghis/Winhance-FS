using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Problem finders Windows lacks (plan H10): from the live name index when the place is indexed (one pass, no disk
/// scan), otherwise by walking the folder (<see cref="ProblemWalker"/>). Shortcuts are then read from disk to see
/// whether their targets are gone. Nothing is changed here.
/// </summary>
public sealed class ProblemFinderService : IProblemFinderService
{
    private readonly INexusIndexerService? _index;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _utcNow;
    private readonly long _crowded;
    private readonly int _longPath;

    public ProblemFinderService(INexusIndexerService? index, ILogService? log = null)
        : this(index, log, null, 100_000, 260)
    {
    }

    /// <summary>Tests choose the clock and the thresholds.</summary>
    public ProblemFinderService(INexusIndexerService? index, ILogService? log, Func<DateTime>? utcNow, long crowded, int longPath)
    {
        _index = index;
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _crowded = crowded;
        _longPath = longPath;
    }

    /// <summary>Most items listed per kind.</summary>
    public const int Limit = 500;

    public async Task<ProblemScan> FindAsync(string? folder, CancellationToken cancellationToken = default)
    {
        var options = new NexusProblemOptions(_utcNow(), Limit, _longPath, _crowded);
        NexusProblemReport? report = null;
        var fromIndex = false;
        if (_index is { IsAvailable: true, HasIndex: true })
        {
            try
            {
                report = await _index.GetProblemsAsync(string.IsNullOrWhiteSpace(folder) ? null : folder, options, cancellationToken).ConfigureAwait(false);
                fromIndex = true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                // Not in the index (or an engine without the finders): the folder is walked instead.
                _log?.Log(LogLevel.Info, $"Problem finders: {ex.Message}; walking the folder instead.");
            }
        }

        if (report == null)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return ProblemScan.Nothing("There is no search index to look in: build it in File Manager → Search, or choose a folder.");
            }

            if (!Directory.Exists(folder))
            {
                return ProblemScan.Nothing($"{folder} is not a folder that is there.");
            }

            report = await Task.Run(() => ProblemWalker.Walk(folder, options, cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        var groups = await Task.Run(() => Groups(report, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new ProblemScan(report.Folder, groups, fromIndex, report.Complete, report.Milliseconds, null);
    }

    public bool StillThere(FoundProblem problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        try
        {
            switch (problem.Kind)
            {
                case ProblemKind.EmptyFolders:
                    // Every file anywhere inside, hidden ones and links included; a folder that cannot be read fully
                    // is not called empty.
                    if (!Directory.Exists(problem.Path) || IsRoot(problem.Path))
                    {
                        return false;
                    }

                    var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0 };
                    return !Directory.EnumerateFiles(problem.Path, "*", all).Any()
                        && !Directory.EnumerateDirectories(problem.Path, "*", all).Any(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0);
                case ProblemKind.BrokenShortcut:
                    return File.Exists(problem.Path) && ShortcutTarget.Read(problem.Path) is { } target && ShortcutTarget.IsMissing(target);
                case ProblemKind.ZeroByte:
                    var file = new FileInfo(problem.Path);
                    return file.Exists && file.Length == 0;
                default:
                    return false; // explained, not fixed
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static bool IsRoot(string path) =>
        Path.GetPathRoot(path) is { } root && string.Equals(root.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private List<ProblemGroup> Groups(NexusProblemReport report, CancellationToken ct)
    {
        var groups = new List<ProblemGroup>();
        foreach (var list in report.Lists)
        {
            switch (list.Kind)
            {
                case "longPaths":
                    groups.Add(Group(ProblemKind.LongPath, list, i => new FoundProblem(ProblemKind.LongPath, i.Path, i.Count, i.Size)));
                    break;
                case "caseClashes":
                    groups.Add(Group(ProblemKind.CaseClash, list, i => new FoundProblem(ProblemKind.CaseClash, i.Path, i.Count, Names: i.Names)));
                    break;
                case "emptyFolders":
                    groups.Add(Group(ProblemKind.EmptyFolders, list, i => new FoundProblem(ProblemKind.EmptyFolders, i.Path, i.Count)));
                    break;
                case "shortcuts":
                    groups.Add(BrokenShortcuts(list, ct));
                    break;
                case "futureDates":
                    groups.Add(Group(ProblemKind.FutureDate, list, i => new FoundProblem(ProblemKind.FutureDate, i.Path, 0, i.Size, i.ModifiedUtc)));
                    break;
                case "zeroByte":
                    groups.Add(Group(ProblemKind.ZeroByte, list, i => new FoundProblem(ProblemKind.ZeroByte, i.Path)));
                    break;
                case "crowded":
                    groups.Add(Group(ProblemKind.CrowdedFolder, list, i => new FoundProblem(ProblemKind.CrowdedFolder, i.Path, i.Count)));
                    break;
            }
        }

        return groups.OrderBy(g => g.Kind).ToList();
    }

    private static ProblemGroup Group(ProblemKind kind, NexusProblemList list, Func<NexusProblemItem, FoundProblem> make) =>
        new(kind, list.Total, list.Items.Select(make).ToList());

    /// <summary>Reads every listed shortcut and keeps those whose local target is gone.</summary>
    private ProblemGroup BrokenShortcuts(NexusProblemList list, CancellationToken ct)
    {
        var broken = new List<FoundProblem>();
        foreach (var item in list.Items)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (ShortcutTarget.Read(item.Path) is { } target && ShortcutTarget.IsMissing(target))
                {
                    broken.Add(new FoundProblem(ProblemKind.BrokenShortcut, item.Path, Size: item.Size, Target: target));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A shortcut that cannot be read is not called broken.
                _log?.Log(LogLevel.Debug, $"Problem finders: could not read {item.Path}: {ex.Message}");
            }
        }

        return new ProblemGroup(ProblemKind.BrokenShortcut, broken.Count, broken.Take(Limit).ToList());
    }
}
