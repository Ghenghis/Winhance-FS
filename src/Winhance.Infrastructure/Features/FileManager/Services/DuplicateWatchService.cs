using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="DuplicateWatchService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the window is shown before watching starts.</param>
/// <param name="Quiet">A new file counts as settled once nothing happened to it for this long.</param>
/// <param name="Poll">How often waiting files are looked at.</param>
/// <param name="GiveUp">A file that never settles (kept open) is forgotten after this long; a later change brings it back.</param>
/// <param name="PruneEvery">How often entries whose download is gone are dropped.</param>
public sealed record DuplicateWatchTimings(TimeSpan StartDelay, TimeSpan Quiet, TimeSpan Poll, TimeSpan GiveUp, TimeSpan PruneEvery)
{
    /// <summary>Gets how long a download waits before it is checked again when the file-name index was not ready.</summary>
    public TimeSpan RetryLookup { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Gets how often a list change that could not be saved is saved again.</summary>
    public TimeSpan RetrySave { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>30 s after start; a file is checked 3 s after its last change; looked at every second.</summary>
    public static DuplicateWatchTimings Default { get; } = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(1), TimeSpan.FromHours(6), TimeSpan.FromHours(1));
}

/// <summary>What to do with a new file that is waiting to be checked.</summary>
internal enum SettleState
{
    /// <summary>Still being written, or changed a moment ago.</summary>
    Wait,

    /// <summary>Done: same size as last time, quiet, not open for writing.</summary>
    Ready,

    /// <summary>Gone, or never settled: forget it.</summary>
    Drop,
}

/// <summary>
/// Duplicate watch (plan Z6). Watches the Downloads folder; once a new file has settled (size stable, quiet, not open
/// for writing, not a browser's partial download), it looks for files of exactly the same size elsewhere on the PC in
/// the file-name index and confirms them byte for byte (quick hash, then a full compare). A copy found is listed (see
/// <see cref="DuplicateWatchList"/>) with one quiet notice naming where the existing copy is. Nothing is ever moved or
/// deleted. Silent: no window, no question. Without a file-name index nothing is found (no disk walk).
/// <c>WINHANCE_DUPLICATE_WATCH=0</c> turns it off.
/// </summary>
public sealed class DuplicateWatchService : IDuplicateWatchService, IHostedService, IDisposable
{
    /// <summary>Files smaller than this are not checked (many small files are equal by chance and do not matter).</summary>
    public const long MinSize = 4 * 1024;

    /// <summary>At most this many same-size files are compared per download.</summary>
    public const int MaxCandidates = 50;

    /// <summary>The search stops after this many copies (enough to say where they are).</summary>
    public const int MaxCopies = 5;

    /// <summary>At most this many same-size files are asked of the index per download.</summary>
    public const int MaxIndexResults = 200;

    /// <summary>At most this many files wait to settle at once (a flood of new files beyond it is ignored).</summary>
    public const int MaxPending = 1000;

    /// <summary>A download is checked again at most this many times while the file-name index is not ready.</summary>
    public const int MaxLookupRetries = 12;

    /// <summary>What a same-size lookup returns when it could not ask the file-name index (none yet, engine missing):
    /// unlike an empty answer, the download is checked again later.</summary>
    internal static readonly IReadOnlyList<string> LookupUnavailable = new string[0];

    /// <summary>
    /// What a notice says it took: work nobody watched, so the notice bar shows it even when Winhance is in front
    /// (it drops notices of short work watched on screen).
    /// </summary>
    internal static readonly TimeSpan NoticeElapsed = TimeSpan.FromMinutes(1);

    /// <summary>Partial downloads and temporary files of browsers and download tools.</summary>
    private static readonly HashSet<string> PartialExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload", ".part", ".partial", ".download", ".opdownload", ".tmp", ".temp", ".filepart", ".dtapart",
        ".aria2", ".!ut", ".!qb", ".bc!", ".ytdl", ".adadownload", ".dlpart",
    };

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", ".ds_store",
    };

    private readonly IDuplicateFinderService _finder;
    private readonly Func<long, CancellationToken, Task<IReadOnlyList<string>>> _candidates;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly DuplicateWatchTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly DuplicateWatchList _list;
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (long Size, DateTime Modified)> _checked = new(StringComparer.OrdinalIgnoreCase);
    // Downloads to check again because the index was not ready: attempts so far and when.
    private readonly Dictionary<string, (int Attempts, DateTime Due)> _retry = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _enabled;
    private DateTime _lastSaveTry;
    private Task? _loop;
    private int _disposed;
    private bool _watching;

    /// <param name="finder">Hashes and compares files.</param>
    /// <param name="index">The file-name index that supplies same-size files; null finds nothing.</param>
    /// <param name="folders">The folders to watch; the Downloads folder when null (tests pass temp folders).</param>
    /// <param name="listFile">Where the list is kept; <see cref="DuplicateWatchList.DefaultFile"/> when null.</param>
    /// <param name="candidates">Replaces the index lookup (tests): same-size files for a size.</param>
    /// <param name="enabled">Whether <see cref="StartAsync"/> starts watching; <see cref="Enabled"/> when null.</param>
    public DuplicateWatchService(
        IDuplicateFinderService finder,
        INexusIndexerService? index = null,
        INoticeService? notices = null,
        ILogService? log = null,
        IReadOnlyList<string>? folders = null,
        string? listFile = null,
        DuplicateWatchTimings? timings = null,
        IBackgroundWork? work = null,
        Func<long, CancellationToken, Task<IReadOnlyList<string>>>? candidates = null,
        Func<DateTime>? clock = null,
        bool? enabled = null,
        IAutomaticFeatures? features = null)
    {
        _features = features;
        _finder = finder ?? throw new ArgumentNullException(nameof(finder));
        _candidates = candidates ?? FromIndex(index);
        _notices = notices;
        _log = log;
        _work = work;
        _timings = timings ?? DuplicateWatchTimings.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
        Folders = folders ?? DefaultFolders();
        _list = new DuplicateWatchList(listFile, log);
        _enabled = enabled ?? Enabled;
    }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether the watch runs (<c>WINHANCE_DUPLICATE_WATCH=0</c> turns it off).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_DUPLICATE_WATCH") is not "0";

    /// <inheritdoc/>
    public IReadOnlyList<string> Folders { get; }

    /// <summary>Gets how many files are waiting to settle (tests).</summary>
    internal int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>Gets a value indicating whether the folders are being watched (tests).</summary>
    internal bool IsWatching => Volatile.Read(ref _watching);

    /// <summary>Gets the list (tests).</summary>
    internal DuplicateWatchList List => _list;

    /// <inheritdoc/>
    public IReadOnlyList<DuplicateDownload> GetFound()
    {
        PruneList(raiseNow: false);
        return _list.Visible();
    }

    /// <summary>Drops rows whose download or copies are gone or changed; saves and tells listeners when any went. The
    /// reader of <see cref="GetFound"/> already has the new list: the others are told on another thread, so a listener
    /// that reads the list again is not called back inside it.</summary>
    private void PruneList(bool raiseNow)
    {
        if (!_list.Prune(_clock(), File.Exists, VersionOf))
        {
            return;
        }

        _list.Save();
        if (raiseNow)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            ThreadPool.QueueUserWorkItem(_ => Changed?.Invoke(this, EventArgs.Empty));
        }
    }

    private static (long Size, DateTime ModifiedUtc)? VersionOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public void Dismiss(string path)
    {
        if (string.IsNullOrEmpty(path) || !_list.Dismiss(path))
        {
            return;
        }

        _list.Save();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_enabled && _loop == null)
        {
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // stopping
            }
        }
    }

    /// <summary>Partial downloads (<c>.crdownload</c>, <c>.part</c>, <c>.tmp</c>, ...), Office lock files and folder
    /// settings files are never checked.</summary>
    internal static bool Ignored(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var name = Path.GetFileName(path);
        if (name.Length == 0 || name.StartsWith("~$", StringComparison.Ordinal) || IgnoredNames.Contains(name))
        {
            return true;
        }

        var ext = Path.GetExtension(name);
        return PartialExtensions.Contains(ext) || ext.StartsWith(".sb-", StringComparison.OrdinalIgnoreCase); // Safari
    }

    /// <summary>
    /// Whether a waiting file can be checked: gone files are dropped, files that never settle are dropped after
    /// <see cref="DuplicateWatchTimings.GiveUp"/>; a file must be quiet for <see cref="DuplicateWatchTimings.Quiet"/>,
    /// the same size as when last seen, and not busy (open for writing, or a partial download beside it).
    /// <paramref name="busy"/> is asked only when everything else says ready.
    /// </summary>
    internal static SettleState Decide(DateTime now, DateTime firstSeen, DateTime lastEvent, long lastSize, long? sizeNow, Func<bool> busy, DuplicateWatchTimings t)
    {
        if (sizeNow is not { } size || now - firstSeen >= t.GiveUp)
        {
            return SettleState.Drop;
        }

        if (now - lastEvent < t.Quiet || size != lastSize || busy())
        {
            return SettleState.Wait;
        }

        return SettleState.Ready;
    }

    /// <summary>
    /// Files among <paramref name="candidates"/> with exactly the bytes of <paramref name="file"/>: the file itself,
    /// partial downloads, files in the Recycle Bin, online-only (cloud) files, which reading would download, and files
    /// of another size are skipped; each remaining one must match the quick hash and then a full byte-for-byte compare,
    /// and be another file than the download (not a second name of it, a hard link). At most
    /// <paramref name="maxCandidates"/> files are read and the search stops after <paramref name="maxCopies"/> copies.
    /// Unreadable files are skipped.
    /// </summary>
    /// <param name="compared">Filled with each copy's last-write time as it was compared (a copy written to during
    /// the compare is not counted).</param>
    internal static async Task<IReadOnlyList<string>> FindCopiesAsync(
        string file, long size, IEnumerable<string> candidates, IDuplicateFinderService finder, int maxCandidates, int maxCopies, CancellationToken ct,
        IDictionary<string, DateTime>? compared = null)
    {
        var self = Path.GetFullPath(file);
        var copies = new List<string>();
        string? hash = null;
        string? selfId = null;
        var tried = 0;
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (tried >= maxCandidates || copies.Count >= maxCopies)
            {
                break;
            }

            try
            {
                var full = Path.GetFullPath(candidate);
                if (string.Equals(full, self, StringComparison.OrdinalIgnoreCase) || Ignored(full) || InRecycleBin(full)
                    || copies.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var info = new FileInfo(full);
                if (!info.Exists || info.Length != size || ExactPath.IsOnlineOnly(info.Attributes))
                {
                    continue;
                }

                tried++;
                var version = info.LastWriteTimeUtc;
                hash ??= await finder.GetFileHashAsync(self, HashType.Quick, ct).ConfigureAwait(false);
                if (!string.Equals(await finder.GetFileHashAsync(full, HashType.Quick, ct).ConfigureAwait(false), hash, StringComparison.Ordinal))
                {
                    continue;
                }

                if (await finder.AreFilesIdenticalAsync(self, full, ct).ConfigureAwait(false))
                {
                    selfId ??= FileIdentity.TryGet(self) ?? string.Empty;
                    if (selfId.Length > 0 && string.Equals(FileIdentity.TryGet(full), selfId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue; // the download itself under another name
                    }

                    info.Refresh();
                    if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != version)
                    {
                        continue; // written to while it was compared: not a copy we can vouch for
                    }

                    copies.Add(full);
                    if (compared != null)
                    {
                        compared[full] = version;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                // unreadable or vanished: not a copy we can vouch for
            }
        }

        ct.ThrowIfCancellationRequested();
        return copies;
    }

    /// <summary>Same-size files from the file-name index; <see cref="LookupUnavailable"/> when there is no index yet or
    /// the engine is missing.</summary>
    internal static Func<long, CancellationToken, Task<IReadOnlyList<string>>> FromIndex(INexusIndexerService? index) => async (size, ct) =>
    {
        try
        {
            if (index is not { IsAvailable: true, HasIndex: true })
            {
                return LookupUnavailable;
            }

            var exact = size.ToString(CultureInfo.InvariantCulture);
            var result = await index.SearchAsync($"file: size:{exact}..{exact}", MaxIndexResults, ct).ConfigureAwait(false);
            return result.Results.Where(e => !e.IsDirectory && !e.Missing && e.Size == size).Select(e => e.Path).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            return LookupUnavailable;
        }
    };

    /// <summary>A file appeared or changed in a watched folder: it waits to settle. False only when the queue was
    /// full and the file was not queued (a retry then stays due); true otherwise.</summary>
    internal bool Seen(string path)
    {
        if (Ignored(path))
        {
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path);
            if (Directory.Exists(full))
            {
                return true;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return true;
        }

        var now = _clock();
        var size = SizeOf(full) ?? -1;
        lock (_gate)
        {
            if (_pending.TryGetValue(full, out var p))
            {
                p.LastEvent = now;
                p.LastSize = size;
            }
            else if (_pending.Count < MaxPending)
            {
                _pending[full] = new Pending { FirstSeen = now, LastEvent = now, LastSize = size };
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Looks at every waiting file once and checks the ones that have settled, one at a time.</summary>
    internal async Task PollOnceAsync(CancellationToken ct)
    {
        var start = _clock();
        if (_list.Unsaved && start - _lastSaveTry >= _timings.RetrySave)
        {
            _lastSaveTry = start;
            _list.Save(); // a change (e.g. a dismissed row) that could not be saved before
        }

        List<string> due;
        lock (_gate)
        {
            due = _retry.Where(r => r.Value.Due <= start).Select(r => r.Key).ToList();
        }

        foreach (var path in due)
        {
            // The index was not ready last time: checked again once it settles. A retry that could not be queued
            // (the queue is full) stays due for the next poll; once queued, the check sets its next time.
            if (Seen(path))
            {
                lock (_gate)
                {
                    if (_retry.TryGetValue(path, out var r))
                    {
                        _retry[path] = (r.Attempts, DateTime.MaxValue);
                    }
                }
            }
        }

        List<KeyValuePair<string, Pending>> waiting;
        lock (_gate)
        {
            waiting = _pending.ToList();
        }

        foreach (var (path, p) in waiting)
        {
            ct.ThrowIfCancellationRequested();
            var now = _clock();
            var size = SizeOf(path);
            DateTime firstSeen, lastEvent;
            long lastSize;
            lock (_gate)
            {
                (firstSeen, lastEvent, lastSize) = (p.FirstSeen, p.LastEvent, p.LastSize);
            }

            var state = Decide(now, firstSeen, lastEvent, lastSize, size, () => IsBusy(path), _timings);
            lock (_gate)
            {
                if (state == SettleState.Wait)
                {
                    if (size is { } s && s != p.LastSize)
                    {
                        // Still growing: wait for a quiet spell from now.
                        p.LastSize = s;
                        p.LastEvent = now;
                    }

                    continue;
                }

                if (p.LastEvent != lastEvent)
                {
                    continue; // changed again meanwhile
                }

                _pending.Remove(path);
            }

            if (state == SettleState.Ready)
            {
                try
                {
                    await CheckFileAsync(path, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Paused from the status strip: check it again after Resume.
                    Forget(path);
                    Seen(path);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Log(LogLevel.Warning, $"Duplicate watch could not check {Path.GetFileName(path)}: {ex.Message}");
                }
            }
        }
    }

    /// <summary>
    /// Checks one settled file: files already checked as they are now, tiny files and system or temporary files are
    /// skipped; otherwise same-size files are compared, and a copy found is recorded and noticed once.
    /// Returns the entry recorded, or null.
    /// </summary>
    internal async Task<DuplicateDownload?> CheckFileAsync(string path, CancellationToken ct)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(Path.GetFullPath(path));
            if (!info.Exists || (info.Attributes & (FileAttributes.System | FileAttributes.Temporary | FileAttributes.Directory)) != 0
                || ExactPath.IsOnlineOnly(info.Attributes))
            {
                return null;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            return null;
        }

        var full = info.FullName;
        var size = info.Length;
        var modified = info.LastWriteTimeUtc;
        lock (_gate)
        {
            if (_checked.TryGetValue(full, out var done) && done == (size, modified))
            {
                return null;
            }

            if (_checked.Count >= 10_000)
            {
                _checked.Clear();
            }

            _checked[full] = (size, modified);
        }

        if (size < MinSize || _list.Knows(full, size, modified))
        {
            return null;
        }

        IReadOnlyList<string> copies;
        var compared = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        using (var job = _work?.Begin("Checking a new download for copies"))
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, job?.Paused ?? CancellationToken.None))
        {
            var candidates = await _candidates(size, stop.Token).ConfigureAwait(false);
            if (ReferenceEquals(candidates, LookupUnavailable))
            {
                RetryLater(full);
                return null;
            }

            copies = candidates.Count == 0
                ? Array.Empty<string>()
                : await FindCopiesAsync(full, size, candidates, _finder, MaxCandidates, MaxCopies, stop.Token, compared).ConfigureAwait(false);
        }

        lock (_gate)
        {
            _retry.Remove(full);
        }

        if (copies.Count == 0)
        {
            return null;
        }

        // The download compared must still be the one recorded: replaced meanwhile, it is checked again as it is now.
        if (VersionOf(full) != (size, modified))
        {
            Forget(full);
            Seen(full);
            return null;
        }

        // Each copy is recorded with the version that was compared; one changed since (e.g. while a later candidate
        // was read) is left out, so the row never vouches for bytes nobody compared.
        copies = copies.Where(c => VersionOf(c) == (size, compared[c])).ToList();
        if (copies.Count == 0)
        {
            return null;
        }

        var stamps = copies.ToDictionary(c => c, c => compared[c], StringComparer.OrdinalIgnoreCase);
        var found = new DuplicateDownload(full, size, modified, copies, _clock());
        if (!_list.Add(found, stamps))
        {
            return null;
        }

        _list.Save();
        _log?.Log(LogLevel.Info, $"Duplicate watch: {info.Name} is an exact copy of {copies[0]}{(copies.Count > 1 ? $" and {copies.Count - 1} more" : string.Empty)}");
        Changed?.Invoke(this, EventArgs.Empty);
        _notices?.Post(new Notice(
            NoticeKind.DuplicateDownload,
            "You already have this download",
            NoticeText(info.Name, copies),
            NoticeElapsed)
        {
            OpenPath = copies[0],
            Items = 1, // for the weekly report (Z14), which counts these also after the row is dealt with
            Bytes = size,
        });
        return found;
    }

    /// <summary>"report.pdf is an exact copy of D:\Docs\report.pdf (and 1 more). Listed in Duplicate Finder; nothing was removed."</summary>
    internal static string NoticeText(string name, IReadOnlyList<string> copies) =>
        $"{name} is an exact copy of {copies[0]}{(copies.Count > 1 ? $" (and {copies.Count - 1} more)" : string.Empty)}. Listed in Duplicate Finder; nothing was removed.";

    private void Forget(string path)
    {
        lock (_gate)
        {
            _checked.Remove(path);
        }
    }

    /// <summary>The index could not be asked: the download is not counted as checked and is tried again later, a few
    /// times at most.</summary>
    private void RetryLater(string path)
    {
        lock (_gate)
        {
            _checked.Remove(path);
            var attempts = (_retry.TryGetValue(path, out var r) ? r.Attempts : 0) + 1;
            if (attempts > MaxLookupRetries)
            {
                _retry.Remove(path);
            }
            else
            {
                _retry[path] = (attempts, _clock() + _timings.RetryLookup);
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            PruneList(raiseNow: true);
            StartWatching();
            var lastPrune = _clock();
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
                if (_work?.IsPaused == true || _features?.IsOn(AutomaticFeatureIds.DuplicateWatch) == false)
                {
                    continue;
                }

                await PollOnceAsync(ct).ConfigureAwait(false);
                if (_clock() - lastPrune >= _timings.PruneEvery)
                {
                    lastPrune = _clock();
                    PruneList(raiseNow: true);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex)
        {
            _log?.Log(LogLevel.Warning, "Duplicate watch stopped", ex);
        }
        finally
        {
            StopWatching();
        }
    }

    private void StartWatching()
    {
        foreach (var folder in Folders)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                // Only the folder itself: an archive unpacked into a subfolder would be thousands of checks.
                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += (_, e) => Seen(e.FullPath);
                w.Changed += (_, e) => Seen(e.FullPath);
                w.Renamed += (_, e) => Seen(e.FullPath);
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                _log?.Log(LogLevel.Warning, $"Duplicate watch cannot watch {folder}: {ex.Message}");
            }
        }

        Volatile.Write(ref _watching, _watchers.Count > 0);
    }

    private void StopWatching()
    {
        foreach (var w in _watchers)
        {
            w.Dispose();
        }

        _watchers.Clear();
        Volatile.Write(ref _watching, false);
    }

    private static long? SizeOf(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Open for writing by someone (a download still running), or a partial download beside it (Firefox
    /// keeps an empty placeholder next to <c>name.part</c>).</summary>
    private static bool IsBusy(string path)
    {
        if (File.Exists(path + ".part") || File.Exists(path + ".crdownload"))
        {
            return true;
        }

        try
        {
            if (ExactPath.IsOnlineOnly(File.GetAttributes(path)))
            {
                return false; // never opened (that could download it); the check skips it
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false; // the check skips what it cannot read
        }
        catch (IOException)
        {
            return true;
        }
    }

    private static bool InRecycleBin(string path) =>
        path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase)
        || path.Contains(@"\System Volume Information\", StringComparison.OrdinalIgnoreCase);

    /// <summary>The user's Downloads folder (wherever it was moved), or nothing when Windows does not say.</summary>
    private static IReadOnlyList<string> DefaultFolders()
    {
        var downloads = KnownDownloadsFolder();
        if (string.IsNullOrEmpty(downloads))
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            downloads = string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, "Downloads");
        }

        return downloads == null ? Array.Empty<string>() : new[] { downloads };
    }

    private static string? KnownDownloadsFolder()
    {
        try
        {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out var raw) != 0)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(raw);
            }
            finally
            {
                Marshal.FreeCoTaskMem(raw);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Safe to call more than once (registered as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        StopWatching();
        _stop.Dispose();
    }

    private sealed class Pending
    {
        public DateTime FirstSeen { get; set; }

        public DateTime LastEvent { get; set; }

        public long LastSize { get; set; }
    }
}
