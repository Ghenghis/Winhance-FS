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

/// <summary>Timings of <see cref="DeletedFileWatchService"/>; tests use short ones.</summary>
/// <param name="StartDelay">After the window is shown, before the first look.</param>
/// <param name="Interval">Between checks.</param>
/// <param name="IdleFor">No keyboard or mouse input for this long counts as idle.</param>
/// <param name="Poll">How often the loop looks whether a check is due.</param>
/// <param name="RetryAfterYield">After giving way to the user's own scan or recovery, wait this long.</param>
public sealed record DeletedFileWatchTimings(TimeSpan StartDelay, TimeSpan Interval, TimeSpan IdleFor, TimeSpan Poll, TimeSpan RetryAfterYield)
{
    /// <summary>Every 4 hours while the PC is idle (3 minutes without input); a list older than 12 hours, or none at
    /// all, is refreshed even while the PC is in use.</summary>
    public static DeletedFileWatchTimings Default { get; } = new(
        TimeSpan.FromMinutes(2), TimeSpan.FromHours(4), TimeSpan.FromMinutes(3), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(15));
}

/// <summary>
/// Z8 Deleted-file safety net. Every few hours, while the PC is idle and not on battery, reads the NTFS drives
/// (read-only) for files deleted in the last <see cref="IDeletedFileWatch.Days"/> days: deletion times come from the
/// drive's change journal, and from the activity log of live index updates for files the journal no longer holds.
/// The result is saved in <c>%LOCALAPPDATA%\Winhance\recently-deleted.json</c>, so it is there at once at the next
/// start. Hidden and silent (no window, no question, a log line per check); never runs while the user's own
/// deleted-file scan or a recovery runs, and gives way when one starts. <c>WINHANCE_DELETED_WATCH=0</c> turns it off.
/// </summary>
public sealed class DeletedFileWatchService : IHostedService, IDeletedFileWatch, IDisposable
{
    /// <summary>Files listed per drive at most (newest deletion first).</summary>
    internal const int PerDrive = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IDeletedFileService _deleted;
    private readonly INexusIndexerService? _activity;
    private readonly ILogService? _log;
    private readonly IBackgroundWork? _work;
    private readonly DeletedFileWatchTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly Func<bool> _onBattery;
    private readonly Func<TimeSpan> _idle;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _saving = new(1, 1);
    private RecentlyDeletedList _list;
    private bool _autoCheck;
    private DateTime? _lastYield;
    private int _shownCount;
    private Task? _loop;
    private int _disposed;

    public DeletedFileWatchService(
        IDeletedFileService deleted,
        INexusIndexerService? activity = null,
        ILogService? log = null,
        string? stateFile = null,
        DeletedFileWatchTimings? timings = null,
        Func<DateTime>? clock = null,
        Func<bool>? onBattery = null,
        Func<TimeSpan>? idle = null,
        IBackgroundWork? work = null)
    {
        _deleted = deleted ?? throw new ArgumentNullException(nameof(deleted));
        _activity = activity;
        _log = log;
        _work = work;
        _timings = timings ?? DeletedFileWatchTimings.Default;
        _clock = clock ?? (() => DateTime.Now);
        _onBattery = onBattery ?? OnBattery;
        _idle = idle ?? IdleTime;
        StateFile = stateFile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "recently-deleted.json");
        (_autoCheck, _list) = Load(StateFile, log);
        _shownCount = InWindow(_list, _clock()).Files.Count;
    }

    /// <summary>Gets <c>WINHANCE_DELETED_WATCH=0</c>: tests and UI sweeps turn the background check off.</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_DELETED_WATCH") is not "0";

    /// <summary>Where the last result is kept.</summary>
    public string StateFile { get; }

    /// <summary>Gets the background loop (tests wait on it).</summary>
    internal Task? Loop => _loop;

    public event EventHandler? Changed;

    public bool AutoCheck
    {
        get
        {
            lock (_gate)
            {
                return _autoCheck;
            }
        }

        set
        {
            lock (_gate)
            {
                if (_autoCheck == value)
                {
                    return;
                }

                _autoCheck = value;
            }

            _log?.Log(LogLevel.Info, value ? "Automatic check of recently deleted files turned on" : "Automatic check of recently deleted files turned off");
            _ = SaveAsync(CancellationToken.None);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public RecentlyDeletedList Current
    {
        get
        {
            RecentlyDeletedList list;
            lock (_gate)
            {
                list = _list;
            }

            return InWindow(list, _clock());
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

    /// <summary>
    /// Whether a check is due: never on battery or while background work is paused, and not again soon after giving
    /// way to the user. Otherwise every <c>Interval</c> while the PC is idle; a list that is missing or three
    /// intervals old is refreshed even while the PC is in use.
    /// </summary>
    internal static bool Due(DateTime now, DateTime? lastChecked, DateTime? lastYield, bool onBattery, bool paused, TimeSpan idle, DeletedFileWatchTimings t)
    {
        if (onBattery || paused)
        {
            return false;
        }

        if (lastYield is { } y && now - y < t.RetryAfterYield && now >= y)
        {
            return false;
        }

        // A check time in the future means the clock was set back: check again.
        if (lastChecked is not { } last || last > now || now - last >= t.Interval * 3)
        {
            return true;
        }

        return now - last >= t.Interval && idle >= t.IdleFor;
    }

    /// <summary>
    /// Joins what the drives report with the activity log's deletions, by path: a file the change journal did not
    /// date gets the time of the latest deletion of its path that is not before its last change. Then keeps files
    /// deleted at or after <paramref name="since"/> (and those whose time is still unknown), newest deletion first,
    /// undated files last (newest change first).
    /// </summary>
    internal static IReadOnlyList<RecentlyDeletedFile> Combine(IEnumerable<RecentlyDeletedFile> found, IReadOnlyList<NexusActivity> activity, DateTime since)
    {
        var deletions = activity
            .Where(e => e.Kind == NexusActivityKind.Deleted && !e.IsFolder && !string.IsNullOrEmpty(e.Path))
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(e => e.Time).OrderByDescending(t => t).ToList(), StringComparer.OrdinalIgnoreCase);
        return found
            .Select(f =>
            {
                if (f.File.Deleted != null || !f.File.FolderKnown || !deletions.TryGetValue(f.File.Path, out var times))
                {
                    return f;
                }

                // A file cannot be deleted before it last changed (a minute of slack for clock rounding).
                var time = times.FirstOrDefault(t => f.File.Modified is not { } m || t >= m.AddMinutes(-1));
                return time == default ? f : f with { File = f.File with { Deleted = time } };
            })
            .Where(f => f.File.Deleted is not { } t || t >= since)
            .OrderByDescending(f => f.File.Deleted.HasValue)
            .ThenByDescending(f => f.File.Deleted)
            .ThenByDescending(f => f.File.Modified)
            .ThenBy(f => f.File.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The list without files deleted more than <see cref="IDeletedFileWatch.Days"/> days before <paramref name="now"/>.
    /// Files whose time is unknown are kept while the last read of their drive that found them is that recent.
    /// </summary>
    internal static RecentlyDeletedList InWindow(RecentlyDeletedList list, DateTime now)
    {
        var since = now.AddDays(-IDeletedFileWatch.Days);
        var files = list.Files.Where(f => f.File.Deleted is { } t ? t >= since : (f.Seen ?? list.Checked) is { } seen && seen >= since).ToList();
        return files.Count == list.Files.Count ? list : list with { Files = files };
    }

    /// <summary>Tells listeners when files aged out of the last days since the list was last shown (nothing is read:
    /// runs on battery and while paused too).</summary>
    internal void AnnounceExpired()
    {
        var count = Current.Files.Count;
        int before;
        lock (_gate)
        {
            before = _shownCount;
            _shownCount = count;
        }

        if (count != before)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Reads every scannable drive once and replaces the list. Gives way (and keeps the previous list) when the
    /// user's own deleted-file scan or a recovery runs or starts.
    /// </summary>
    internal async Task<RefreshOutcome> RefreshAsync(CancellationToken ct)
    {
        var started = _clock();
        var since = started.AddDays(-IDeletedFileWatch.Days);
        var previous = Current;
        var found = new List<RecentlyDeletedFile>();
        var problems = new List<string>();
        var read = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var drives = _deleted.ScannableDrives();
        foreach (var drive in drives)
        {
            ct.ThrowIfCancellationRequested();
            var options = new DeletedFileScanOptions
            {
                Limit = PerDrive,
                IncludeOverwritten = true, // listed with "no chance", so nobody wonders where a file went
                DeletedSince = since,
                MyFilesOnly = true,
                Background = true,
            };
            var scan = await _deleted.ScanAsync(drive, options, null, ct).ConfigureAwait(false);
            if (scan.Busy)
            {
                lock (_gate)
                {
                    _lastYield = _clock();
                }

                _log?.Log(LogLevel.Info, "Recently deleted files: the check gave way to a deleted-file scan or recovery and will run later");
                return RefreshOutcome.Yielded;
            }

            if (!scan.Success)
            {
                problems.Add($"{drive} {scan.Error}");
                continue;
            }

            read.Add(drive);
            found.AddRange(scan.Files.Select(f => new RecentlyDeletedFile(drive, f)));
        }

        // Drives not read this time (unplugged, or an error) keep what the last check found on them, with when that was.
        found.AddRange(previous.Files.Where(f => !read.Contains(f.Drive)).Select(f => f.Seen == null && previous.Checked != null ? f with { Seen = previous.Checked } : f));
        var activity = found.Any(f => f.File.Deleted == null) ? await DeletionsAsync(since, ct).ConfigureAwait(false) : Array.Empty<NexusActivity>();
        var list = new RecentlyDeletedList(started, Combine(found, activity, since)) { Problems = problems };
        lock (_gate)
        {
            _list = list;
            _shownCount = InWindow(list, _clock()).Files.Count;
        }

        // The list is in use from here: saved and announced even when Pause comes now.
        await SaveAsync(CancellationToken.None).ConfigureAwait(false);
        _log?.Log(LogLevel.Info, $"Recently deleted files checked: {list.Files.Count} file(s) deleted in the last {IDeletedFileWatch.Days} days on {read.Count} drive(s)"
            + (problems.Count > 0 ? $"; not read: {string.Join("; ", problems)}" : string.Empty));
        Changed?.Invoke(this, EventArgs.Empty);
        return RefreshOutcome.Done;
    }

    /// <summary>What a refresh did.</summary>
    internal enum RefreshOutcome
    {
        Done,
        Yielded,
    }

    private async Task<IReadOnlyList<NexusActivity>> DeletionsAsync(DateTime since, CancellationToken ct)
    {
        if (_activity is not { IsAvailable: true })
        {
            return Array.Empty<NexusActivity>();
        }

        try
        {
            var report = await _activity.GetActivityAsync(
                new NexusActivityQuery { Since = since, Kinds = new[] { NexusActivityKind.Deleted }, MyFilesOnly = false, Limit = 10_000 },
                ct).ConfigureAwait(false);
            return report.Events;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or JsonException)
        {
            _log?.Log(LogLevel.Warning, "Recently deleted files: the activity log could not be read", ex);
            return Array.Empty<NexusActivity>();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                AnnounceExpired();
                DateTime? lastYield;
                lock (_gate)
                {
                    lastYield = _lastYield;
                }

                if (AutoCheck && Due(_clock(), Current.Checked, lastYield, _onBattery(), _work?.IsPaused == true, _idle(), _timings))
                {
                    await CheckOnceAsync(ct).ConfigureAwait(false);
                }

                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log?.Log(LogLevel.Warning, "The automatic check of recently deleted files is off: the search engine is missing", ex);
        }
    }

    private async Task CheckOnceAsync(CancellationToken ct)
    {
        // Shown in the status strip; Pause there stops it, and it runs again after Resume.
        using var job = _work?.Begin("Checking for recently deleted files");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, job?.Paused ?? CancellationToken.None);
        try
        {
            await RefreshAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            lock (_gate)
            {
                _lastYield = _clock();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not DllNotFoundException and not EntryPointNotFoundException)
        {
            // Tried again later, like after giving way; an engine that is missing ends the loop (logged there).
            lock (_gate)
            {
                _lastYield = _clock();
            }

            _log?.Log(LogLevel.Warning, "The automatic check of recently deleted files failed", ex);
        }
    }

    private async Task SaveAsync(CancellationToken ct)
    {
        await _saving.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            WatchState state;
            lock (_gate)
            {
                state = new WatchState(_autoCheck, _list.Checked, _list.Files.ToList(), _list.Problems.ToList());
            }

            await SettingsFile.SaveAsync(StateFile, JsonSerializer.Serialize(state, Json), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"The list of recently deleted files could not be saved to {StateFile}", ex);
        }
        finally
        {
            _saving.Release();
        }
    }

    /// <summary>The saved state; a damaged file is set aside and the last good copy used (see <see cref="SettingsFile"/>).</summary>
    private static (bool AutoCheck, RecentlyDeletedList List) Load(string path, ILogService? log)
    {
        try
        {
            var state = SettingsFile.Load(path, Parse, log);
            return state == null
                ? (true, RecentlyDeletedList.Empty)
                : (state.AutoCheck, new RecentlyDeletedList(state.Checked, state.Files) { Problems = state.Problems ?? new List<string>() });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Log(LogLevel.Warning, $"The list of recently deleted files could not be read from {path}", ex);
            return (true, RecentlyDeletedList.Empty);
        }
    }

    /// <summary>Text to state; null (damaged) when it holds no list or a file without a drive or path.</summary>
    internal static WatchState? Parse(string text)
    {
        var state = JsonSerializer.Deserialize<WatchState>(text, Json);
        if (state?.Files == null || state.Files.Any(f => f?.File == null || string.IsNullOrEmpty(f.Drive) || string.IsNullOrEmpty(f.File.Path)))
        {
            return null;
        }

        return state;
    }

    /// <summary>What is saved.</summary>
    internal sealed record WatchState(bool AutoCheck, DateTime? Checked, List<RecentlyDeletedFile> Files, List<string>? Problems);

    /// <summary>Safe to call more than once (registered both as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
    }

    private static bool OnBattery() =>
        GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;

    /// <summary>Time since the last keyboard or mouse input in this session.</summary>
    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
