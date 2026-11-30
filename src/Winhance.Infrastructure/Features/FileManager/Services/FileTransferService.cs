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
    private const uint ProgressContinue = 0;
    private const uint ProgressCancel = 1;
    private const uint CopyFileFailIfExists = 0x1;
    private const uint MoveFileCopyAllowed = 0x2;
    private const uint MoveFileWriteThrough = 0x8;
    private const int ErrorRequestAborted = 1235;
    private static readonly TimeSpan ReportInterval = TimeSpan.FromMilliseconds(100);

    private readonly ILogService? _log;

    /// <summary>Initializes a new instance of the <see cref="FileTransferService"/> class.</summary>
    public FileTransferService(ILogService? log = null)
    {
        _log = log;
    }

    private delegate uint CopyProgressRoutine(
        long totalFileSize,
        long totalBytesTransferred,
        long streamSize,
        long streamBytesTransferred,
        uint streamNumber,
        uint callbackReason,
        IntPtr sourceFile,
        IntPtr destinationFile,
        IntPtr data);

    /// <summary>
    /// Sends one item to the Recycle Bin and returns null, or returns why it could not (replaced for tests so they do
    /// not fill the real Recycle Bin).
    /// </summary>
    internal Func<string, string?> Recycle { get; set; } = RecycleBin.Send;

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
                    var error = Recycle(path);
                    if (error != null)
                    {
                        errors.Add($"{Path.GetFileName(path)}: {error}");
                        continue;
                    }

                    recycled.Add(path);
                    steps.Add(new UndoStep(UndoStepKind.RestoreRecycled, path, path, Size: size, AtUtc: at));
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
    private static long MeasureFolder(DirectoryInfo dir, CancellationToken ct)
    {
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

    private static UndoStep Created(string path, bool isDirectory)
    {
        if (isDirectory)
        {
            return new UndoStep(UndoStepKind.RemoveCreated, path);
        }

        var info = new FileInfo(path);
        return new UndoStep(UndoStepKind.RemoveCreated, path, Size: info.Length, LastWriteUtc: info.LastWriteTimeUtc);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CopyFileExW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileEx(string existingFileName, string newFileName, CopyProgressRoutine progressRoutine, IntPtr data, ref int cancel, uint copyFlags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "MoveFileWithProgressW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileWithProgress(string existingFileName, string newFileName, CopyProgressRoutine progressRoutine, IntPtr data, uint flags);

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
        var destination = Normalize(request.Destination);
        var sources = request.Sources.Select(Normalize).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var meter = new Meter(sources.Count, progress, pause, ct);

        if (!Directory.Exists(destination))
        {
            results.AddRange(sources.Select(s => new TransferItemResult(s, null, TransferOutcome.Failed, $"The folder {destination} does not exist.")));
            return new TransferResult(request.Kind, results, 0, false, null);
        }

        // Totals first, so progress and time left are meaningful from the start.
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            sizes[source] = File.Exists(source) ? new FileInfo(source).Length : Directory.Exists(source) ? MeasureFolder(new DirectoryInfo(source), ct) : 0;
        }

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
                if (isDirectory && (SamePath(source, destination) || IsInside(destination, source)))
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
                    var choice = !isMove && SamePath(parent, destination)
                        ? ConflictChoice.KeepBoth // copy into its own folder: "name (1)", like Explorer
                        : await resolveConflict(Conflict(source, target, isDirectory)).ConfigureAwait(false);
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
                        var error = Recycle(target);
                        if (error != null)
                        {
                            results.Add(new TransferItemResult(source, null, TransferOutcome.Failed, $"The existing \"{name}\" could not be sent to the Recycle Bin: {error}"));
                            meter.ItemDone(name);
                            continue;
                        }

                        steps.Add(new UndoStep(UndoStepKind.RestoreRecycled, target, target, Size: oldSize, AtUtc: at));
                        replaced = true;
                    }
                    else
                    {
                        target = UniquePath(target);
                    }
                }

                if (isDirectory)
                {
                    skippedLinks += TransferFolder(source, target, isMove, meter, steps, ct);
                }
                else
                {
                    TransferFile(source, target, isMove, meter, ct);
                    steps.Add(isMove ? new UndoStep(UndoStepKind.MoveBack, target, source) : Created(target, isDirectory: false));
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

    private static TransferConflict Conflict(string source, string target, bool isDirectory)
    {
        FileSystemInfo from = isDirectory ? new DirectoryInfo(source) : new FileInfo(source);
        FileSystemInfo to = Directory.Exists(target) ? new DirectoryInfo(target) : new FileInfo(target);
        return new TransferConflict(
            source,
            target,
            isDirectory || to is DirectoryInfo,
            from is FileInfo f ? f.Length : 0,
            from.LastWriteTime,
            to is FileInfo t ? t.Length : 0,
            to.LastWriteTime);
    }

    /// <summary>Copies or moves one folder; returns how many links inside it were skipped (copies only).</summary>
    private static int TransferFolder(string source, string target, bool isMove, Meter meter, List<UndoStep> steps, CancellationToken ct)
    {
        void FileCopied(long bytes)
        {
            meter.AddBytes(bytes);
            meter.Report(Path.GetFileName(source));
            meter.WaitWhilePaused(); // blocking: SafeDirectoryCopy runs synchronously
        }

        if (isMove && SameVolume(source, target))
        {
            Directory.Move(source, target);
            steps.Add(new UndoStep(UndoStepKind.MoveBack, target, source));
            return 0;
        }

        if (isMove)
        {
            // Copies, verifies and only then removes the original; on failure only what it created is removed.
            SafeDirectoryCopy.MoveAcrossVolumes(source, target, ct, FileCopied);
            steps.Add(new UndoStep(UndoStepKind.MoveBack, target, source));
            return 0;
        }

        try
        {
            return SafeDirectoryCopy.Copy(source, target, ct, FileCopied).SkippedLinks;
        }
        finally
        {
            // Also after a failure or cancel: whatever part was copied can be removed again with Undo.
            if (Directory.Exists(target))
            {
                steps.Add(Created(target, isDirectory: true));
            }
        }
    }

    private static void TransferFile(string source, string target, bool isMove, Meter meter, CancellationToken ct)
    {
        var start = meter.BytesDone;
        var name = Path.GetFileName(source);
        CopyProgressRoutine routine = (total, transferred, _, _, _, _, _, _, _) =>
        {
            meter.BytesDone = start + transferred;
            meter.Report(name);
            try
            {
                meter.WaitWhilePaused();
            }
            catch (OperationCanceledException)
            {
                return ProgressCancel;
            }

            return ct.IsCancellationRequested ? ProgressCancel : ProgressContinue;
        };

        bool ok;
        if (isMove)
        {
            // Same drive: a rename. Another drive: Windows copies, then deletes the original only after a full copy.
            ok = MoveFileWithProgress(source, target, routine, IntPtr.Zero, MoveFileCopyAllowed | MoveFileWriteThrough);
        }
        else
        {
            var cancel = 0;
            ok = CopyFileEx(source, target, routine, IntPtr.Zero, ref cancel, CopyFileFailIfExists);
        }

        var error = Marshal.GetLastWin32Error();
        GC.KeepAlive(routine);
        if (!ok)
        {
            if (error == ErrorRequestAborted || ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }

            throw new IOException($"{name}: {new System.ComponentModel.Win32Exception(error).Message}");
        }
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

/// <summary>Sends items to the Recycle Bin through the shell, on an STA thread.</summary>
internal static class RecycleBin
{
    /// <summary>Recycles a file or folder; returns null on success or the reason it failed.</summary>
    public static string? Send(string path)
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
