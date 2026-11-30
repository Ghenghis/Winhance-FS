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
/// The File Browser's undo history (see <see cref="IFileUndoService"/>). Kept in memory for the session, newest
/// last, at most <see cref="MaxEntries"/> operations. Steps are reversed newest first, and each is checked before it
/// runs, so undo never overwrites, never deletes permanently, and keeps anything that changed since.
/// </summary>
public sealed class FileUndoService : IFileUndoService
{
    /// <summary>How many operations the history keeps.</summary>
    public const int MaxEntries = 50;

    /// <summary>Recycle Bin times and the clock can differ slightly; matches allow this much earlier.</summary>
    private static readonly TimeSpan RecycleTolerance = TimeSpan.FromSeconds(2);

    private readonly object _lock = new();
    private readonly List<UndoEntry> _entries = new();
    private readonly IForensicsService? _recycleBin;
    private readonly ILogService? _log;
    private readonly SemaphoreSlim _running = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="FileUndoService"/> class.</summary>
    /// <param name="recycleBin">Lists and restores Recycle Bin items (needed to undo a delete).</param>
    /// <param name="log">Optional log.</param>
    public FileUndoService(IForensicsService? recycleBin = null, ILogService? log = null)
    {
        _recycleBin = recycleBin;
        _log = log;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public bool CanUndo
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count > 0;
            }
        }
    }

    /// <inheritdoc />
    public string? NextDescription
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count > 0 ? _entries[^1].Description : null;
            }
        }
    }

    /// <summary>Sends one item to the Recycle Bin (replaced for tests).</summary>
    internal Func<string, string?> Recycle { get; set; } = RecycleBin.Send;

    /// <inheritdoc />
    public void Record(UndoEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Steps.Count == 0)
        {
            return;
        }

        lock (_lock)
        {
            _entries.Add(entry);
            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveAt(0);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc />
    public async Task<UndoResult?> UndoAsync(CancellationToken cancellationToken = default)
    {
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UndoEntry entry;
            lock (_lock)
            {
                if (_entries.Count == 0)
                {
                    return null;
                }

                entry = _entries[^1];
                _entries.RemoveAt(_entries.Count - 1);
            }

            Changed?.Invoke(this, EventArgs.Empty);
            var problems = new List<string>();
            var undone = 0;
            IReadOnlyList<RecycleBinItem>? recycled = null;
            foreach (var step in entry.Steps.Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    string? problem;
                    if (step.Kind == UndoStepKind.RestoreRecycled)
                    {
                        recycled ??= _recycleBin == null ? Array.Empty<RecycleBinItem>() : await _recycleBin.ListRecycleBinAsync(cancellationToken).ConfigureAwait(false);
                        problem = await RestoreAsync(step, recycled, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        problem = await Task.Run(() => step.Kind == UndoStepKind.MoveBack ? MoveBack(step) : RemoveCreated(step), cancellationToken).ConfigureAwait(false);
                    }

                    if (problem == null)
                    {
                        undone++;
                    }
                    else
                    {
                        problems.Add(problem);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    problems.Add($"{Path.GetFileName(step.Path)}: {ex.Message}");
                }
            }

            _log?.Log(LogLevel.Info, $"Undo \"{entry.Description}\": {undone} step(s) undone, {problems.Count} kept");
            return new UndoResult(entry.Description, undone, problems);
        }
        finally
        {
            _running.Release();
        }
    }

    private static string? MoveBack(UndoStep step)
    {
        var current = step.Path;
        var original = step.OriginalPath ?? throw new ArgumentException("A move step needs its original path.");
        var name = Path.GetFileName(current);
        var isDirectory = Directory.Exists(current);
        if (!isDirectory && !File.Exists(current))
        {
            return $"\"{name}\" is no longer in {Path.GetDirectoryName(current)}; nothing was moved back.";
        }

        // A rename that only changed letter case: the old name "exists" because it is this same item.
        var caseOnly = string.Equals(Path.GetFullPath(current), Path.GetFullPath(original), StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(original) || Directory.Exists(original)))
        {
            return $"Something named \"{Path.GetFileName(original)}\" is in {Path.GetDirectoryName(original)} again; \"{name}\" was left in {Path.GetDirectoryName(current)}.";
        }

        var parent = Path.GetDirectoryName(original);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (!isDirectory)
        {
            File.Move(current, original, overwrite: false);
        }
        else if (string.Equals(Path.GetPathRoot(current), Path.GetPathRoot(original), StringComparison.OrdinalIgnoreCase))
        {
            Directory.Move(current, original);
        }
        else
        {
            SafeDirectoryCopy.MoveAcrossVolumes(current, original);
        }

        return null;
    }

    private string? RemoveCreated(UndoStep step)
    {
        var path = step.Path;
        var name = Path.GetFileName(path);
        if (Directory.Exists(path))
        {
            if (step.OnlyIfEmpty && Directory.EnumerateFileSystemEntries(path).Any())
            {
                return $"\"{name}\" is no longer empty, so it was kept.";
            }
        }
        else if (File.Exists(path))
        {
            var info = new FileInfo(path);
            if ((step.Size is { } size && info.Length != size) ||
                (step.LastWriteUtc is { } written && Math.Abs((info.LastWriteTimeUtc - written).TotalSeconds) > 2))
            {
                return $"\"{name}\" was changed after it was copied, so it was kept.";
            }
        }
        else
        {
            return null; // already gone
        }

        var error = Recycle(path);
        return error == null ? null : $"\"{name}\" could not be sent to the Recycle Bin: {error}";
    }

    private async Task<string?> RestoreAsync(UndoStep step, IReadOnlyList<RecycleBinItem> recycled, CancellationToken ct)
    {
        var original = step.OriginalPath ?? step.Path;
        var name = Path.GetFileName(original);
        if (_recycleBin == null)
        {
            return $"\"{name}\" is in the Recycle Bin; restore it from there.";
        }

        // The item this operation recycled: same original path, recycled at or after the recorded time, earliest
        // first (anything recycled later under the same name, e.g. by this undo, is not it).
        var since = (step.AtUtc ?? DateTime.MinValue) - RecycleTolerance;
        var candidates = recycled
            .Where(i => string.Equals(Path.GetFullPath(i.OriginalPath), Path.GetFullPath(original), StringComparison.OrdinalIgnoreCase)
                        && i.Deleted.ToUniversalTime() >= since)
            .OrderBy(i => step.Size is { } size && !i.IsFolder && i.Size != size ? 1 : 0)
            .ThenBy(i => i.Deleted)
            .ToList();
        if (candidates.Count == 0)
        {
            return $"\"{name}\" is no longer in the Recycle Bin.";
        }

        var restored = await _recycleBin.RestoreFromRecycleBinAsync(candidates[0], null, ct).ConfigureAwait(false);
        return restored.Success ? null : $"\"{name}\" could not be restored: {restored.Error}";
    }
}
