using System;
using System.Collections.Generic;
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

/// <summary>Timings of <see cref="ContentAutoUpdater"/>; tests use short ones.</summary>
public sealed record ContentAutoUpdateTimings(
    TimeSpan StartDelay,
    TimeSpan Quiet,
    TimeSpan MaxWait,
    TimeSpan SafetyInterval,
    TimeSpan Poll)
{
    /// <summary>A minute after start; 20 s after the last change (at most 2 min of steady change); a full check
    /// every 30 min for changes no watcher saw (offline shares, missed events).</summary>
    public static ContentAutoUpdateTimings Default { get; } = new(
        TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5));
}

/// <summary>
/// Keeps "search inside files" current without a Build click (plan B7, Z1). It watches the indexed folders and,
/// once changes have settled, updates the index in the background: only new and changed files are read. Silent:
/// no window, no question, a log line per update. Waits while on battery, while a build is running, and when no
/// content index exists yet. <c>WINHANCE_CONTENT_AUTOUPDATE=0</c> turns it off.
/// </summary>
public sealed class ContentAutoUpdater : IHostedService, IDisposable
{
    private readonly IContentSearchService _content;
    private readonly ILogService? _log;
    private readonly ContentAutoUpdateTimings _timings;
    private readonly Func<bool> _onBattery;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly ISemanticSearchService? _semantic;
    private readonly object _gate = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly CancellationTokenSource _stop = new();
    private IReadOnlyList<string> _folders = Array.Empty<string>();
    private DateTime? _dirtySince;
    private DateTime _lastChange;
    private DateTime _lastBuild = DateTime.UtcNow;
    private Task? _loop;

    public ContentAutoUpdater(IContentSearchService content, ILogService? log = null, ContentAutoUpdateTimings? timings = null, Func<bool>? onBattery = null, IBackgroundWork? work = null, IAutomaticFeatures? features = null, ISemanticSearchService? semantic = null)
    {
        _features = features;
        _semantic = semantic;
        _work = work;
        _content = content ?? throw new ArgumentNullException(nameof(content));
        _log = log;
        _timings = timings ?? ContentAutoUpdateTimings.Default;
        _onBattery = onBattery ?? OnBattery;
    }

    /// <summary>Updates done since start (for the status page and tests).</summary>
    public int Updates { get; private set; }

    /// <summary>The result of the last update, or null before the first.</summary>
    public ContentBuildResult? LastResult { get; private set; }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_CONTENT_AUTOUPDATE") is not "0";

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
    /// When an update is due: changes have been quiet for <c>quiet</c>, or keep coming for longer than
    /// <c>maxWait</c>; or the safety interval passed. Never on battery or while a build is running.
    /// </summary>
    internal static bool Due(DateTime now, DateTime? dirtySince, DateTime lastChange, DateTime lastBuild, bool onBattery, bool building, ContentAutoUpdateTimings t)
    {
        if (onBattery || building)
        {
            return false;
        }

        if (dirtySince is { } since && (now - lastChange >= t.Quiet || now - since >= t.MaxWait))
        {
            return true;
        }

        return now - lastBuild >= t.SafetyInterval;
    }

    /// <summary>Changes to the index's own files (when an indexed folder holds them) do not count.</summary>
    internal static bool Counts(string changedPath, string indexFile)
    {
        if (string.IsNullOrEmpty(changedPath))
        {
            return false;
        }

        var stem = Path.Combine(Path.GetDirectoryName(indexFile) ?? string.Empty, Path.GetFileNameWithoutExtension(indexFile));
        return !changedPath.StartsWith(stem, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            await RefreshFoldersAsync(ct).ConfigureAwait(false);
            _lastBuild = DateTime.UtcNow;
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
                DateTime? dirtySince;
                DateTime lastChange;
                lock (_gate)
                {
                    (dirtySince, lastChange) = (_dirtySince, _lastChange);
                }

                // Off on the Automatic page: changes are still noted, so the update runs as soon as it is on again.
                if (_work?.IsPaused == true || _features?.IsOn(AutomaticFeatureIds.ContentIndex) == false || !Due(DateTime.UtcNow, dirtySince, lastChange, _lastBuild, _onBattery(), _content.IsBuilding, _timings))
                {
                    continue;
                }

                if (_folders.Count > 0)
                {
                    await UpdateAsync(ct).ConfigureAwait(false);
                }

                _lastBuild = DateTime.UtcNow;
                // A build made by hand meanwhile may have changed the folders.
                await RefreshFoldersAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log?.Log(LogLevel.Warning, "Automatic content index updates are off: the search engine is missing", ex);
        }
        finally
        {
            StopWatching();
        }
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            _dirtySince = null;
        }

        var status = await _content.GetStatusAsync(false, ct).ConfigureAwait(false);
        if (!status.Exists || status.Folders.Count == 0)
        {
            return;
        }

        // Shown in the status strip; Pause there stops it (files read so far are read again next time).
        using var job = _work?.Begin("Updating the inside-files index");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, job?.Paused ?? CancellationToken.None);
        var progress = job == null ? null : BackgroundWork.ContentProgress(job);
        var result = await _content.BuildAsync(status.Folders, status.Ocr, progress, stop.Token).ConfigureAwait(false);
        LastResult = result;
        Updates++;
        if (result.Cancelled && job?.Paused.IsCancellationRequested == true)
        {
            MarkDirty(); // update again after Resume
            return;
        }

        if (result.Ok)
        {
            if (result.Read > 0 || result.Removed > 0)
            {
                _log?.Log(LogLevel.Info, $"Content index updated by itself: {result.Read} file(s) read, {result.Removed} removed, {result.Seconds:0.#} s");
                if (result.Upgraded > 0)
                {
                    _log?.Log(LogLevel.Info, $"Content index from an earlier version: {result.Upgraded:N0} file(s) given word positions, so exact phrases are checked in the index.");
                }
            }

            _features?.Report(AutomaticFeatureIds.ContentIndex, $"Updated: {result.Read:N0} changed file(s) read, {result.Removed:N0} removed, {result.Files:N0} files in the index");

            // Plan D11: changed files get their search-by-meaning vectors too (only when it is on and the model is here).
            if (result.Read > 0 || result.Removed > 0)
            {
                _semantic?.RequestUpdate();
            }
        }
        else if (!result.Cancelled)
        {
            _log?.Log(LogLevel.Warning, $"Automatic content index update failed: {result.Error}");
            _features?.Report(AutomaticFeatureIds.ContentIndex, $"Update failed: {result.Error}");
        }
    }

    private async Task RefreshFoldersAsync(CancellationToken ct)
    {
        var status = await _content.GetStatusAsync(false, ct).ConfigureAwait(false);
        var folders = status.Exists ? status.Folders : Array.Empty<string>();
        if (folders.SequenceEqual(_folders, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }

        StopWatching();
        _folders = folders;
        foreach (var folder in folders)
        {
            try
            {
                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += OnChanged;
                w.Changed += OnChanged;
                w.Deleted += OnChanged;
                w.Renamed += (s, e) => OnChanged(s, e);
                w.Error += (_, _) => MarkDirty(); // too many changes at once: update anyway
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Offline or unsupported (some network shares): the safety interval covers it.
            }
        }
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (Counts(e.FullPath, _content.IndexFilePath))
        {
            MarkDirty();
        }
    }

    private void MarkDirty()
    {
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            _dirtySince ??= now;
            _lastChange = now;
        }
    }

    private void StopWatching()
    {
        foreach (var w in _watchers)
        {
            w.Dispose();
        }

        _watchers.Clear();
    }

    /// <summary>
    /// Safe to call more than once: the app registers this both as itself and as a hosted service, so the container
    /// disposes it twice at exit (the second call threw "The CancellationTokenSource has been disposed").
    /// </summary>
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

    private int _disposed;

    private static bool OnBattery() =>
        GetSystemPowerStatus(out var s) && s.ACLineStatus == 0;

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

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
