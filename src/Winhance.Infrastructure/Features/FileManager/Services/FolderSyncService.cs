using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Folder compare and one-way sync with undo (plan D9; see <see cref="IFolderSyncService"/>). The comparison is the
/// existing <see cref="ICompareService"/> folder compare (subfolders included, hidden files left out); the sync and
/// its undo are here. Syncs are kept for undo in <c>%LOCALAPPDATA%\Winhance\folder-sync.json</c>.
/// </summary>
public sealed class FolderSyncService : IFolderSyncService
{
    /// <summary>How many syncs are kept for undo.</summary>
    public const int MaxRuns = 30;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ICompareService _compare;
    private readonly string _stateFile;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _op = new(1, 1);
    private List<FolderSyncRun>? _runs;

    /// <summary>Where syncs are kept for undo (<c>WINHANCE_FOLDER_SYNC_FILE</c> for tests; portable mode honoured).</summary>
    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("WINHANCE_FOLDER_SYNC_FILE") is { Length: > 0 } f
            ? f
            : Winhance.Core.Features.Common.Helpers.AppDataPaths.InRoot("folder-sync.json");

    /// <param name="compare">The folder comparison.</param>
    /// <param name="stateFile">Where syncs are kept for undo; defaults to the per-user Winhance folder.</param>
    /// <param name="log">Optional log.</param>
    /// <param name="clock">UTC now.</param>
    public FolderSyncService(ICompareService compare, string? stateFile = null, ILogService? log = null, Func<DateTime>? clock = null)
    {
        _compare = compare ?? throw new ArgumentNullException(nameof(compare));
        _stateFile = stateFile ?? DefaultFile;
        _log = log;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Gets or sets the Recycle Bin used (tests replace it).</summary>
    internal IFileRecycler Recycler { get; set; } = ShellRecycler.Instance;

    /// <inheritdoc />
    public IReadOnlyList<FolderSyncRun> Runs
    {
        get
        {
            var runs = Loaded();
            lock (_gate)
            {
                return runs.AsEnumerable().Reverse().ToList();
            }
        }
    }

    /// <inheritdoc />
    public async Task<FolderCompareReport> CompareAsync(string left, string right, FolderCompareBy by, CancellationToken cancellationToken = default)
    {
        left = FolderRulesService.Normal(left ?? throw new ArgumentNullException(nameof(left)));
        right = FolderRulesService.Normal(right ?? throw new ArgumentNullException(nameof(right)));
        if (!Directory.Exists(left))
        {
            throw new DirectoryNotFoundException($"The left folder was not found: {left}");
        }

        if (!Directory.Exists(right))
        {
            throw new DirectoryNotFoundException($"The right folder was not found: {right}");
        }

        if (string.Equals(left, right, StringComparison.OrdinalIgnoreCase) || Inside(left, right) || Inside(right, left))
        {
            throw new ArgumentException("Choose two separate folders: one is the other or is inside it.");
        }

        var result = await _compare.CompareFoldersAsync(
            left,
            right,
            new FolderCompareOptions
            {
                Recursive = true,
                IncludeHidden = false,
                CompareSizes = true,
                CompareDates = by == FolderCompareBy.SizeAndDate,
                CompareContents = by == FolderCompareBy.Content,
            },
            null,
            cancellationToken).ConfigureAwait(false);

        var rows = new List<FolderCompareRow>();
        foreach (var path in result.OnlyInFirst)
        {
            var info = new FileInfo(Path.Combine(left, path));
            rows.Add(new FolderCompareRow(path, FolderCompareState.OnlyLeft, info.Length, null, info.LastWriteTime, null));
        }

        foreach (var path in result.OnlyInSecond)
        {
            var info = new FileInfo(Path.Combine(right, path));
            rows.Add(new FolderCompareRow(path, FolderCompareState.OnlyRight, null, info.Length, null, info.LastWriteTime));
        }

        foreach (var d in result.Different)
        {
            rows.Add(new FolderCompareRow(d.RelativePath, FolderCompareState.Different, d.Size1, d.Size2, d.Date1, d.Date2));
        }

        foreach (var path in result.Identical)
        {
            var l = new FileInfo(Path.Combine(left, path));
            var r = new FileInfo(Path.Combine(right, path));
            rows.Add(new FolderCompareRow(path, FolderCompareState.Same, l.Length, r.Length, l.LastWriteTime, r.LastWriteTime));
        }

        return new FolderCompareReport(left, right, by, rows.OrderBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <inheritdoc />
    public FolderSyncPlan PlanLeftToRight(FolderCompareReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var steps = report.Rows
            .Where(r => r.State is FolderCompareState.OnlyLeft or FolderCompareState.Different)
            .Select(r => new FolderSyncStep(r.RelativePath, r.State == FolderCompareState.OnlyLeft ? FolderSyncStepKind.Copy : FolderSyncStepKind.Replace, r.LeftSize ?? 0))
            .ToList();
        return new FolderSyncPlan(report.Left, report.Right, steps);
    }

    /// <inheritdoc />
    public async Task<FolderSyncOutcome> SyncAsync(FolderSyncPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        var done = new List<FolderSyncDone>();
        var created = new List<string>();
        var problems = new List<string>();
        var run = new FolderSyncRun(Guid.NewGuid().ToString("N"), plan.Left, plan.Right, _clock(), done);
        try
        {
            // Saved before the first file is written and after each one, so every change has its undo record.
            Add(run);
            foreach (var step in plan.Steps)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    problems.Add("Stopped before the end; what was done so far can be undone.");
                    break;
                }

                var source = Path.Combine(plan.Left, step.RelativePath);
                var target = Path.Combine(plan.Right, step.RelativePath);
                if (!Within(plan.Left, source) || !Within(plan.Right, target))
                {
                    problems.Add($"{step.RelativePath}: not inside the folders; left alone.");
                    continue;
                }

                if (Do(step, source, target, created) is { } outcome)
                {
                    if (outcome.Problem != null)
                    {
                        problems.Add($"{step.RelativePath}: {outcome.Problem}");
                    }
                    else
                    {
                        done.Add(outcome.Done!);
                        run = run with { Done = done.ToList(), CreatedFolders = created.ToList() };
                        Update(run);
                    }
                }
            }

            run = run with { Done = done.ToList(), CreatedFolders = created.ToList() };
            Update(run);
        }
        finally
        {
            _op.Release();
        }

        _log?.Log(LogLevel.Info, $"Folder sync {plan.Left} → {plan.Right}: {done.Count(d => d.Kind == FolderSyncStepKind.Copy)} copied, {done.Count(d => d.Kind == FolderSyncStepKind.Replace)} replaced, {problems.Count} left as they were");
        RaiseChanged();
        return new FolderSyncOutcome(run, problems);
    }

    /// <inheritdoc />
    public async Task<FolderSyncUndoResult> UndoAsync(string runId, CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        var undone = 0;
        var problems = new List<string>();
        try
        {
            var run = Runs.FirstOrDefault(r => r.Id == runId);
            if (run == null)
            {
                return new FolderSyncUndoResult(0, new[] { "That sync is not in the list any more." });
            }

            if (run.UndoneUtc != null)
            {
                return new FolderSyncUndoResult(0, Array.Empty<string>());
            }

            foreach (var step in run.Done.Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (UndoOne(run, step) is { } problem)
                {
                    problems.Add($"{step.RelativePath}: {problem}");
                }
                else
                {
                    undone++;
                }
            }

            // Folders the sync made are removed again while empty (deepest first).
            foreach (var folder in run.CreatedFolders.OrderByDescending(f => f.Length))
            {
                try
                {
                    if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                    {
                        Directory.Delete(folder);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // left in place
                }
            }

            // Undone when nothing is left to undo; a step that stayed can be tried again.
            if (problems.Count == 0)
            {
                Update(run with { UndoneUtc = _clock() });
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return new FolderSyncUndoResult(undone, problems);
    }

    private static bool Inside(string folder, string maybeParent) =>
        folder.StartsWith(maybeParent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    private static bool Within(string root, string path) => Inside(Path.GetFullPath(path), root);

    /// <summary>One step, checked again just before: a copy only where nothing is yet, a replace only of a file that is
    /// still there (it goes to the Recycle Bin first).</summary>
    private (FolderSyncDone? Done, string? Problem)? Do(FolderSyncStep step, string source, string target, List<string> created)
    {
        try
        {
            var from = new FileInfo(source);
            if (!from.Exists)
            {
                return (null, "the left file is gone");
            }

            string? recycledAs = null;
            if (step.Kind == FolderSyncStepKind.Copy)
            {
                if (File.Exists(target) || Directory.Exists(target))
                {
                    return (null, "something of that name is on the right now; left alone");
                }

                var dir = Path.GetDirectoryName(target)!;
                var missing = new List<string>();
                for (var d = dir; !Directory.Exists(d); d = Path.GetDirectoryName(d)!)
                {
                    missing.Add(d);
                }

                Directory.CreateDirectory(dir);
                created.AddRange(missing);
            }
            else
            {
                if (!File.Exists(target))
                {
                    return (null, "the right file is gone; nothing was replaced");
                }

                var (error, record) = Recycler.Recycle(target);
                if (error != null)
                {
                    return (null, $"the right file could not be sent to the Recycle Bin ({error}); left as it was");
                }

                recycledAs = record;
            }

            try
            {
                File.Copy(source, target, overwrite: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (step.Kind == FolderSyncStepKind.Replace && Recycler.Restore(recycledAs, target) is { } restore)
                {
                    return (null, $"copy failed ({ex.Message}) and the old file is still in the Recycle Bin: {restore}");
                }

                return (null, $"copy failed: {ex.Message}");
            }

            var written = new FileInfo(target);
            return (new FolderSyncDone(step.RelativePath, step.Kind, written.Length, written.LastWriteTimeUtc, recycledAs), null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, ex.Message);
        }
    }

    private string? UndoOne(FolderSyncRun run, FolderSyncDone step)
    {
        var target = Path.Combine(run.Right, step.RelativePath);
        var now = new FileInfo(target);
        if (now.Exists)
        {
            if (now.Length != step.Size || now.LastWriteTimeUtc != step.WrittenUtc)
            {
                return "it changed since the sync, so it was kept";
            }

            var (error, _) = Recycler.Recycle(target);
            if (error != null)
            {
                return $"it could not be sent to the Recycle Bin: {error}";
            }
        }

        return step.Kind == FolderSyncStepKind.Replace ? Recycler.Restore(step.RecycledAs, target) : null;
    }

    private void Add(FolderSyncRun run)
    {
        var runs = Loaded();
        lock (_gate)
        {
            runs.Add(run);
            if (runs.Count > MaxRuns)
            {
                runs.RemoveRange(0, runs.Count - MaxRuns);
            }
        }

        Save();
    }

    private void Update(FolderSyncRun run)
    {
        var runs = Loaded();
        lock (_gate)
        {
            var at = runs.FindIndex(r => r.Id == run.Id);
            if (at >= 0)
            {
                runs[at] = run;
            }
        }

        Save();
    }

    private List<FolderSyncRun> Loaded()
    {
        lock (_gate)
        {
            if (_runs != null)
            {
                return _runs;
            }
        }

        List<FolderSyncRun>? loaded = null;
        try
        {
            loaded = SettingsFile.Load(_stateFile, text => JsonSerializer.Deserialize<List<FolderSyncRun>>(text, Json), _log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Folder sync: the list of syncs was not read ({ex.Message})");
        }

        lock (_gate)
        {
            return _runs ??= loaded ?? new List<FolderSyncRun>();
        }
    }

    private void Save()
    {
        string text;
        lock (_gate)
        {
            text = JsonSerializer.Serialize(_runs ?? new List<FolderSyncRun>(), Json);
        }

        try
        {
            SettingsFile.Save(_stateFile, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Folder sync: the list of syncs was not saved: {ex.Message}");
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            _log?.Log(LogLevel.Warning, $"Folder sync: a listener failed: {ex.Message}");
        }
    }
}
