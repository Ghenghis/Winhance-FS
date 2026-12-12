using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="SpaceWatchService"/>; tests use short ones.</summary>
public sealed record SpaceWatchTimings(TimeSpan StartDelay, TimeSpan Interval)
{
    /// <summary>Two minutes after start, then every 30 minutes.</summary>
    public static SpaceWatchTimings Default { get; } = new(TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30));
}

/// <summary>A fixed drive's space now.</summary>
public readonly record struct DriveReading(string Root, long Free, long Total);

/// <summary>
/// Space watch (2.1, plan Z5, H11, H7). Windows warns only when a drive is already full; this says days before.
/// Every 30 minutes while the app runs it reads the free space of every fixed drive (a cheap call, no disk scan),
/// keeps 30 days of readings (<see cref="SpaceHistory"/>), and forecasts when each drive will be full
/// (<see cref="SpaceTrend"/>). From the Activity log of the live NTFS index it finds folders that grew 5 GB or more in
/// the last 24 hours and the files that did it (<see cref="FolderGrowthFinder"/>); without live updates that part
/// stays empty, quietly. Results are shown in Space Recovery → Drive Atlas; a notice is posted when a drive will be
/// full within a week or a folder grew fast, at most once a day per drive and per folder. No window, no question,
/// nothing is changed. <c>WINHANCE_SPACE_WATCH=0</c> turns it off.
/// </summary>
public sealed class SpaceWatchService : ISpaceWatchService, IHostedService, IDisposable
{
    /// <summary>A drive that will be full within this many days gets a notice.</summary>
    public const double WarnWithinDays = 7;

    /// <summary>"Grew fast" looks at this period.</summary>
    public static readonly TimeSpan GrowthPeriod = TimeSpan.FromDays(1);

    /// <summary>Activity read before the period, for the sizes files had when it began.</summary>
    private static readonly TimeSpan SizesFrom = TimeSpan.FromDays(7);

    private readonly INexusIndexerService? _index;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly SpaceWatchTimings _timings;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly string _historyPath;
    private readonly Func<IReadOnlyList<DriveReading>> _readDrives;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private SpaceHistory? _history;
    private bool _activityProblemLogged;
    private Task? _loop;
    private int _disposed;

    public SpaceWatchService(
        INexusIndexerService? index,
        INoticeService? notices,
        ILogService? log = null,
        SpaceWatchTimings? timings = null,
        IBackgroundWork? work = null,
        string? historyPath = null,
        Func<IReadOnlyList<DriveReading>>? readDrives = null,
        Func<DateTime>? utcNow = null,
        IAutomaticFeatures? features = null)
    {
        _features = features;
        _index = index;
        _notices = notices;
        _log = log;
        _timings = timings ?? SpaceWatchTimings.Default;
        _work = work;
        _historyPath = historyPath ?? SpaceHistory.DefaultPath;
        _readDrives = readDrives ?? ReadFixedDrives;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_SPACE_WATCH") is not "0";

    public SpaceWatchReport Current { get; private set; } = SpaceWatchReport.Empty;

    public event EventHandler? Changed;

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
                    if (_features?.IsOn(AutomaticFeatureIds.SpaceWatch) != false)
                    {
                        await CheckNowAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A background job never shows an error; the next check tries again.
                    _log?.Log(LogLevel.Warning, $"Space watch: check failed: {ex.Message}");
                }

                await Task.Delay(_timings.Interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    public async Task<SpaceWatchReport> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var report = await Task.Run(() => CheckAsync(cancellationToken), cancellationToken).ConfigureAwait(false);
            Current = report;
            Changed?.Invoke(this, EventArgs.Empty);
            return report;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>A copy of the free-space readings kept (30 days), per drive root, oldest first (the weekly report
    /// reads it). Waits for a check that is running.</summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>> ReadHistoryAsync(CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var history = _history ??= SpaceHistory.Load(_historyPath, _log);
            return history.Drives.ToDictionary(d => d.Key, d => (IReadOnlyList<SpaceSample>)d.Value.ToList(), StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<SpaceWatchReport> CheckAsync(CancellationToken ct)
    {
        var now = _utcNow();
        var history = _history ??= SpaceHistory.Load(_historyPath, _log);
        var drives = _readDrives();
        foreach (var d in drives)
        {
            history.Add(d.Root, new SpaceSample(now, d.Free, d.Total));
        }

        history.Prune(now);
        var trends = drives
            .Select(d => SpaceTrend.Fit(d.Root, history.Drives.TryGetValue(d.Root, out var list) ? list : new List<SpaceSample>()))
            .OrderBy(t => t.Root, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var (available, files) = await ReadGrowthAsync(now, ct).ConfigureAwait(false);
        var folders = FolderGrowthFinder.FastFolders(files);

        foreach (var trend in trends.Where(IsRunningOut))
        {
            var key = SpaceHistory.DriveKey(trend.Root);
            if (history.MayNotify(key, now))
            {
                history.MarkNotified(key, now);
                Post(RunningOutNotice(trend, files));
            }
        }

        foreach (var folder in folders)
        {
            var key = SpaceHistory.FolderKey(folder.Folder);
            if (history.MayNotify(key, now))
            {
                history.MarkNotified(key, now);
                Post(GrewFastNotice(folder));
            }
        }

        try
        {
            history.Save(_historyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; the next check writes it.
            _log?.Log(LogLevel.Warning, $"Space watch: could not save the history: {ex.Message}");
        }

        return new SpaceWatchReport(trends, folders, available, now);
    }

    /// <summary>One line for the Automatic page: each drive's forecast and the folders that grew fast.</summary>
    public static string Summary(SpaceWatchReport report)
    {
        var drives = string.Join(", ", report.Drives.Select(d => $"{d.Root.TrimEnd('\\')} " + d.State switch
        {
            SpaceTrendState.Filling when d.DaysToFull is { } days => $"full in about {Math.Max(1, Math.Round(days))} days",
            SpaceTrendState.Filling => "filling",
            SpaceTrendState.Freeing => "freeing space",
            SpaceTrendState.Steady => "steady",
            _ => "learning",
        }));
        var folders = report.GrewFast.Count switch
        {
            0 => "",
            1 => "; 1 folder grew fast",
            var n => $"; {n} folders grew fast",
        };
        return (drives.Length == 0 ? "No fixed drives" : drives) + folders;
    }

    /// <summary>A drive worth a notice: filling, and full within a week at that rate.</summary>
    internal static bool IsRunningOut(DriveTrend trend) =>
        trend.State == SpaceTrendState.Filling && trend.DaysToFull is { } days && days <= WarnWithinDays;

    /// <summary>Per-file growth in the last day from the Activity log; empty (and false) without one.</summary>
    private async Task<(bool Available, IReadOnlyList<GrownFile> Files)> ReadGrowthAsync(DateTime utcNow, CancellationToken ct)
    {
        if (_index is not { IsAvailable: true })
        {
            return (false, Array.Empty<GrownFile>());
        }

        try
        {
            // Activity times are local.
            var localNow = DateTime.SpecifyKind(utcNow, DateTimeKind.Utc).ToLocalTime();
            var report = await _index.GetActivityAsync(
                new NexusActivityQuery { Since = localNow - SizesFrom, MyFilesOnly = true, Limit = 10_000 },
                ct).ConfigureAwait(false);
            var available = report.Live || report.Oldest != null;
            return (available, FolderGrowthFinder.GrownFiles(report.Events, localNow - GrowthPeriod));
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or JsonException or KeyNotFoundException)
        {
            if (!_activityProblemLogged)
            {
                _activityProblemLogged = true;
                _log?.Log(LogLevel.Info, $"Space watch: the Activity log cannot be read, so fast-growing folders are not named: {ex.Message}");
            }

            return (false, Array.Empty<GrownFile>());
        }
    }

    private void Post(Notice notice)
    {
        _log?.Log(LogLevel.Info, $"Space watch: {notice.Title}. {notice.Message}");
        _notices?.Post(notice);
    }

    /// <summary>"C: will be full in about 4 days": the rate, what is left, and the files that grew most on it today.</summary>
    internal static Notice RunningOutNotice(DriveTrend trend, IReadOnlyList<GrownFile> files)
    {
        var drive = trend.Root.TrimEnd('\\');
        var days = trend.DaysToFull ?? 0;
        var when = days < 1 ? "within a day" : days < 1.5 ? "in about a day" : $"in about {Math.Round(days):0} days";
        var onDrive = files.Where(f => f.Grown > 0 && f.Path.StartsWith(trend.Root, StringComparison.OrdinalIgnoreCase)).Take(3).ToList();
        var message = $"Free space on {drive} falls about {Size((long)trend.BytesPerDay)} a day; {Size(trend.Free)} is left.";
        if (onDrive.Count > 0)
        {
            message += " Grew most today: " + string.Join(", ", onDrive.Select(f => $"{f.Name} ({Size(f.Grown)})")) + ".";
        }

        message += " Space Recovery shows more.";
        return new Notice(NoticeKind.SpaceRunningOut, $"{drive} will be full {when}", message, GrowthPeriod)
        {
            OpenPath = onDrive.Count > 0 ? onDrive[0].Path : trend.Root,
        };
    }

    /// <summary>"Downloads grew 12 GB today", naming the largest files.</summary>
    internal static Notice GrewFastNotice(FolderGrowth folder)
    {
        var name = Path.GetFileName(folder.Folder.TrimEnd('\\'));
        var message = $"{folder.Folder} grew {Size(folder.Grown)} in the last 24 hours.";
        if (folder.Files.Count > 0)
        {
            message += " Largest: " + string.Join(", ", folder.Files.Take(3).Select(f => $"{f.Name} ({Size(f.Grown)})")) + ".";
        }

        return new Notice(NoticeKind.FolderGrewFast, $"{(name.Length > 0 ? name : folder.Folder)} grew {Size(folder.Grown)} today", message, GrowthPeriod)
        {
            OpenPath = folder.Folder,
        };
    }

    /// <summary>"12.3 GB", "850 MB".</summary>
    internal static string Size(long bytes)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double value = Math.Abs(bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        var text = unit == 0 ? value.ToString("0", CultureInfo.CurrentCulture) : value.ToString(value < 10 ? "0.#" : "0", CultureInfo.CurrentCulture);
        return $"{(bytes < 0 ? "-" : string.Empty)}{text} {units[unit]}";
    }

    /// <summary>Every fixed drive that is ready, with its free space (for the user, quotas included) and size.</summary>
    private static IReadOnlyList<DriveReading> ReadFixedDrives()
    {
        var drives = new List<DriveReading>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType == DriveType.Fixed && d.IsReady && d.TotalSize > 0)
                {
                    drives.Add(new DriveReading(d.RootDirectory.FullName, d.AvailableFreeSpace, d.TotalSize));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that went away or is locked (BitLocker): skipped this time.
            }
        }

        return drives;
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
}
