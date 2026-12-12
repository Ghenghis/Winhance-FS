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

/// <summary>
/// Watches the assistant proposal queue (plan D8) quietly: no window, no question. A new pending proposal raises one
/// notice, "An assistant proposes N changes", that opens it for review; proposals past their time are marked expired
/// (nothing of theirs can run any more) and decided ones older than a month are removed. Nothing is ever changed
/// here; changes run only when the user approves them in the app. <c>WINHANCE_PROPOSALS_WATCH=0</c> turns it off.
/// </summary>
public sealed class ChangeProposalWatchService : IHostedService, IDisposable
{
    /// <summary>What a notice says it took: nobody watched it arrive, so the notice shows even when Winhance is in front.</summary>
    internal static readonly TimeSpan NoticeElapsed = TimeSpan.FromMinutes(1);

    private readonly ChangeProposalQueue _queue;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly TimeSpan _interval;
    private readonly bool _enabled;
    private readonly CancellationTokenSource _stop = new();
    private readonly IAutomaticFeatures? _features;
    private readonly SemaphoreSlim _checking = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly HashSet<string> _notified = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private Task? _loop;
    private IReadOnlyList<ChangeProposal> _pending = Array.Empty<ChangeProposal>();
    private int _disposed;

    /// <param name="queue">The proposal queue.</param>
    /// <param name="notices">Where the notice goes.</param>
    /// <param name="log">Optional log.</param>
    /// <param name="interval">Between looks when no file event came (expiry); one minute when null.</param>
    /// <param name="enabled">Whether <see cref="StartAsync"/> starts watching; <see cref="Enabled"/> when null.</param>
    public ChangeProposalWatchService(ChangeProposalQueue queue, INoticeService? notices = null, ILogService? log = null, TimeSpan? interval = null, bool? enabled = null, IAutomaticFeatures? features = null)
    {
        _features = features;
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _notices = notices;
        _log = log;
        _interval = interval ?? TimeSpan.FromMinutes(1);
        _enabled = enabled ?? Enabled;
    }

    /// <summary>Raised after a look found the pending proposals changed (on a background thread).</summary>
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether the queue is watched (<c>WINHANCE_PROPOSALS_WATCH=0</c> turns it off).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_PROPOSALS_WATCH") is not "0";

    /// <summary>Gets the queue watched.</summary>
    public IChangeProposalQueue Queue => _queue;

    /// <summary>Gets the proposals waiting for the user after the last look, newest first.</summary>
    public IReadOnlyList<ChangeProposal> Pending => Volatile.Read(ref _pending);

    /// <inheritdoc/>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_enabled && _loop == null)
        {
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
    /// One look at the queue: expires what is past its time, posts one notice per new pending proposal, and returns
    /// the notices posted.
    /// </summary>
    public async Task<IReadOnlyList<Notice>> CheckAsync(CancellationToken cancellationToken = default)
    {
        await _checking.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var expired in _queue.ExpireOld())
            {
                _log?.Log(LogLevel.Info, $"Assistant proposal {expired.Id} expired without a decision; nothing was changed");
            }

            var pending = _queue.List().Where(p => p.State == ProposalState.Pending).ToList();
            var before = Volatile.Read(ref _pending);
            Volatile.Write(ref _pending, pending);
            var posted = new List<Notice>();
            foreach (var proposal in pending.OrderBy(p => p.CreatedUtc))
            {
                if (!_notified.Add(proposal.Id))
                {
                    continue;
                }

                var notice = NoticeFor(proposal);
                _notices?.Post(notice);
                posted.Add(notice);
            }

            if (posted.Count > 0 || !before.Select(p => p.Id).SequenceEqual(pending.Select(p => p.Id)))
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }

            return posted;
        }
        finally
        {
            _checking.Release();
        }
    }

    /// <summary>The notice for a proposal: what is proposed, the assistant's reason, and that nothing runs unapproved.</summary>
    public static Notice NoticeFor(ChangeProposal proposal)
    {
        var n = proposal.Changes.Count;
        var what = proposal.Kind switch
        {
            ProposedChangeKind.Move => n == 1 ? "a move" : $"{n} moves",
            ProposedChangeKind.Rename => n == 1 ? "a rename" : $"{n} renames",
            _ => n == 1 ? "a delete to the Recycle Bin" : $"{n} deletes to the Recycle Bin",
        };
        var reason = string.IsNullOrWhiteSpace(proposal.Reason) ? string.Empty : $"\"{proposal.Reason}\". ";
        return new Notice(
            NoticeKind.AssistantProposal,
            $"An assistant proposes {n} {(n == 1 ? "change" : "changes")}",
            $"{reason}Open to review {what}; nothing changes until you approve.",
            NoticeElapsed)
        {
            OpenInApp = "proposal:" + proposal.Id,
            Items = n,
        };
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _watcher?.Dispose();
        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
            StartWatcher();
            try
            {
                _queue.Prune(); // decided proposals older than a month
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    // The switch on the Automatic page (plan Z17): off, proposals wait in the queue unannounced.
                    if (_features?.IsOn(AutomaticFeatureIds.AssistantProposals) != false)
                    {
                        var raised = await CheckAsync(ct).ConfigureAwait(false);
                        if (raised.Count > 0)
                        {
                            _features?.Report(AutomaticFeatureIds.AssistantProposals, raised.Count == 1 ? "1 proposal waiting for you" : $"{raised.Count} proposals waiting for you");
                        }
                    }

                    if (_watcher == null)
                    {
                        StartWatcher(); // the folder did not exist yet
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Log(LogLevel.Warning, $"Assistant proposals: could not read {_queue.Folder}: {ex.Message}");
                }

                // Woken by a new file, else once a minute (proposals that expire).
                await _wake.WaitAsync(_interval, ct).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false); // a burst of files is one look
                while (_wake.CurrentCount > 0)
                {
                    await _wake.WaitAsync(ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StartWatcher()
    {
        try
        {
            Directory.CreateDirectory(_queue.Folder);
            var watcher = new FileSystemWatcher(_queue.Folder, "*.json")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite,
                IncludeSubdirectories = false,
            };
            FileSystemEventHandler wake = (_, _) => _wake.Release();
            watcher.Created += wake;
            watcher.Changed += wake;
            watcher.Renamed += (_, _) => _wake.Release();
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            _log?.Log(LogLevel.Warning, $"Assistant proposals: could not watch {_queue.Folder}: {ex.Message}");
        }
    }
}
