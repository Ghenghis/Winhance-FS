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
/// all without a window or a question. <c>WINHANCE_INDEX_GUARD=0</c> turns it off.
/// </summary>
public sealed class SearchIndexGuard : IHostedService, IDisposable
{
    private readonly INexusIndexerService _index;
    private readonly ILogService? _log;
    private readonly TimeSpan _startDelay;
    private readonly CancellationTokenSource _stop = new();
    private Task? _run;

    public SearchIndexGuard(INexusIndexerService index, ILogService? log, TimeSpan? startDelay = null)
    {
        _index = index;
        _log = log;
        _startDelay = startDelay ?? TimeSpan.FromSeconds(8);
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_INDEX_GUARD") is not "0";

    /// <summary>Gets the background check (tests wait on it).</summary>
    internal Task? Run => _run;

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
            await Task.Delay(_startDelay, ct).ConfigureAwait(false);
            if (!_index.IsAvailable || _index.HasIndex || _index.IsBuilding)
            {
                return;
            }

            // Loading cleans up and repairs even when there is no index file left (only half-written ones).
            var info = await _index.LoadSavedIndexAsync(ct).ConfigureAwait(false);
            if (info != null)
            {
                _log?.Log(LogLevel.Info, $"Search index checked and loaded at start: {info.Entries:N0} items.");
            }
            else if (_index.RepairNote is { } note)
            {
                _log?.Log(LogLevel.Warning, note);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Search index check at start failed: {ex.Message}");
        }
    }
}
