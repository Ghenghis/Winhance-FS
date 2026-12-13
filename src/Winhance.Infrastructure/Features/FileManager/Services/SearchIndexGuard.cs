using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// 2.0 (plan B8, Z4): shortly after the app starts, loads the saved file-name index in the background, so search
/// is ready and live updates run before anyone opens the Search tab. Loading is the self-check: the file's
/// checksum is verified, half-written files are removed, and a damaged index is set aside and built again,
/// all without a window or a question. Then the same for the search-inside-files index: a half-written file is
/// removed, and a damaged one is set aside and built again from the folders it names.
/// <c>WINHANCE_INDEX_GUARD=0</c> turns it off.
/// </summary>
public sealed class SearchIndexGuard : IHostedService, IDisposable
{
    private readonly INexusIndexerService _index;
    private readonly IContentSearchService? _content;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly ILogService? _log;
    private readonly TimeSpan _startDelay;
    private readonly CancellationTokenSource _stop = new();
    private Task? _run;

    public SearchIndexGuard(INexusIndexerService index, ILogService? log, TimeSpan? startDelay = null, IContentSearchService? content = null, IBackgroundWork? work = null, IAutomaticFeatures? features = null)
    {
        _features = features;
        _work = work;
        _index = index;
        _content = content;
        _log = log;
        _startDelay = startDelay ?? TimeSpan.FromSeconds(8);
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_INDEX_GUARD") is not "0";

    /// <summary>Gets the background check (tests wait on it).</summary>
    internal Task? Run => _run;

    /// <summary>Gets the rebuild of a damaged content index, when one was started (tests wait on it).</summary>
    internal Task<ContentBuildResult>? ContentRepair { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled && _run == null)
        {
            _run = Task.Run(() => CheckAsync(_stop.Token));
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        return Task.CompletedTask;
    }

    public void Dispose() => _stop.Dispose();

    private async Task CheckAsync(CancellationToken ct)
    {
        try
        {
            // After the main window is up (start-up stays quick; the strip can show the work), then the delay.
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_startDelay, ct).ConfigureAwait(false);
            if (_work != null)
            {
                await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_features?.IsOn(AutomaticFeatureIds.IndexGuard) == false)
        {
            _log?.Log(LogLevel.Info, "Index self-check at start is off on the Automatic page.");
            return;
        }

        var name = await CheckNameIndexAsync(ct).ConfigureAwait(false);
        var content = await CheckContentIndexAsync(ct).ConfigureAwait(false);
        _features?.Report(AutomaticFeatureIds.IndexGuard, $"File-name index: {name}. Inside-files index: {content}.");
    }

    /// <summary>Checks the inside-files index and says what it found, in a few words.</summary>
    private async Task<string> CheckContentIndexAsync(CancellationToken ct)
    {
        if (_content == null)
        {
            return "not used";
        }

        try
        {
            var check = await _content.CheckIndexAsync(setAside: true, ct).ConfigureAwait(false);
            if (check.TempBytesRemoved > 0)
            {
                _log?.Log(LogLevel.Info, $"Removed a half-written content index file ({check.TempBytesRemoved:N0} bytes) from a save that never finished.");
            }

            if (!check.IsDamaged)
            {
                if (check.Upgrade != null)
                {
                    _log?.Log(LogLevel.Info, $"Content index check at start: {check.Upgrade}.");
                    return "fine (from an earlier version: its next update adds word positions for exact phrases)";
                }

                return check.TempBytesRemoved > 0 ? "fine (a half-written copy was removed)" : "fine";
            }

            _log?.Log(LogLevel.Warning, $"Content index check at start: {check.Error}. Moved to {check.MovedTo}.");
            if (check.MovedTo == null || check.Folders.Count == 0)
            {
                return "damaged; set aside";
            }

            ContentRepair = RebuildContentAsync(check, ct);
            var result = await ContentRepair.ConfigureAwait(false);
            _log?.Log(
                result.Ok ? LogLevel.Info : LogLevel.Warning,
                result.Ok
                    ? $"Content index built again after damage: {result.Files:N0} files, {result.Seconds:0.#} s."
                    : $"Content index could not be built again: {result.Error}");
            return result.Ok ? "damaged; built again" : "damaged; could not be built again";
        }
        catch (OperationCanceledException)
        {
            return "check stopped";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Content index check at start failed: {ex.Message}");
            return "check failed";
        }
    }

    /// <summary>Builds a damaged content index again, shown in the status strip. Pause stops it; it starts over
    /// after Resume (the index was set aside, so nothing else would build it).</summary>
    private async Task<ContentBuildResult> RebuildContentAsync(ContentIndexCheck check, CancellationToken ct)
    {
        while (true)
        {
            using var job = _work?.Begin("Rebuilding the inside-files index (the saved one was damaged)");
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, job?.Paused ?? CancellationToken.None);
            var progress = job == null ? null : BackgroundWork.ContentProgress(job);
            var result = await _content!.BuildAsync(check.Folders, check.Ocr, progress, stop.Token).ConfigureAwait(false);
            if (!(result.Cancelled && job?.Paused.IsCancellationRequested == true))
            {
                return result;
            }

            job?.Dispose();
            await _work!.WaitWhilePausedAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Checks and loads the file-name index and says what it found, in a few words.</summary>
    private async Task<string> CheckNameIndexAsync(CancellationToken ct)
    {
        try
        {
            if (!_index.IsAvailable)
            {
                return "engine missing";
            }

            if (_index.HasIndex || _index.IsBuilding)
            {
                return "already in use";
            }

            // Loading cleans up and repairs even when there is no index file left (only half-written ones).
            var info = await _index.LoadSavedIndexAsync(ct).ConfigureAwait(false);
            if (info != null)
            {
                _log?.Log(LogLevel.Info, $"Search index checked and loaded at start: {info.Entries:N0} items.");
                return $"fine, {info.Entries:N0} items";
            }

            if (_index.RepairNote is { } note)
            {
                _log?.Log(LogLevel.Warning, note);
                return "damaged; set aside to be built again";
            }

            return "none built yet";
        }
        catch (OperationCanceledException)
        {
            return "check stopped";
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Search index check at start failed: {ex.Message}");
            return "check failed";
        }
    }
}
