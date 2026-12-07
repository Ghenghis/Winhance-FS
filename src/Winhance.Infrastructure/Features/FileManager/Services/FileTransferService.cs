using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// The File Browser's copy / move / recycle engine (see <see cref="IFileTransferService"/>). Files are copied with
/// <c>CopyFileEx</c> and moved with <c>MoveFileWithProgress</c> (fast, keeps attributes and times, reports progress,
/// can be paused and cancelled inside a file, and removes a partial copy itself when cancelled). Folders go through
/// <see cref="SafeDirectoryCopy"/>, which never follows links and verifies a move to another drive before removing
/// the original.
/// </summary>
public sealed class FileTransferService : IFileTransferService
{
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);

    private readonly ILogService? _log;

    /// <summary>Initializes a new instance of the <see cref="FileTransferService"/> class.</summary>
    public FileTransferService(ILogService? log = null)
    {
        _log = log;
    }

    /// <summary>
    /// Replaces the Recycle Bin for tests (so they do not fill the real one); null uses the real Recycle Bin.
    /// </summary>
    internal Func<string, RecycleOutcome>? Recycle { get; set; }

    /// <summary>Test hook: runs right after the existing file's identity was read for a conflict prompt.</summary>
    internal static Action<string>? AfterConflictIdentityForTests { get; set; }

    /// <summary>Test hook: runs after Replace was confirmed for a file, right before it is sent to the Recycle Bin.</summary>
    internal static Action<string>? BeforeReplaceRecycleForTests { get; set; }

    /// <inheritdoc />
    public Task<TransferResult> TransferAsync(
        TransferRequest request,
        Func<TransferConflict, Task<ConflictChoice>> resolveConflict,
        IProgress<TransferProgress>? progress = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(resolveConflict);
        return Task.Run(() => RunAsync(request, resolveConflict, progress, pause, cancellationToken), CancellationToken.None);
    }

    /// <inheritdoc />
    public Task<RecycleResult> RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return Task.Run(
            () =>
            {
                var recycled = new List<string>();
                var errors = new List<string>();
                var steps = new List<UndoStep>();
                foreach (var raw in paths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = Path.GetFullPath(raw);
                    long? size = File.Exists(path) ? new FileInfo(path).Length : null;
                    var at = DateTime.UtcNow;
                    var outcome = RecycleBin.Send(path, null, Recycle);
                    if (outcome.Error != null)
                    {
                        errors.Add($"{Path.GetFileName(path)}: {outcome.Error}");
                        continue;
                    }

                    recycled.Add(path);
                    steps.Add(new UndoStep(UndoStepKind.RestoreRecycled, path, path, Size: size, AtUtc: at, RecycledAs: outcome.RecycledAs));
                }

                var undo = steps.Count == 0 ? null : new UndoEntry($"Delete {Describe(recycled)}", steps);
                return new RecycleResult(recycled, errors, undo);
            },
            CancellationToken.None);
    }

    /// <summary>"name" for one item, "N items" otherwise.</summary>
    public static string Describe(IReadOnlyCollection<string> paths) =>
        paths.Count == 1 ? $"\"{Path.GetFileName(paths.First().TrimEnd('\\'))}\"" : $"{paths.Count} items";

    /// <summary>The first free name of the form "name (n).ext" next to <paramref name="path"/>.</summary>
    internal static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path))
        {
            return path;
        }

        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var isDirectory = Directory.Exists(path);
        var name = isDirectory ? Path.GetFileName(path) : Path.GetFileNameWithoutExtension(path);
        var ext = isDirectory ? string.Empty : Path.GetExtension(path);
        for (var n = 1; ; n++)
        {
            var candidate = Path.Combine(dir, $"{name} ({n}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
            {
                return candidate;
            }
        }
    }

    private static string Normalize(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);

    private static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string path, string folder) =>
        Normalize(path).StartsWith(Normalize(folder) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static bool SameVolume(string a, string b) =>
        string.Equals(Path.GetPathRoot(Path.GetFullPath(a)), Path.GetPathRoot(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>Total size of a folder tree, not following links, skipping what cannot be read.</summary>
    /// <summary>Test hook: folder moves on one drive take the other-drive path (copy, verify, remove).</summary>
    internal static bool FolderMovesAcrossDrivesForTests { get; set; }

    /// <summary>Test hook: runs as each folder is measured for the progress total.</summary>
    internal static Action<string>? WhileMeasuringForTests { get; set; }

    private static long MeasureFolder(DirectoryInfo dir, CancellationToken ct)
    {
        WhileMeasuringForTests?.Invoke(dir.FullName);
        long bytes = 0;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, RecurseSubdirectories = false };
        try
        {
            foreach (var file in dir.EnumerateFiles("*", options))
            {
                bytes += file.Length;
            }

            foreach (var sub in dir.EnumerateDirectories("*", options))
            {
                ct.ThrowIfCancellationRequested();
                bytes += MeasureFolder(sub, ct);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only for the progress total; the copy itself reports unreadable folders.
        }

        return bytes;
    }

    /// <summary>
    /// Undo for a file this transfer copied from <paramref name="source"/>: removed only while it still has the
    /// fingerprint taken after it was written and still holds the same content as the source. Without a fingerprint
    /// (it could not be verified as this copy's) the step only reports that the file was kept.
    /// </summary>
    private static void AddCreatedFile(List<UndoStep> steps, string path, string? fingerprint, string source) =>
        steps.Add(new UndoStep(UndoStepKind.RemoveCreated, path, OriginalPath: source, Fingerprint: fingerprint));

    private async Task<TransferResult> RunAsync(
        TransferRequest request,
        Func<TransferConflict, Task<ConflictChoice>> resolveConflict,
        IProgress<TransferProgress>? progress,
        PauseGate? pause,
        CancellationToken ct)
    {
        var isMove = request.Kind == TransferKind.Move;
        var results = new List<TransferItemResult>();
        var steps = new List<UndoStep>();
        var skippedLinks = 0;
        var cancelled = false;
        var destination = Path.GetFullPath(request.Destination); // "C:\" stays a root ("C:" would mean C:'s current folder)
        var sources = request.Sources.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var meter = new Meter(sources.Count, progress, pause, ct);

        if (!Directory.Exists(destination))
        {
            results.AddRange(sources.Select(s => new TransferItemResult(s, null, TransferOutcome.Failed, $"The folder {destination} does not exist.")));
            return new TransferResult(request.Kind, results, 0, false, null);
        }

        // Totals first, so progress and time left are meaningful from the start.
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                sizes[source] = File.Exists(source) ? new FileInfo(source).Length : Directory.Exists(source) ? MeasureFolder(new DirectoryInfo(source), ct) : 0;
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled while measuring a large folder: nothing was transferred.
            results.AddRange(sources.Select(s => new TransferItemResult(s, null, TransferOutcome.Skipped, null)));
            return new TransferResult(request.Kind, results, 0, true, null);
        }

        // A destination reached through a junction or link can lie inside a source even when its path does not.
        var destinationResolved = SafeDirectoryCopy.TryRealPath(destination, out var realDestination);

        meter.BytesTotal = sizes.Values.Sum();
        meter.Report(string.Empty, force: true);

        for (var index = 0; index < sources.Count; index++)
        {
            var source = sources[index];
            var name = Path.GetFileName(source);
            var itemStart = meter.BytesDone;
            var replaced = false;
            try
            {
                await meter.WaitWhilePausedAsync().ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                var isDirectory = Directory.Exists(source);
                if (!isDirectory && !File.Exists(source))
                {
                    results.Add(new TransferItemResult(source, null, TransferOutcome.Failed, $"{name} no longer exists."));
                    meter.ItemDone(name);
                    continue;
                }

                var parent = Path.GetDirectoryName(source) ?? string.Empty;
                if (isDirectory && !destinationResolved)
                {
                    results.Add(new TransferItemResult(source, null, TransferOutcome.Failed, $"Windows could not tell where {destination} really is (a link on the way could not be followed), so \"{name}\" was not {(isMove ? "moved" : "copied")} there."));
                    meter.ItemDone(name);
                    continue;
                }

                if (isDirectory && IsSameOrInside(destination, source, realDestination))
                {
                    results.Add(new TransferItemResult(source, null, TransferOutcome.Failed, $"\"{name}\" cannot be {(isMove ? "moved" : "copied")} into itself."));
                    meter.ItemDone(name);
                    continue;
                }

                if (isMove && SamePath(parent, destination))
                {
                    results.Add(new TransferItemResult(source, source, TransferOutcome.Skipped, null)); // already there
                    meter.ItemDone(name);
                    continue;
                }

                var target = Path.Combine(destination, name);
                if (File.Exists(target) || Directory.Exists(target))
                {
                    var (choice, shown) = !isMove && SamePath(parent, destination)
                        ? (ConflictChoice.KeepBoth, null) // copy into its own folder: "name (1)", like Explorer
                        : await AskAsync(source, target, isDirectory, resolveConflict).ConfigureAwait(false);
                    if (choice == ConflictChoice.Cancel)
                    {
                        cancelled = true;
                        results.Add(new TransferItemResult(source, null, TransferOutcome.Skipped, null));
                        results.AddRange(sources.Skip(index + 1).Select(s => new TransferItemResult(s, null, TransferOutcome.Skipped, null)));
                        break;
                    }

                    if (choice == ConflictChoice.Skip)
                    {
                        results.Add(new TransferItemResult(source, null, TransferOutcome.Skipped, null));
                        meter.AddBytes(sizes[source]);
                        meter.ItemDone(name);
                        continue;
                    }

                    var replaceFile = choice == ConflictChoice.Replace && !isDirectory && File.Exists(target);
                    if (replaceFile)
                    {
                        // Never overwrite in place: the old file goes to the Recycle Bin (Undo brings it back).
                        long oldSize = new FileInfo(target).Length;
                        var at = DateTime.UtcNow;
                        BeforeReplaceRecycleForTests?.Invoke(target);

                        // Only the file the user was shown: the check runs through the handle that then moves it
                        // into the Recycle Bin, so a file swapped in meanwhile is never the one recycled.
                        var outcome = shown == null
                            ? new RecycleOutcome("it could not be checked", null)
                            : RecycleBin.Send(target, new RecycleCheck(shown.Value, null), Recycle);
                        if (outcome.Error != null)
                        {
                            results.Add(new TransferItemResult(source, null, TransferOutcome.Failed, $"The existing \"{name}\" could not be sent to the Recycle Bin: {outcome.Error}"));
                            meter.ItemDone(name);
                            continue;
                        }

                        steps.Add(new UndoStep(UndoStepKind.RestoreRecycled, target, target, Size: oldSize, AtUtc: at, RecycledAs: outcome.RecycledAs));
                        replaced = true;
                    }
                    else
                    {
                        target = UniquePath(target);
                    }
                }

                var file = isDirectory ? default : TransferFile(source, target, isMove, meter, ct);
                if (isDirectory)
                {
                    skippedLinks += TransferFolder(source, target, isMove, meter, steps, ct);
                }
                else if (file.Moved)
                {
                    if (isMove)
                    {
                        steps.Add(new UndoStep(UndoStepKind.MoveBack, target, source));
                    }
                    else
                    {
                        AddCreatedFile(steps, target, file.Fingerprint, source);
                    }
                }
                else
                {
                    // Windows copied the file to the other drive but could not remove the original (in use, or no
                    // permission): this is a copy, and Undo removes the copy (only while it is the file written).
                    AddCreatedFile(steps, target, file.Fingerprint, source);
                    meter.BytesDone = itemStart + sizes[source];
                    results.Add(new TransferItemResult(source, target, TransferOutcome.Failed, $"\"{name}\" was copied to {destination}, but the original could not be removed and is still in {parent}."));
                    meter.ItemDone(name);
                    continue;
                }

                meter.BytesDone = itemStart + sizes[source];
                results.Add(new TransferItemResult(source, target, TransferOutcome.Done, null));
                meter.ItemDone(name);
            }
            catch (OperationCanceledException)
            {
                cancelled = true;
                results.Add(new TransferItemResult(source, null, TransferOutcome.Skipped, null));
                results.AddRange(sources.Skip(index + 1).Select(s => new TransferItemResult(s, null, TransferOutcome.Skipped, null)));
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _log?.Log(LogLevel.Warning, $"{request.Kind} of {source} to {destination} failed: {ex.Message}");
                var message = replaced
                    ? $"{ex.Message} The file it was replacing is in the Recycle Bin (Undo puts it back)."
                    : ex.Message;
                results.Add(new TransferItemResult(source, null, TransferOutcome.Failed, message));
                meter.BytesDone = itemStart + sizes[source];
                meter.ItemDone(name);
            }
        }

        meter.Report(string.Empty, force: true);
        var done = results.Where(r => r.Outcome == TransferOutcome.Done).Select(r => r.Source).ToList();
        var description = $"{(isMove ? "Move" : "Copy")} {Describe(done)} to {destination}";
        var undo = steps.Count == 0 ? null : new UndoEntry(description, steps);
        _log?.Log(LogLevel.Info, $"{description}: {done.Count} done, {results.Count(r => r.Outcome == TransferOutcome.Failed)} failed{(cancelled ? ", cancelled" : string.Empty)}");
        return new TransferResult(request.Kind, results, skippedLinks, cancelled, undo);
    }

    private static bool IsSameOrInside(string destination, string folder, string realDestination)
    {
        if (SamePath(folder, destination) || IsInside(destination, folder))
        {
            return true;
        }

        // A folder whose real path cannot be found counts as containing the destination: never copy into it blindly.
        return !SafeDirectoryCopy.TryRealPath(folder, out var realFolder) ||
               SamePath(realFolder, realDestination) || IsInside(realDestination, realFolder);
    }

    /// <summary>
    /// Asks how to resolve a name conflict. A Replace only stands while the existing file is still the one the user
    /// was shown (same file, size and time); if another program changed or swapped it meanwhile, the user is asked
    /// again about the file that is there now.
    /// </summary>
    private static async Task<(ConflictChoice Choice, SafeDirectoryCopy.FileIdentity? Shown)> AskAsync(
        string source,
        string target,
        bool isDirectory,
        Func<TransferConflict, Task<ConflictChoice>> resolveConflict)
    {
        for (var attempt = 0; ; attempt++)
        {
            // What the prompt shows (file or folder, size, time) comes from the same read as the identity Replace
            // is bound to.
            var known = SafeDirectoryCopy.TryIdentify(target, out var shown, out var shownIsFolder);
            AfterConflictIdentityForTests?.Invoke(target);
            var conflict = Conflict(source, target, isDirectory, known ? shown : null, known ? shownIsFolder : Directory.Exists(target));
            var choice = await resolveConflict(conflict).ConfigureAwait(false);
            if (choice == ConflictChoice.Replace && (!conflict.CanReplace || !known))
            {
                // Only a file shown as a file can be replaced; any other Replace (from a resolver that offers it
                // anyway) leaves the item where it is.
                return (ConflictChoice.Skip, null);
            }

            if (choice != ConflictChoice.Replace || !File.Exists(target))
            {
                return (choice, known ? shown : null);
            }

            if (known && SafeDirectoryCopy.TryIdentify(target, out var now) && now == shown)
            {
                return (choice, shown);
            }

            if (attempt == 2)
            {
                throw new IOException($"\"{Path.GetFileName(target)}\" kept changing while you decided, so it was not replaced.");
            }
        }
    }

    private static TransferConflict Conflict(string source, string target, bool isDirectory, SafeDirectoryCopy.FileIdentity? existing, bool targetIsDirectory)
    {
        FileSystemInfo from = isDirectory ? new DirectoryInfo(source) : new FileInfo(source);
        long size = 0;
        DateTime modified;
        if (existing is { } shown && !targetIsDirectory)
        {
            size = shown.Size;
            modified = DateTime.FromFileTimeUtc(shown.LastWrite).ToLocalTime();
        }
        else
        {
            modified = targetIsDirectory ? Directory.GetLastWriteTime(target) : File.GetLastWriteTime(target);
        }

        return new TransferConflict(
            source,
            target,
            isDirectory || targetIsDirectory,
            from is FileInfo f ? f.Length : 0,
            from.LastWriteTime,
            size,
            modified);
    }

    /// <summary>Copies or moves one folder; returns how many links inside it were skipped (copies only).</summary>
    private static int TransferFolder(string source, string target, bool isMove, Meter meter, List<UndoStep> steps, CancellationToken ct)
    {
        void BytesCopied(long bytes)
        {
            meter.AddBytes(bytes);
            meter.Report(Path.GetFileName(source));
            meter.WaitWhilePaused(); // blocking: SafeDirectoryCopy runs synchronously; throws when cancelled
        }

        if (isMove && SameVolume(source, target) && !FolderMovesAcrossDrivesForTests)
        {
            Directory.Move(source, target);
            steps.Add(new UndoStep(UndoStepKind.MoveBack, target, source));
            return 0;
        }

        if (isMove)
        {
            // Copies, verifies and only then removes the original; on failure only what it created is removed.
            try
            {
                SafeDirectoryCopy.MoveAcrossVolumes(source, target, ct, BytesCopied);
            }
            catch (PartialMoveException partial)
            {
                // Some originals changed during the move and were kept. Undo moves back what was moved, removes the
                // copies of the kept originals (only while unchanged), then the folders it emptied. Steps run in
                // reverse, so folders are recorded first (parents first: undone children first).
                foreach (var folder in partial.CreatedFolders)
                {
                    steps.Add(new UndoStep(UndoStepKind.RemoveCreated, folder, OnlyIfEmpty: true));
                }

                // Original folders the move emptied and removed come back (deepest were removed first, so they are
                // recorded in that order and recreated parents first).
                steps.AddRange(partial.RemovedFolders.Select(f => new UndoStep(UndoStepKind.RecreateFolder, f)));

                // Recorded from what the move wrote, not read again now: a copy that is missing or was changed since
                // is kept by undo, and the moved files are always recorded.
                steps.AddRange(partial.CopiedOnly.Select(c => new UndoStep(
                    UndoStepKind.RemoveCreated,
                    c.Target,
                    Fingerprint: c.Fingerprint ?? "unknown")));
                steps.AddRange(partial.Moved.Select(m => new UndoStep(UndoStepKind.MoveBack, m.Target, m.Source)));
                throw;
            }

            steps.Add(new UndoStep(UndoStepKind.MoveBack, target, source));
            return 0;
        }

        // Undo removes exactly what this copy created, and only while unchanged; a folder that another program
        // created meanwhile, and anything added to the copy later, are kept.
        var contents = new List<CreatedItem>();
        void Created(string path, bool isDirectory, string? fingerprint)
        {
            var relative = Path.GetRelativePath(target, path);
            contents.Add(new CreatedItem(relative == "." ? string.Empty : relative, isDirectory, fingerprint));
        }

        try
        {
            return SafeDirectoryCopy.Copy(source, target, ct, BytesCopied, Created).SkippedLinks;
        }
        finally
        {
            // Also after a failure or cancel: whatever part was copied can be removed again with Undo.
            if (contents.Count > 0)
            {
                steps.Add(new UndoStep(UndoStepKind.RemoveCreated, target, OriginalPath: source, Contents: contents));
            }
        }
    }

    /// <summary>
    /// Copies or moves one file. Moved is false when a move to another drive copied the file but Windows could not
    /// remove the original (it is still there, unchanged). Fingerprint describes the new file as this transfer wrote
    /// it (null when it was replaced before it could be checked).
    /// </summary>
    private static (bool Moved, string? Fingerprint) TransferFile(string source, string target, bool isMove, Meter meter, CancellationToken ct)
    {
        var name = Path.GetFileName(source);
        void BytesCopied(long bytes)
        {
            meter.AddBytes(bytes);
            meter.Report(name);
            meter.WaitWhilePaused(); // throws when cancelled: the copy stops and Windows removes the partial file
        }

        // Not by drive letter: a folder can be a junction to another drive. After a real move nothing with the
        // original's identity is left at its path.
        SafeDirectoryCopy.FileIdentity original = default;
        var crossDrive = isMove && SafeDirectoryCopy.TryIdentify(source, out original);

        // Same drive: a rename. Another drive: Windows copies, then deletes the original only after a full copy.
        var fingerprint = SafeDirectoryCopy.CopyFileWithProgress(source, target, ct, BytesCopied, move: isMove);

        // MoveFileWithProgress succeeds when the copy worked even if the original could not be deleted.
        var kept = crossDrive && SafeDirectoryCopy.TryIdentify(source, out var still) &&
                   still.Volume == original.Volume && still.FileId == original.FileId;
        return (!kept, fingerprint);
    }

    /// <summary>Counts bytes and items, throttles progress reports and measures speed without the paused time.</summary>
    private sealed class Meter
    {
        private readonly int _itemsTotal;
        private readonly IProgress<TransferProgress>? _progress;
        private readonly PauseGate? _pause;
        private readonly CancellationToken _ct;
        private readonly Stopwatch _running = Stopwatch.StartNew();
        private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
        private long _bytesDone;
        private int _itemsDone;
        private string _current = string.Empty;

        public Meter(int itemsTotal, IProgress<TransferProgress>? progress, PauseGate? pause, CancellationToken ct)
        {
            _itemsTotal = itemsTotal;
            _progress = progress;
            _pause = pause;
            _ct = ct;
        }

        public long BytesTotal { get; set; }

        public long BytesDone
        {
            get => Interlocked.Read(ref _bytesDone);
            set => Interlocked.Exchange(ref _bytesDone, value);
        }

        public void AddBytes(long bytes) => Interlocked.Add(ref _bytesDone, bytes);

        public void ItemDone(string name)
        {
            _itemsDone++;
            Report(name, force: true);
        }

        public void Report(string current, bool force = false)
        {
            if (current.Length > 0)
            {
                _current = current;
            }

            if (_progress == null || (!force && _sinceReport.Elapsed < ReportInterval))
            {
                return;
            }

            _sinceReport.Restart();
            var seconds = _running.Elapsed.TotalSeconds;
            var done = BytesDone;
            _progress.Report(new TransferProgress(_itemsDone, _itemsTotal, done, Math.Max(BytesTotal, done), _current, seconds > 0.2 ? done / seconds : 0));
        }

        public async Task WaitWhilePausedAsync()
        {
            if (_pause is { IsPaused: true })
            {
                _running.Stop();
                Report(_current, force: true);
                try
                {
                    await _pause.WaitAsync(_ct).ConfigureAwait(false);
                }
                finally
                {
                    _running.Start();
                }
            }
        }

        public void WaitWhilePaused()
        {
            if (_pause is { IsPaused: true })
            {
                _running.Stop();
                Report(_current, force: true);
                try
                {
                    _pause.Wait(_ct);
                }
                finally
                {
                    _running.Start();
                }
            }

            _ct.ThrowIfCancellationRequested();
        }
    }
}

/// <summary>What an item must still be when it is sent to the Recycle Bin: the same file (and state), or this content.</summary>
/// <param name="Identity">Volume, file ID and, for files, size and last write time.</param>
/// <param name="Fingerprint">See <see cref="SafeDirectoryCopy.Fingerprint(string)"/>.</param>
internal sealed record RecycleCheck(SafeDirectoryCopy.FileIdentity? Identity, string? Fingerprint)
{
    /// <summary>
    /// Gets a check of a folder's contents. With the real Recycle Bin it runs on the folder after it was moved there
    /// (so nothing can be added between the check and the move); when it fails, the folder is moved back.
    /// </summary>
    public Func<string, bool>? Contents { get; init; }

    /// <summary>Checks through a handle opened with read-data access (files) or on a folder.</summary>
    public bool Matches(Microsoft.Win32.SafeHandles.SafeFileHandle handle, bool isDirectory) =>
        (Identity is not { } expected || (SafeDirectoryCopy.TryIdentity(handle, out var now) && now.Matches(expected, isDirectory))) &&
        (Fingerprint == null || string.Equals(SafeDirectoryCopy.Fingerprint(handle), Fingerprint, StringComparison.Ordinal));

    /// <summary>Checks by path (only for test Recycle Bins).</summary>
    public bool Matches(string path) =>
        (Identity is not { } expected || (SafeDirectoryCopy.TryIdentify(path, out var now) && now.Matches(expected, Directory.Exists(path)))) &&
        (Fingerprint == null || string.Equals(SafeDirectoryCopy.Fingerprint(path), Fingerprint, StringComparison.Ordinal));
}

/// <summary>What sending an item to the Recycle Bin did.</summary>
/// <param name="Error">Why it failed; null when it worked.</param>
/// <param name="RecycledAs">The Recycle Bin record (<c>$I</c> file) the item became, when it could be identified.</param>
internal readonly record struct RecycleOutcome(string? Error, string? RecycledAs)
{
    /// <summary>A failure (or, with null, a success whose record is not known).</summary>
    public static implicit operator RecycleOutcome(string? error) => new(error, null);
}

/// <summary>Sends items to the Recycle Bin through the shell, on an STA thread.</summary>
internal static class RecycleBin
{
    /// <summary>
    /// Recycles a file or folder and finds the Recycle Bin record it became: the one new record in the current
    /// user's Recycle Bin of that drive whose original path is this item (so Undo restores exactly this item, not
    /// another version recycled under the same name).
    /// </summary>
    public static RecycleOutcome Send(string path) => Send(path, null, null);

    /// <summary>
    /// Sends <paramref name="path"/> to the Recycle Bin. With <paramref name="check"/> only while it is still the
    /// item checked: the check and the move into the Recycle Bin go through one handle that nobody else can use to
    /// change, rename or delete the item meanwhile. <paramref name="fake"/> replaces the Recycle Bin in tests (the
    /// check then runs right before it, by path).
    /// </summary>
    public static RecycleOutcome Send(string path, RecycleCheck? check, Func<string, RecycleOutcome>? fake)
    {
        if (fake != null)
        {
            return check != null && (!check.Matches(path) || check.Contents?.Invoke(path) == false) ? Changed : fake(path);
        }

        var folder = FolderForTests ?? UserRecycleFolder(path);
        if (folder != null && Directory.Exists(folder))
        {
            var sent = SendThroughHandle(path, folder, check);
            if (sent != null)
            {
                return sent.Value;
            }
        }

        if (check != null)
        {
            // The shell recycles by name only, so the check could not be kept up to the move.
            return new RecycleOutcome("this drive has no Recycle Bin that can take it safely; it was kept", null);
        }

        if (!Environment.UserInteractive)
        {
            // Without a desktop session the shell deletes permanently instead of recycling.
            return new RecycleOutcome("there is no Recycle Bin in this (non-interactive) session; it was kept", null);
        }

        if (!Available(path))
        {
            // The shell deletes permanently, without asking, where there is no Recycle Bin.
            return new RecycleOutcome(NoRecycleBinMessage, null);
        }

        return SendWithShell(path, folder);
    }

    /// <summary>The error of an item kept because its drive has no Recycle Bin.</summary>
    internal const string NoRecycleBinMessage = RecycleBinInfo.NoRecycleBinMessage;

    /// <summary>See <see cref="RecycleBinInfo.Available"/>.</summary>
    public static bool Available(string path) => RecycleBinInfo.Available(path);

    /// <summary>Test hook: the Recycle Bin folder to use instead of the current user's.</summary>
    internal static string? FolderForTests { get; set; }

    /// <summary>The error of an item that was not recycled because it no longer matched its check.</summary>
    internal const string ChangedMessage = "it changed since it was checked, so it was kept";

    private static RecycleOutcome Changed => new(ChangedMessage, null);

    /// <summary>
    /// Moves the item into the Recycle Bin folder through a handle and writes its <c>$I</c> record (what the shell
    /// does), so the item recycled is exactly the one checked and the record is known. Null when the item is on
    /// another drive than the folder (the shell is used then).
    /// </summary>
    private static RecycleOutcome? SendThroughHandle(string path, string folder, RecycleCheck? check)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        var isDirectory = Directory.Exists(full);
        if (!isDirectory && !File.Exists(full))
        {
            return new RecycleOutcome("it no longer exists", null);
        }

        using var handle = SafeDirectoryCopy.OpenForRecycle(full, isDirectory);
        if (handle.IsInvalid)
        {
            return new RecycleOutcome($"it is in use or cannot be opened ({new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message})", null);
        }

        if (check != null && !check.Matches(handle, isDirectory))
        {
            return Changed;
        }

        if (!SafeDirectoryCopy.TryIdentity(handle, out var identity))
        {
            return new RecycleOutcome("its information could not be read", null);
        }

        var size = isDirectory ? FolderSize(full) : identity.Size;
        var extension = Path.GetExtension(full);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var suffix = RandomName() + extension;
            var info = Path.Combine(folder, "$I" + suffix);
            var data = Path.Combine(folder, "$R" + suffix);
            if (File.Exists(data) || Directory.Exists(data))
            {
                continue;
            }

            try
            {
                using var record = new FileStream(info, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var writer = new BinaryWriter(record, System.Text.Encoding.Unicode);
                writer.Write(2L); // version 2 (Windows 10 and later)
                writer.Write(size);
                writer.Write(DateTime.UtcNow.ToFileTimeUtc());
                writer.Write(full.Length + 1);
                writer.Write((full + "\0").ToCharArray());
            }
            catch (IOException) when (File.Exists(info))
            {
                continue; // name taken: try another
            }

            var error = SafeDirectoryCopy.RenameThroughHandle(handle, data);
            if (error == 0 && check?.Contents != null && !check.Contents(data))
            {
                // Something was added or changed inside before the move: put the folder back as it was.
                if (SafeDirectoryCopy.RenameThroughHandle(handle, full) != 0)
                {
                    return new RecycleOutcome("it changed since it was checked and is in the Recycle Bin; restore it from there", info);
                }

                File.Delete(info);
                return Changed;
            }

            if (error == 0)
            {
                return new RecycleOutcome(null, info);
            }

            File.Delete(info);
            return error == ErrorNotSameDevice
                ? null
                : new RecycleOutcome(new System.ComponentModel.Win32Exception(error).Message, null);
        }

        return new RecycleOutcome("no free name in the Recycle Bin", null);
    }

    private const int ErrorNotSameDevice = 17;

    private static string RandomName()
    {
        const string letters = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
        var name = new char[6];
        for (var i = 0; i < name.Length; i++)
        {
            name[i] = letters[System.Security.Cryptography.RandomNumberGenerator.GetInt32(letters.Length)];
        }

        return new string(name);
    }

    private static long FolderSize(string folder)
    {
        try
        {
            return new DirectoryInfo(folder)
                .EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(f => f.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0; // only shown in the Recycle Bin
        }
    }

    private static RecycleOutcome SendWithShell(string path, string? folder)
    {
        var before = folder == null ? null : Records(folder);
        var error = SendToShell(path);
        if (error != null || folder == null || before == null)
        {
            return new RecycleOutcome(error, null);
        }

        string? recycledAs = null;
        foreach (var info in Records(folder) ?? new HashSet<string>())
        {
            if (before.Contains(info))
            {
                continue;
            }

            var item = ForensicsService.TryParseRecycleRecord(info);
            if (item != null && string.Equals(Path.GetFullPath(item.OriginalPath).TrimEnd('\\'), Path.GetFullPath(path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                if (recycledAs != null)
                {
                    return new RecycleOutcome(null, null); // two new records for this path: not knowable which
                }

                recycledAs = info;
            }
        }

        return new RecycleOutcome(null, recycledAs);
    }

    private static string? UserRecycleFolder(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            var sid = System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value;
            return string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal) || sid == null
                ? null
                : Path.Combine(root, "$Recycle.Bin", sid);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException or IOException)
        {
            return null;
        }
    }

    private static HashSet<string>? Records(string folder)
    {
        try
        {
            return !Directory.Exists(folder)
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(Directory.EnumerateFiles(folder, "$I*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0 }), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? SendToShell(string path)
    {
        string? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteDirectory(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                else if (File.Exists(path))
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(path, Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                else
                {
                    error = "it no longer exists";
                }
            }
            catch (OperationCanceledException)
            {
                error = "cancelled";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
            {
                error = ex.Message;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();
        return error;
    }
}
