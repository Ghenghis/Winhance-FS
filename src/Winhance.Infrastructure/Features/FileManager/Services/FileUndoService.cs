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

    /// <summary>Test hook: runs after a copied file was found unchanged, right before it is recycled.</summary>
    internal static Action<string>? BeforeFileRecycleForTests { get; set; }

    /// <summary>Test hook: runs after a copied folder was found unchanged, right before it is recycled.</summary>
    internal static Action<string>? BeforeFolderRecycleForTests { get; set; }

    /// <summary>Replaces the Recycle Bin for tests; null uses the real one.</summary>
    internal Func<string, RecycleOutcome>? Recycle { get; set; }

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
    public Task<UndoResult?> UndoAsync(CancellationToken cancellationToken = default) =>
        ReverseAsync(
            () =>
            {
                if (_entries.Count == 0)
                {
                    return null;
                }

                var last = _entries[^1];
                _entries.RemoveAt(_entries.Count - 1);
                return last;
            },
            cancellationToken);

    /// <inheritdoc />
    public Task<UndoResult?> UndoEntryAsync(UndoEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return ReverseAsync(
            () =>
            {
                var index = _entries.FindLastIndex(e => ReferenceEquals(e, entry));
                if (index < 0)
                {
                    return null;
                }

                _entries.RemoveAt(index);
                return entry;
            },
            cancellationToken);
    }

    /// <summary>Takes an entry out of the history (under the lock) and reverses its steps, newest first.</summary>
    private async Task<UndoResult?> ReverseAsync(Func<UndoEntry?> take, CancellationToken cancellationToken)
    {
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            UndoEntry? entry;
            lock (_lock)
            {
                entry = take();
            }

            if (entry == null)
            {
                return null;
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
                        problem = await Task.Run(
                            () => step.Kind switch
                            {
                                UndoStepKind.MoveBack => MoveBack(step),
                                UndoStepKind.RecreateFolder => Recreate(step),
                                _ => RemoveCreated(step),
                            },
                            cancellationToken).ConfigureAwait(false);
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
        if (step.Contents != null)
        {
            return RemoveCopiedFolder(step);
        }

        // Folder steps (new folders, folders a move created) are OnlyIfEmpty; every other step is for a file. The path
        // taken comes from the recorded kind, never from what is on disk now, and the recycle itself checks again
        // (through its handle) that the item is still of that kind and state; an item of the other kind is kept.
        var isFolderStep = step.OnlyIfEmpty;
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return null; // already gone
        }

        if (isFolderStep ? File.Exists(path) : Directory.Exists(path))
        {
            return $"\"{name}\" is now a {(isFolderStep ? "file" : "folder")}, not the {(isFolderStep ? "folder" : "file")} that was created, so it was kept.";
        }

        RecycleCheck check;
        if (isFolderStep)
        {
            if (Directory.EnumerateFileSystemEntries(path).Any())
            {
                return $"\"{name}\" is no longer empty, so it was kept.";
            }

            // Checked again after the move into the Recycle Bin: still a folder, and still empty.
            BeforeFolderRecycleForTests?.Invoke(path);
            check = new RecycleCheck(null, null) { Contents = moved => Directory.Exists(moved) && !Directory.EnumerateFileSystemEntries(moved).Any() };
        }
        else
        {
            if (step.Fingerprint == null)
            {
                return $"\"{name}\" could not be verified as the file that was copied, so it was kept.";
            }

            if (!Unchanged(path, step))
            {
                return $"\"{name}\" was changed after it was copied, so it was kept.";
            }

            // Checked again through the handle that moves it into the Recycle Bin: the fingerprint names this file
            // (volume and file ID included), so a folder or another file put there meanwhile never matches.
            BeforeFileRecycleForTests?.Invoke(path);
            check = new RecycleCheck(null, step.Fingerprint) { Contents = moved => File.Exists(moved) };
        }

        var error = RecycleBin.Send(path, check, Recycle).Error;
        return error == RecycleBin.ChangedMessage ? $"\"{name}\" changed meanwhile, so it was kept."
            : error == null ? null
            : $"\"{name}\" could not be sent to the Recycle Bin: {error}";
    }

    private static string? Recreate(UndoStep step)
    {
        if (File.Exists(step.Path))
        {
            return $"A file named \"{Path.GetFileName(step.Path)}\" is in {Path.GetDirectoryName(step.Path)} again; the folder was not recreated.";
        }

        Directory.CreateDirectory(step.Path);
        return null;
    }

    /// <summary>
    /// A created file is still exactly as created, by the fingerprint taken when it was written. Without one there is
    /// no evidence of its content, so it counts as changed and is kept.
    /// </summary>
    /// <remarks>
    /// For a copy (<see cref="UndoStep.OriginalPath"/> set) it must also hold the same data as what was copied, so
    /// removing it never loses anything; that also catches an edit made right after the copy, before its fingerprint
    /// was taken. When the original is gone or different, the copy is kept.
    /// </remarks>
    private static bool Unchanged(string path, UndoStep step) => Unchanged(path, step.Fingerprint, step.OriginalPath);

    private static bool Unchanged(string path, string? fingerprint, string? copiedFrom) =>
        fingerprint != null &&
        string.Equals(SafeDirectoryCopy.Fingerprint(path), fingerprint, StringComparison.Ordinal) &&
        (copiedFrom == null || SafeDirectoryCopy.SameContent(path, copiedFrom));

    /// <summary>
    /// Undoes a folder copy: removes exactly what the copy created and nothing else. A folder counts only while it is
    /// the folder the copy created (its identity), a file only while unchanged and holding the same data as the file
    /// it was copied from. When the whole folder is the copy's own and holds only such items, it goes to the Recycle
    /// Bin as one item (checked again where it lands); otherwise each such file goes there, then the copy's folders
    /// left empty, and everything else is kept.
    /// </summary>
    private string? RemoveCopiedFolder(UndoStep step)
    {
        var root = step.Path;
        var name = Path.GetFileName(root.TrimEnd(Path.DirectorySeparatorChar));
        if (!Directory.Exists(root))
        {
            return null; // already gone
        }

        var contents = step.Contents!;
        var source = step.OriginalPath;
        if (contents.Any(c => c.IsDirectory && c.RelativePath.Length == 0) && HoldsExactly(root, contents, source))
        {
            // Checked again where the folder lands, after the move: anything added meanwhile sends it back, and the
            // copy is then removed item by item below.
            BeforeFolderRecycleForTests?.Invoke(root);
            var check = new RecycleCheck(null, null) { Contents = moved => HoldsExactly(moved, contents, source) };
            var error = RecycleBin.Send(root, check, Recycle).Error;
            if (error != RecycleBin.ChangedMessage)
            {
                return error == null ? null : $"\"{name}\" could not be sent to the Recycle Bin: {error}";
            }
        }

        var kept = 0;
        var problems = new List<string>();
        foreach (var file in contents.Where(c => !c.IsDirectory))
        {
            var path = Path.Combine(root, file.RelativePath);
            if (!File.Exists(path))
            {
                continue;
            }

            if (!Unchanged(path, file.Fingerprint, source == null ? null : Path.Combine(source, file.RelativePath)))
            {
                kept++;
                continue;
            }

            var error = RecycleBin.Send(path, new RecycleCheck(null, file.Fingerprint), Recycle).Error;
            if (error != null)
            {
                kept++;
                problems.Add(error);
            }
        }

        // Deepest first; a folder is only removed when it is the copy's own and empty (it has no data, so it is
        // simply deleted).
        foreach (var folder in contents.Where(c => c.IsDirectory).OrderByDescending(c => c.RelativePath.Length))
        {
            var path = folder.RelativePath.Length == 0 ? root : Path.Combine(root, folder.RelativePath);
            if (!Directory.Exists(path))
            {
                continue;
            }

            if (folder.Fingerprint == null || SafeDirectoryCopy.FolderId(path) != folder.Fingerprint ||
                Directory.EnumerateFileSystemEntries(path).Any())
            {
                kept++;
                continue;
            }

            try
            {
                Directory.Delete(path, recursive: false);
            }
            catch (IOException)
            {
                kept++; // something appeared in it meanwhile
            }
        }

        if (kept == 0)
        {
            return null;
        }

        var detail = problems.Count > 0 ? $" ({problems[0]})" : string.Empty;
        return $"Part of the copy \"{name}\" was kept: it was changed, could not be verified, or holds items added after the copy{detail}.";
    }

    /// <summary>
    /// The folder holds exactly the copied items: the copy's own folders (by identity) and its unchanged files with
    /// the same data as their originals; nothing added, removed or replaced.
    /// </summary>
    private static bool HoldsExactly(string root, IReadOnlyList<CreatedItem> contents, string? source)
    {
        var rootItem = contents.FirstOrDefault(c => c.IsDirectory && c.RelativePath.Length == 0);
        if (rootItem?.Fingerprint == null || SafeDirectoryCopy.FolderId(root) != rootItem.Fingerprint)
        {
            return false;
        }

        var expected = contents.Where(c => c.RelativePath.Length > 0)
            .ToDictionary(c => c.RelativePath, StringComparer.OrdinalIgnoreCase);
        var seen = 0;
        var pending = new Stack<string>();
        pending.Push(root);
        var options = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false };
        try
        {
            while (pending.Count > 0)
            {
                foreach (var entry in new DirectoryInfo(pending.Pop()).EnumerateFileSystemInfos("*", options))
                {
                    var relative = Path.GetRelativePath(root, entry.FullName);
                    var isDirectory = entry is DirectoryInfo;
                    if (!expected.TryGetValue(relative, out var item) || item.IsDirectory != isDirectory ||
                        entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        return false; // added since (or replaced by a link)
                    }

                    if (isDirectory)
                    {
                        if (item.Fingerprint == null || SafeDirectoryCopy.FolderId(entry.FullName) != item.Fingerprint)
                        {
                            return false; // not the folder the copy created
                        }

                        pending.Push(entry.FullName);
                    }
                    else if (!Unchanged(entry.FullName, item.Fingerprint, source == null ? null : Path.Combine(source, relative)))
                    {
                        return false; // changed, unverified, or no longer the same as its original
                    }

                    seen++;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return seen == expected.Count;
    }

    private async Task<string?> RestoreAsync(UndoStep step, IReadOnlyList<RecycleBinItem> recycled, CancellationToken ct)
    {
        var original = step.OriginalPath ?? step.Path;
        var name = Path.GetFileName(original);
        if (_recycleBin == null)
        {
            return $"\"{name}\" is in the Recycle Bin; restore it from there.";
        }

        if (step.RecycledAs == null)
        {
            // The record was not identified when recycling. Any item with the same name could be another version
            // (the intended one may be gone), so undo does not guess.
            return $"\"{name}\" is in the Recycle Bin, but Undo cannot tell which item it is; restore it from there.";
        }

        // Exactly the Recycle Bin record this operation created; never another version with the same name.
        var item = recycled.FirstOrDefault(i => string.Equals(Path.GetFullPath(i.InfoPath), Path.GetFullPath(step.RecycledAs), StringComparison.OrdinalIgnoreCase));
        if (item == null)
        {
            return $"\"{name}\" is no longer in the Recycle Bin.";
        }

        var restored = await _recycleBin.RestoreFromRecycleBinAsync(item, null, ct).ConfigureAwait(false);
        return restored.Success ? null : $"\"{name}\" could not be restored: {restored.Error}";
    }
}
