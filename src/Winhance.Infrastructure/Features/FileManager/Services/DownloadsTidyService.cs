using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="DownloadsTidyService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the app is shown before the first look.</param>
/// <param name="Poll">How often Downloads is looked at.</param>
/// <param name="Settle">How long a file must keep the same size and date before it counts as downloaded.</param>
/// <param name="TrialLength">How long the dry run lasts.</param>
public sealed record DownloadsTidyTimings(TimeSpan StartDelay, TimeSpan Poll, TimeSpan Settle, TimeSpan TrialLength)
{
    /// <summary>Half a minute after start, a look every 15 s, 10 s unchanged, a one-day dry run.</summary>
    public static DownloadsTidyTimings Default { get; } = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), TimeSpan.FromHours(24));
}

/// <summary>
/// Downloads tidy (plan Z9, D9; see <see cref="IDownloadsTidyService"/>). A background look at the top of the
/// Downloads folder every few seconds: a file that arrived after the feature was turned on, has kept its size and
/// date for <see cref="DownloadsTidyTimings.Settle"/>, is not open in another program and is not a partial download
/// is sorted into a kind folder (the search engine's kind table, the one Drive Atlas uses). In the dry run it is only
/// noted. Each move is written to the log before it happens and can be undone. Silent: no window, no question, one
/// notice when the dry run ends. <c>WINHANCE_DOWNLOADS_TIDY=0</c> stops the background look.
/// <para>State and log: <c>%LOCALAPPDATA%\Winhance\downloads-tidy.json</c>, saved with <see cref="SettingsFile"/>.</para>
/// </summary>
public sealed class DownloadsTidyService : IDownloadsTidyService, IHostedService, IDisposable
{
    /// <summary>The move log keeps at most this many entries (the oldest go first).</summary>
    public const int MaxLogEntries = 1000;

    /// <summary>Endings of downloads that are not finished (browsers, download managers, torrent clients).</summary>
    private static readonly string[] PartialEndings =
    {
        ".crdownload", ".part", ".partial", ".download", ".opdownload", ".tmp", ".temp", ".!ut", ".!qb", ".bc!",
        ".aria2", ".filepart", ".crswap", ".ytdl", ".dtapart", ".xltd", ".td", ".fdmdownload",
    };

    /// <summary>Shortcuts are put in Downloads on purpose, and Windows' own files are not downloads.</summary>
    private static readonly string[] LeftAloneEndings = { ".lnk", ".url", ".appref-ms" };

    private static readonly string[] LeftAloneNames = { "desktop.ini", "thumbs.db" };

    /// <summary>Hidden, system, offline, and recall-on-access (cloud placeholder, 0x400000) files stay.</summary>
    private const FileAttributes SkippedAttributes =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline | (FileAttributes)0x400000;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _stateFile;
    private readonly Func<IReadOnlyDictionary<string, string>> _kindTable;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly DownloadsTidyTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Observation> _candidates = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyDictionary<string, string>? _table;
    private bool _warnedNoTable;
    private Data? _data;
    private Task? _loop;
    private int _disposed;
    private volatile bool _unsaved;

    /// <param name="folder">The Downloads folder; defaults to the user's (tests pass a temporary folder).</param>
    /// <param name="stateFile">Where state and log are kept; defaults to the per-user Winhance folder.</param>
    /// <param name="kindTable">Extension (no dot) to kind ("pdf" to "documents"): the engine's table.</param>
    /// <param name="notices">Says once that the dry-run report is ready.</param>
    /// <param name="log">Optional log.</param>
    /// <param name="timings">Optional timings.</param>
    /// <param name="clock">UTC now (tests move it).</param>
    /// <param name="work">Background work, for the app-shown wait and Pause.</param>
    public DownloadsTidyService(
        string? folder = null,
        string? stateFile = null,
        Func<IReadOnlyDictionary<string, string>>? kindTable = null,
        INoticeService? notices = null,
        ILogService? log = null,
        DownloadsTidyTimings? timings = null,
        Func<DateTime>? clock = null,
        IBackgroundWork? work = null,
        IAutomaticFeatures? features = null)
    {
        _features = features;
        Folder = Path.GetFullPath(folder ?? DefaultDownloadsFolder());
        _stateFile = stateFile ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "downloads-tidy.json");
        _kindTable = kindTable ?? (() => new Dictionary<string, string>());
        _notices = notices;
        _log = log;
        _timings = timings ?? DownloadsTidyTimings.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
        _work = work;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether the background look runs (<c>WINHANCE_DOWNLOADS_TIDY=0</c> stops it).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_DOWNLOADS_TIDY") is not "0";

    /// <inheritdoc />
    public string Folder { get; }

    /// <inheritdoc />
    public DownloadsTidyState State => Read(d => d.State);

    /// <inheritdoc />
    public DateTime? TrialEndsUtc => Read(d => d.TrialEndsUtc);

    /// <inheritdoc />
    public IReadOnlyList<DownloadsTidyPlanned> TrialReport => Read(d => (IReadOnlyList<DownloadsTidyPlanned>)d.Planned.ToList());

    /// <inheritdoc />
    public IReadOnlyList<DownloadsTidyMove> Moves => Read(d => (IReadOnlyList<DownloadsTidyMove>)d.Moves.AsEnumerable().Reverse().ToList());

    /// <inheritdoc />
    public async Task StartTrialAsync(CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = Loaded();
            if (data.State is DownloadsTidyState.Trial or DownloadsTidyState.On)
            {
                return;
            }

            // Everything already in Downloads is left alone for good: only what arrives from now on is sorted.
            var baseline = Directory.Exists(Folder)
                ? Directory.EnumerateFileSystemEntries(Folder, "*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).OfType<string>().ToList()
                : new List<string>();
            var now = _clock();
            lock (_gate)
            {
                data.State = DownloadsTidyState.Trial;
                data.Folder = Folder;
                data.TrialStartedUtc = now;
                data.TrialEndsUtc = now + _timings.TrialLength;
                data.NoticePosted = false;
                data.Baseline = baseline;
                data.LeaveAlone = new List<string>();
                data.Planned = new List<DownloadsTidyPlanned>();
                _candidates.Clear();
            }

            Save();
            _log?.Log(LogLevel.Info, $"Downloads tidy: dry run started for {_timings.TrialLength.TotalHours:0.#} h in {Folder}; {baseline.Count} item(s) already there are left alone");
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
    }

    /// <inheritdoc />
    public async Task<bool> AcceptAsync(CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            AdvanceTrial();
            var data = Loaded();
            if (data.State != DownloadsTidyState.TrialReady)
            {
                return false;
            }

            List<DownloadsTidyPlanned> planned;
            lock (_gate)
            {
                data.State = DownloadsTidyState.On;
                planned = data.Planned;
                data.Planned = new List<DownloadsTidyPlanned>();
            }

            Save();
            _log?.Log(LogLevel.Info, $"Downloads tidy: dry run accepted; sorting {planned.Count} noted file(s) and new downloads from now on");

            // The files in the accepted report that are still where and as they were are sorted now; one that changed
            // or is being downloaded again waits for the normal look.
            var leftAlone = LeftAlone(data);
            var names = Directory.Exists(Folder)
                ? Directory.EnumerateFileSystemEntries(Folder, "*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in planned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (StillAsNoted(p, leftAlone, names))
                {
                    TryMove(data, p.SourcePath, p.Folder, p.Size);
                }
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return true;
    }

    /// <inheritdoc />
    public async Task TurnOffAsync(CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        var saved = false;
        try
        {
            var data = Loaded();
            lock (_gate)
            {
                data.State = DownloadsTidyState.Off;
                data.TrialStartedUtc = null;
                data.TrialEndsUtc = null;
                data.Baseline = new List<string>();
                data.LeaveAlone = new List<string>();
                data.Planned = new List<DownloadsTidyPlanned>();
                _candidates.Clear();
            }

            saved = Save();
            _log?.Log(LogLevel.Info, "Downloads tidy: turned off (the move log and its undo are kept)");
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        if (!saved)
        {
            // Off for this session; the save is tried again on the next look, and until then a restart would not know.
            throw new IOException("It is off for now, but that could not be saved yet. Winhance keeps trying.");
        }
    }

    /// <inheritdoc />
    public async Task<DownloadsTidyUndoResult> UndoAsync(string moveId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(moveId);
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        DownloadsTidyUndoResult result;
        try
        {
            var data = Loaded();
            var move = Read(d => d.Moves.FirstOrDefault(m => m.Id == moveId));
            result = move == null
                ? new DownloadsTidyUndoResult(0, new[] { "That move is not in the log." })
                : move.UndoneUtc != null
                    ? new DownloadsTidyUndoResult(0, Array.Empty<string>())
                    : UndoOne(data, move) is { } problem
                        ? new DownloadsTidyUndoResult(0, new[] { problem })
                        : new DownloadsTidyUndoResult(1, Array.Empty<string>());
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    /// <inheritdoc />
    public async Task<DownloadsTidyUndoResult> UndoAllAsync(CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        var restored = 0;
        var problems = new List<string>();
        try
        {
            var data = Loaded();
            var open = Read(d => d.Moves.Where(m => m.UndoneUtc == null).Reverse().ToList());
            foreach (var move in open)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (UndoOne(data, move) is { } problem)
                {
                    problems.Add(problem);
                }
                else
                {
                    restored++;
                }
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return new DownloadsTidyUndoResult(restored, problems);
    }

    /// <summary>One look at Downloads: ends the dry run when its day is over, notes or sorts settled new files.</summary>
    internal async Task ScanOnceAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            if (_unsaved)
            {
                Save(); // a change that could not be saved earlier (turned off, a move undone)
            }

            changed = AdvanceTrial();
            var data = Loaded();
            var state = data.State;
            if (state is not (DownloadsTidyState.Trial or DownloadsTidyState.On) || !Directory.Exists(Folder))
            {
                lock (_gate)
                {
                    _candidates.Clear();
                }

                return;
            }

            var table = KindTable();
            if (table.Count == 0)
            {
                return; // without the engine's kind table nothing is sorted (everything would be "Other")
            }

            var now = _clock();
            var names = new HashSet<string>(
                Directory.EnumerateFileSystemEntries(Folder, "*", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).OfType<string>(),
                StringComparer.OrdinalIgnoreCase);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var leftAlone = LeftAlone(data);
            foreach (var path in Directory.EnumerateFiles(Folder, "*", SearchOption.TopDirectoryOnly))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (leftAlone.Contains(name) || IsPartialName(name) || HasPartialSibling(name, names) || FolderOf(name, table) is not { } folder)
                {
                    continue;
                }

                if (state == DownloadsTidyState.Trial && Read(d => d.Planned.Any(p => string.Equals(p.SourcePath, path, StringComparison.OrdinalIgnoreCase))))
                {
                    continue;
                }

                FileInfo info;
                try
                {
                    info = new FileInfo(path);
                    // A 0-byte file is often a browser's placeholder for a download still running; hidden and system
                    // files are not downloads; a cloud placeholder (offline, recall on access) would be downloaded
                    // just by looking at whether it is open.
                    if (!info.Exists || info.Length == 0 || (info.Attributes & SkippedAttributes) != 0)
                    {
                        continue;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    continue;
                }

                seen.Add(path);
                if (!Settled(path, info.Length, info.LastWriteTimeUtc, now) || IsOpenElsewhere(path))
                {
                    continue;
                }

                if (state == DownloadsTidyState.Trial)
                {
                    var reserved = Read(d => d.Planned.Select(p => p.DestinationPath).ToHashSet(StringComparer.OrdinalIgnoreCase));
                    var destination = FreeName(Path.Combine(Folder, folder), name, reserved);
                    lock (_gate)
                    {
                        data.Planned.Add(new DownloadsTidyPlanned(path, destination, folder, info.Length, now) { LastWriteUtc = info.LastWriteTimeUtc });
                    }

                    changed = true;
                    Save();
                }
                else
                {
                    changed |= TryMove(data, path, folder, info.Length);
                }

                lock (_gate)
                {
                    _candidates.Remove(path);
                }
            }

            lock (_gate)
            {
                foreach (var gone in _candidates.Keys.Where(k => !seen.Contains(k)).ToList())
                {
                    _candidates.Remove(gone);
                }
            }
        }
        finally
        {
            _op.Release();
            if (changed)
            {
                RaiseChanged();
            }
        }
    }

    /// <summary>The kind folder a file goes to ("Documents"), or null for files that stay (shortcuts).</summary>
    internal static string? FolderOf(string name, IReadOnlyDictionary<string, string> table)
    {
        var ext = Path.GetExtension(name);
        if (LeftAloneEndings.Any(e => e.Equals(ext, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var kind = ext.Length > 1 && table.TryGetValue(ext[1..].ToLowerInvariant(), out var k) ? k : "other";
        return kind switch
        {
            "documents" => "Documents",
            "pictures" => "Pictures",
            "video" => "Videos",
            "music" => "Music",
            "archives" => "Archives",
            "apps" => "Installers",
            "disk images" => "Disk images",
            _ => "Other",
        };
    }

    /// <summary>Names of downloads still running or of temporary files, which are never touched.</summary>
    internal static bool IsPartialName(string name) =>
        name.StartsWith('~') || name.StartsWith('.')
        || LeftAloneNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase))
        || PartialEndings.Any(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase));

    /// <summary>A free name for <paramref name="name"/> in <paramref name="folder"/>: the name itself, else
    /// "name (1).ext", "name (2).ext", ...; never an existing file or folder, nor one in <paramref name="reserved"/>.</summary>
    internal static string FreeName(string folder, string name, ISet<string>? reserved = null)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        for (var i = 0; ; i++)
        {
            var candidate = Path.Combine(folder, i == 0 ? name : $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate) && reserved?.Contains(candidate) != true)
            {
                return candidate;
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled && _loop == null)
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

    /// <summary>Safe to call more than once (registered as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (_work != null)
                {
                    await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                }

                try
                {
                    // Off on the Automatic page: nothing is moved and the dry run notes nothing.
                    if (_features?.IsOn(AutomaticFeatureIds.DownloadsTidy) != false)
                    {
                        await ScanOnceAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Log(LogLevel.Warning, $"Downloads tidy: could not look at {Folder}: {ex.Message}");
                }

                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>Ends the dry run once its day is over, with one notice. Call inside <see cref="_op"/>.</summary>
    private bool AdvanceTrial()
    {
        var data = Loaded();
        int count;
        lock (_gate)
        {
            if (data.State != DownloadsTidyState.Trial || data.TrialEndsUtc is not { } end || _clock() < end)
            {
                return false;
            }

            data.State = DownloadsTidyState.TrialReady;
            count = data.Planned.Count;
            _candidates.Clear();
        }

        bool post;
        lock (_gate)
        {
            post = !data.NoticePosted;
            data.NoticePosted = true;
        }

        Save();
        _log?.Log(LogLevel.Info, $"Downloads tidy: dry run over; {count} file(s) would have been sorted. Waiting for the report to be accepted.");
        if (post)
        {
            // Background work: the notice says it took the whole dry run, so it is shown even when Winhance is in front.
            _notices?.Post(new Notice(
                NoticeKind.DownloadsTidyTrialReady,
                INoticeService.TitleOf(NoticeKind.DownloadsTidyTrialReady),
                count == 0
                    ? "The dry run is over: no new downloads to sort. See Smart Organizer to accept or cancel."
                    : $"The dry run is over: {count} new download(s) would be sorted. See the report in Smart Organizer.",
                _timings.TrialLength));
        }

        return true;
    }

    /// <summary>A file is settled after it kept the same size and date for the settle time (two looks).</summary>
    private bool Settled(string path, long size, DateTime lastWriteUtc, DateTime now)
    {
        lock (_gate)
        {
            if (_candidates.TryGetValue(path, out var seen) && seen.Size == size && seen.LastWriteUtc == lastWriteUtc)
            {
                return now - seen.Since >= _timings.Settle;
            }

            _candidates[path] = new Observation(size, lastWriteUtc, now);
            return false;
        }
    }

    /// <summary>A file from the accepted report that may be sorted now: still there with the size and date it was
    /// noted with, finished (no partial download beside it, not open elsewhere) and not to be left alone.</summary>
    private static bool StillAsNoted(DownloadsTidyPlanned planned, HashSet<string> leftAlone, HashSet<string> names)
    {
        var name = Path.GetFileName(planned.SourcePath);
        if (leftAlone.Contains(name) || IsPartialName(name) || HasPartialSibling(name, names))
        {
            return false;
        }

        try
        {
            var info = new FileInfo(planned.SourcePath);
            return info.Exists && info.Length > 0 && info.Length == planned.Size
                && planned.LastWriteUtc == info.LastWriteTimeUtc // a report from before 2.1 has no write time: left to the normal look
                && (info.Attributes & SkippedAttributes) == 0
                && !IsOpenElsewhere(planned.SourcePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Another program (the browser still writing, a scanner) has the file open.</summary>
    private static bool IsOpenElsewhere(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    /// <summary>"a.zip" while "a.zip.part" (Firefox) or "a.zip.crdownload" is next to it: still downloading.</summary>
    private static bool HasPartialSibling(string name, HashSet<string> names) =>
        PartialEndings.Any(e => names.Contains(name + e));

    /// <summary>Names never touched: there before it was turned on, or moved back by undo.</summary>
    private HashSet<string> LeftAlone(Data data) =>
        Read(_ => data.Baseline.Concat(data.LeaveAlone).ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>Moves one file into its kind folder: logged first, then moved; a failed move is taken out of the
    /// log again. A clash gets a numbered name, never an overwrite.</summary>
    private bool TryMove(Data data, string source, string folder, long size)
    {
        var target = Path.Combine(Folder, folder);
        if (File.Exists(target))
        {
            _log?.Log(LogLevel.Warning, $"Downloads tidy: {Path.GetFileName(source)} stays: a file named {folder} is in the way");
            return false;
        }

        var name = Path.GetFileName(source);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            string destination;
            DownloadsTidyMove move;
            List<DownloadsTidyMove> evicted;
            try
            {
                Directory.CreateDirectory(target);
                destination = FreeName(target, name);
                move = new DownloadsTidyMove(Guid.NewGuid().ToString("N"), source, destination, folder, size, _clock());
                lock (_gate)
                {
                    data.Moves.Add(move);
                    var over = Math.Max(0, data.Moves.Count - MaxLogEntries);
                    evicted = data.Moves.GetRange(0, over);
                    data.Moves.RemoveRange(0, over);
                }

                if (!Save())
                {
                    Forget(data, move, evicted);
                    return false; // no move without its undo record
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Log(LogLevel.Warning, $"Downloads tidy: {name} stays: {ex.Message}");
                return false;
            }

            try
            {
                File.Move(source, destination, overwrite: false);
                _log?.Log(LogLevel.Info, $"Downloads tidy: moved {name} to {folder}{(Path.GetFileName(destination) == name ? string.Empty : $" as {Path.GetFileName(destination)}")}");
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Forget(data, move, evicted); // a failed attempt does not cost an older move its undo record
                Save();
                if (File.Exists(destination) && File.Exists(source))
                {
                    continue; // the name was taken meanwhile: take the next number
                }

                _log?.Log(LogLevel.Warning, $"Downloads tidy: {name} stays for now: {ex.Message}");
                return false;
            }
        }

        return false;
    }

    private void Forget(Data data, DownloadsTidyMove move, List<DownloadsTidyMove> evicted)
    {
        lock (_gate)
        {
            data.Moves.Remove(move);
            data.Moves.InsertRange(0, evicted);
        }
    }

    /// <summary>Moves a file back; null when done, else why it stayed.</summary>
    private string? UndoOne(Data data, DownloadsTidyMove move)
    {
        var name = Path.GetFileName(move.SourcePath);
        if (!File.Exists(move.DestinationPath))
        {
            return $"{Path.GetFileName(move.DestinationPath)} is no longer in {move.Folder}.";
        }

        if (File.Exists(move.SourcePath) || Directory.Exists(move.SourcePath))
        {
            return $"{name} was not moved back: something of that name is in {Path.GetFileName(Folder)} again.";
        }

        // The exclusion is saved before the file is moved back (a file put back by hand is not sorted again, even after
        // a restart); the move is marked undone only once the file is back, so a restore cut short stays open for undo
        // (and one that finished without being saved is noted at the next start, see Loaded).
        bool added;
        lock (_gate)
        {
            added = !data.LeaveAlone.Contains(name, StringComparer.OrdinalIgnoreCase);
            if (added)
            {
                data.LeaveAlone.Add(name);
            }
        }

        if (!Save())
        {
            Revert();
            return $"{name} was not moved back: Winhance could not save its move log.";
        }

        try
        {
            var dir = Path.GetDirectoryName(move.SourcePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            BeforeRestore?.Invoke();
            File.Move(move.DestinationPath, move.SourcePath, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Revert();
            Save();
            return $"{name} was not moved back: {ex.Message}";
        }

        lock (_gate)
        {
            var at = data.Moves.FindIndex(m => m.Id == move.Id);
            if (at >= 0)
            {
                data.Moves[at] = move with { UndoneUtc = _clock() };
            }
        }

        Save(); // when it fails, the next look saves it; a restart notes it from the files (see Loaded)
        _log?.Log(LogLevel.Info, $"Downloads tidy: moved {name} back to {Path.GetFileName(Folder)}");
        return null;

        void Revert()
        {
            lock (_gate)
            {
                if (added)
                {
                    data.LeaveAlone.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
                }
            }
        }
    }

    private IReadOnlyDictionary<string, string> KindTable()
    {
        if (_table is { Count: > 0 })
        {
            return _table;
        }

        try
        {
            _table = _kindTable();
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            _table = null;
        }

        if (_table is not { Count: > 0 } && !_warnedNoTable)
        {
            _warnedNoTable = true;
            _log?.Log(LogLevel.Warning, "Downloads tidy waits: the search engine's file-kind table is not available");
        }

        return _table ?? new Dictionary<string, string>();
    }

    private T Read<T>(Func<Data, T> read)
    {
        var data = Loaded();
        lock (_gate)
        {
            return read(data);
        }
    }

    private Data Loaded()
    {
        lock (_gate)
        {
            if (_data != null)
            {
                return _data;
            }
        }

        Data? loaded = null;
        try
        {
            loaded = SettingsFile.Load(_stateFile, text => JsonSerializer.Deserialize<Data>(text, Json), _log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Downloads tidy: state not read ({ex.Message}); it stays off");
        }

        loaded ??= new Data();
        loaded.Baseline ??= new List<string>();
        loaded.LeaveAlone ??= new List<string>();
        loaded.Planned ??= new List<DownloadsTidyPlanned>();
        loaded.Moves ??= new List<DownloadsTidyMove>();

        // Turned on for another folder (Downloads was moved): what is "new" there is unknown, so it is off again.
        if (loaded.State != DownloadsTidyState.Off && !string.Equals(loaded.Folder, Folder, StringComparison.OrdinalIgnoreCase))
        {
            _log?.Log(LogLevel.Warning, $"Downloads tidy: the Downloads folder changed ({loaded.Folder} to {Folder}); turned off until it is turned on again");
            loaded.State = DownloadsTidyState.Off;
            loaded.Baseline = new List<string>();
            loaded.LeaveAlone = new List<string>();
            loaded.Planned = new List<DownloadsTidyPlanned>();
            loaded.TrialEndsUtc = null;
        }

        // A restore that moved the file back but stopped before saving that: the file is back and was excluded first.
        for (var i = 0; i < loaded.Moves.Count; i++)
        {
            var m = loaded.Moves[i];
            if (m.UndoneUtc == null && loaded.LeaveAlone.Contains(Path.GetFileName(m.SourcePath), StringComparer.OrdinalIgnoreCase)
                && File.Exists(m.SourcePath) && !File.Exists(m.DestinationPath))
            {
                loaded.Moves[i] = m with { UndoneUtc = _clock() };
            }
        }

        lock (_gate)
        {
            return _data ??= loaded;
        }
    }

    /// <summary>Runs after the undo exclusion is saved, before the file is moved back (tests).</summary>
    internal Action? BeforeRestore { get; set; }

    /// <summary>Saves state and log; false (logged) when it could not be saved.</summary>
    private bool Save()
    {
        string text;
        lock (_gate)
        {
            text = JsonSerializer.Serialize(_data ?? new Data(), Json);
        }

        try
        {
            SettingsFile.Save(_stateFile, text);
            _unsaved = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unsaved = true; // tried again on the next look
            _log?.Log(LogLevel.Warning, $"Downloads tidy: state not saved: {ex.Message}");
            return false;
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
            _log?.Log(LogLevel.Warning, $"Downloads tidy: a listener failed: {ex.Message}");
        }
    }

    private static string DefaultDownloadsFolder()
    {
        try
        {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out var ptr) == 0)
            {
                try
                {
                    var path = Marshal.PtrToStringUni(ptr);
                    if (!string.IsNullOrEmpty(path))
                    {
                        return path;
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(ptr);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // not Windows: the usual place
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    private sealed record Observation(long Size, DateTime LastWriteUtc, DateTime Since);

    /// <summary>What is saved.</summary>
    private sealed class Data
    {
        public DownloadsTidyState State { get; set; }

        public string? Folder { get; set; }

        public DateTime? TrialStartedUtc { get; set; }

        public DateTime? TrialEndsUtc { get; set; }

        public bool NoticePosted { get; set; }

        /// <summary>Names in Downloads when it was turned on: never touched.</summary>
        public List<string> Baseline { get; set; } = new();

        /// <summary>Names moved back by undo: never sorted again.</summary>
        public List<string> LeaveAlone { get; set; } = new();

        public List<DownloadsTidyPlanned> Planned { get; set; } = new();

        /// <summary>Oldest first.</summary>
        public List<DownloadsTidyMove> Moves { get; set; } = new();
    }
}
