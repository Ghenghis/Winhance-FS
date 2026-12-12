using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="SavedSearchAlertService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the window is shown before the first check.</param>
/// <param name="Interval">Between checks.</param>
public sealed record SavedSearchAlertTimings(TimeSpan StartDelay, TimeSpan Interval)
{
    /// <summary>First check a minute after start, then once a minute.</summary>
    public static SavedSearchAlertTimings Default { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
}

/// <summary>
/// Saved-search alerts (plan D13): "tell me when a file matching X appears". Once a minute, the files that appeared
/// since the last check (created, renamed or moved, as the Activity feed of live index updates records them) are
/// matched against each saved search whose alert the user turned on, with the file-name search's own rules. A search
/// with new matches raises one notice naming the newest file (and how many more there are). Quiet: no window, no
/// question; nothing is done to the files. Only files that appear while Winhance runs are reported, and only on drives
/// kept up to date by live updates. <c>WINHANCE_SEARCH_ALERTS=0</c> turns it off.
/// </summary>
public sealed class SavedSearchAlertService : IHostedService, IDisposable
{
    /// <summary>At most this many new files are looked at per check (the newest).</summary>
    public const int MaxFilesPerCheck = 2000;

    /// <summary>What a notice says it took: work nobody watched, so the notice bar shows it even when Winhance is in
    /// front.</summary>
    internal static readonly TimeSpan NoticeElapsed = TimeSpan.FromMinutes(1);

    private static readonly NexusActivityKind[] Appeared = { NexusActivityKind.Created, NexusActivityKind.Renamed, NexusActivityKind.Moved };

    private readonly ISavedSearchStore _store;
    private readonly INexusIndexerService? _index;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly SavedSearchAlertTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly Func<string, bool> _exists;
    private readonly bool _enabled;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _checking = new(1, 1);
    // Files already reported or looked at (path and time of the change), so a change is never reported twice.
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    // Queries the engine did not understand, logged once each.
    private readonly HashSet<string> _badQueries = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _since;
    private bool _engineMissing;
    private Task? _loop;
    private int _disposed;

    /// <param name="store">The saved searches and their alert switches.</param>
    /// <param name="index">The file-name engine: its Activity feed lists new files and it matches them to queries.</param>
    /// <param name="clock">Local time now (tests).</param>
    /// <param name="exists">Whether a file still exists (tests); a file already gone is not reported.</param>
    /// <param name="enabled">Whether <see cref="StartAsync"/> starts checking; <see cref="Enabled"/> when null.</param>
    public SavedSearchAlertService(
        ISavedSearchStore store,
        INexusIndexerService? index = null,
        INoticeService? notices = null,
        ILogService? log = null,
        SavedSearchAlertTimings? timings = null,
        IBackgroundWork? work = null,
        Func<DateTime>? clock = null,
        Func<string, bool>? exists = null,
        bool? enabled = null,
        IAutomaticFeatures? features = null)
    {
        _features = features;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _index = index;
        _notices = notices;
        _log = log;
        _work = work;
        _timings = timings ?? SavedSearchAlertTimings.Default;
        _clock = clock ?? (() => DateTime.Now);
        _exists = exists ?? File.Exists;
        _enabled = enabled ?? Enabled;
        _since = _clock();
    }

    /// <summary>Gets a value indicating whether alerts are checked (<c>WINHANCE_SEARCH_ALERTS=0</c> turns them off).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_SEARCH_ALERTS") is not "0";

    /// <summary>Gets the background loop (tests).</summary>
    internal Task? Loop => _loop;

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_enabled && _loop == null)
        {
            _since = _clock(); // files that appeared before Winhance started are not reported
            _loop = Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc/>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    /// <summary>
    /// One check: the files that appeared since the last check, matched against every saved search whose alert is on.
    /// Posts one notice per search with new matches and returns those notices.
    /// </summary>
    public async Task<IReadOnlyList<Notice>> CheckAsync(CancellationToken cancellationToken = default)
    {
        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CheckCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _checking.Release();
        }
    }

    private async Task<IReadOnlyList<Notice>> CheckCoreAsync(CancellationToken ct)
    {
        var now = _clock();
        var searches = _store.All.Where(s => s.Alert).ToList();
        if (searches.Count == 0 || _index is not { IsAvailable: true } || _engineMissing)
        {
            _since = now; // nothing to tell: what appeared meanwhile is not reported later either
            return Array.Empty<Notice>();
        }

        if (_work?.IsPaused == true)
        {
            return Array.Empty<Notice>(); // the user paused background work: checked once it resumes
        }

        // Change times are whole seconds: look a little further back and skip what was already seen.
        var report = await _index.GetActivityAsync(
            new NexusActivityQuery
            {
                Since = _since.AddSeconds(-2),
                Kinds = Appeared,
                MyFilesOnly = true,
                IncludeFolders = false,
                Limit = MaxFilesPerCheck,
            },
            ct).ConfigureAwait(false);
        _since = now;
        if (_seen.Count > 50_000)
        {
            _seen.Clear();
        }

        var files = report.Events
            .Where(e => !e.IsFolder && _seen.Add($"{e.Path}|{e.Time.Ticks}") && _exists(e.Path))
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First()) // newest first
            .ToList();
        if (files.Count == 0)
        {
            return Array.Empty<Notice>();
        }

        var items = files.Select(f => new NexusMatchItem(f.Path, false, f.Size, f.Time)).ToList();
        var posted = new List<Notice>();
        foreach (var search in searches)
        {
            IReadOnlyList<int> matches;
            try
            {
                matches = await _index.MatchAsync(search.Query, items, ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                if (_badQueries.Add(search.Query))
                {
                    _log?.Log(LogLevel.Warning, $"Saved search alert for \"{search.Name}\" skipped: {ex.Message}");
                }

                continue;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _engineMissing = true;
                _log?.Log(LogLevel.Warning, $"Saved search alerts are off: the search engine cannot match files ({ex.Message})");
                break;
            }

            var hits = matches.Where(i => i >= 0 && i < files.Count).Select(i => files[i]).ToList();
            if (hits.Count == 0)
            {
                continue;
            }

            var notice = Describe(search, hits);
            posted.Add(notice);
            _log?.Log(LogLevel.Info, $"Saved search \"{search.Name}\": {hits.Count} new matching file(s), newest {hits[0].Path}");
            _notices?.Post(notice);
        }

        return posted;
    }

    /// <summary>The notice for new files (newest first) that match a saved search.</summary>
    internal static Notice Describe(SavedSearch search, IReadOnlyList<NexusActivity> hits)
    {
        var newest = hits[0];
        var folder = Path.GetDirectoryName(newest.Path) ?? string.Empty;
        var more = hits.Count - 1;
        var message = more == 0
            ? $"{newest.Name} in {folder}"
            : $"{newest.Name} in {folder}, and {more} more file{(more == 1 ? string.Empty : "s")}";
        return new Notice(NoticeKind.SavedSearchMatch, $"New file matches \"{search.Name}\"", message, NoticeElapsed)
        {
            OpenPath = newest.Path,
            Items = hits.Count,
        };
    }

    private async Task RunAsync(CancellationToken stop)
    {
        try
        {
            await Task.Delay(_timings.StartDelay, stop).ConfigureAwait(false);
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    // The switch on the Automatic page (plan Z17): off, no check and no notice.
                    if (_features?.IsOn(AutomaticFeatureIds.SearchAlerts) != false)
                    {
                        var raised = await CheckAsync(stop).ConfigureAwait(false);
                        if (raised.Count > 0)
                        {
                            _features?.Report(AutomaticFeatureIds.SearchAlerts, raised.Count == 1 ? "1 new file matched a saved search" : $"{raised.Count} saved searches had new matching files");
                        }
                    }
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log?.Log(LogLevel.Warning, $"Saved search alerts: the check failed: {ex.Message}");
                }

                await Task.Delay(_timings.Interval, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
        _checking.Dispose();
    }
}
