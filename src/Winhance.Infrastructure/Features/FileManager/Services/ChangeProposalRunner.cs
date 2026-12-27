using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Runs what the user approved of an assistant proposal (plan D8, see <see cref="IChangeProposalRunner"/>). Only the
/// ticked items run, each checked again first (it may have changed since it was proposed). Moves and deletes go
/// through the File Browser's own <see cref="IFileTransferService"/> (never overwrites: a name taken since is skipped;
/// deletes only go to the Recycle Bin); renames are the File Browser's rename. Everything done is one entry in the
/// File Browser's undo history (Ctrl+Z there undoes it too). The result is written back to the proposal so the
/// assistant can read it (<c>proposal_status</c>).
/// </summary>
public sealed class ChangeProposalRunner : IChangeProposalRunner
{
    private readonly IChangeProposalQueue _queue;
    private readonly IFileTransferService _transfers;
    private readonly IFileUndoService _undo;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _utcNow;
    private readonly IVolumeGuard? _guard;
    private readonly SemaphoreSlim _running = new(1, 1);
    private readonly ConcurrentDictionary<string, UndoEntry> _ran = new(StringComparer.Ordinal);

    public ChangeProposalRunner(IChangeProposalQueue queue, IFileTransferService transfers, IFileUndoService undo, ILogService? log = null, Func<DateTime>? utcNow = null, IVolumeGuard? guard = null)
    {
        _guard = guard;
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _transfers = transfers ?? throw new ArgumentNullException(nameof(transfers));
        _undo = undo ?? throw new ArgumentNullException(nameof(undo));
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>"moved", "renamed", "sent to the Recycle Bin".</summary>
    public static string Verb(ProposedChangeKind kind) => kind switch
    {
        ProposedChangeKind.Move => "moved",
        ProposedChangeKind.Rename => "renamed",
        _ => "sent to the Recycle Bin",
    };

    /// <inheritdoc/>
    public async Task<ChangeProposal> ApproveAsync(ChangeProposal proposal, IReadOnlyCollection<int> ticked, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ArgumentNullException.ThrowIfNull(ticked);
        await _running.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Decided elsewhere (another window, an earlier click) or expired: nothing runs.
            var current = _queue.Load(proposal.Id) ?? proposal;
            if (current.State != ProposalState.Pending || proposal.State != ProposalState.Pending)
            {
                return current;
            }

            var now = _utcNow();
            if (current.IsExpiredAt(now) || proposal.IsExpiredAt(now))
            {
                return Write(current with
                {
                    State = ProposalState.Expired,
                    DecidedUtc = now,
                    Summary = "Expired before it was approved; nothing was changed.",
                    Changes = current.Changes.Select(c => c with { Outcome = ProposedChangeOutcome.NotTicked }).ToList(),
                });
            }

            // What runs is what the user saw and ticked (the proposal given), never a file changed since.
            var wanted = new HashSet<int>(ticked);
            var results = new List<ProposedChange>();
            var steps = new List<UndoStep>();
            foreach (var change in proposal.Changes)
            {
                if (!wanted.Contains(change.Number))
                {
                    results.Add(change with { Outcome = ProposedChangeOutcome.NotTicked, Error = null });
                    continue;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    results.Add(change with { Outcome = ProposedChangeOutcome.Skipped, Error = "cancelled before it ran" });
                    continue;
                }

                results.Add(await RunOneAsync(change, proposal.Volumes, steps, cancellationToken).ConfigureAwait(false));
            }

            var done = results.Count(r => r.Outcome == ProposedChangeOutcome.Done);
            if (steps.Count > 0)
            {
                var entry = new UndoEntry($"Assistant proposal: {done} {(done == 1 ? "item" : "items")} {Verb(proposal.Kind)}", steps);
                _undo.Record(entry);
                _ran[proposal.Id] = entry;
            }

            var finished = proposal with
            {
                State = ProposalState.Done,
                DecidedUtc = _utcNow(),
                Changes = results,
                Summary = Summarize(proposal.Kind, results),
            };
            _log?.Log(LogLevel.Info, $"Assistant proposal {proposal.Id} approved: {finished.Summary}");
            return Write(finished);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <inheritdoc/>
    public ChangeProposal Reject(ChangeProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        _running.Wait();
        try
        {
            var current = _queue.Load(proposal.Id) ?? proposal;
            if (current.State != ProposalState.Pending)
            {
                return current;
            }

            return Write(current with
            {
                State = ProposalState.Rejected,
                DecidedUtc = _utcNow(),
                Summary = "Rejected; nothing was changed.",
                Changes = current.Changes.Select(c => c with { Outcome = ProposedChangeOutcome.NotTicked }).ToList(),
            });
        }
        finally
        {
            _running.Release();
        }
    }

    /// <inheritdoc/>
    public bool CanUndo(string proposalId) => _ran.ContainsKey(proposalId);

    /// <inheritdoc/>
    public async Task<ChangeProposal> UndoAsync(ChangeProposal proposal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (!_ran.TryRemove(proposal.Id, out var entry))
        {
            return proposal;
        }

        var result = await _undo.UndoEntryAsync(entry, cancellationToken).ConfigureAwait(false);
        var current = _queue.Load(proposal.Id) ?? proposal;
        if (result == null)
        {
            return Write(current with { Summary = current.Summary + " It was already undone in the File Browser (Ctrl+Z), or is too old to undo." });
        }

        var problems = result.Problems.Count == 0 ? string.Empty : " Kept as they are: " + string.Join(" ", result.Problems);
        return Write(current with
        {
            State = ProposalState.Undone,
            DecidedUtc = _utcNow(),
            Summary = $"Undone: {result.Undone} of {entry.Steps.Count} {(entry.Steps.Count == 1 ? "change" : "changes")} reversed.{problems}",
            Changes = current.Changes.Select(c => c.Outcome == ProposedChangeOutcome.Done && result.Problems.Count == 0 ? c with { Outcome = ProposedChangeOutcome.Undone } : c).ToList(),
        });
    }

    private static string Summarize(ProposedChangeKind kind, IReadOnlyList<ProposedChange> results)
    {
        var ticked = results.Count(r => r.Outcome != ProposedChangeOutcome.NotTicked);
        if (ticked == 0)
        {
            return "Nothing was ticked; nothing was changed.";
        }

        var parts = new List<string> { $"{results.Count(r => r.Outcome == ProposedChangeOutcome.Done)} of {ticked} {Verb(kind)}" };
        void Add(ProposedChangeOutcome outcome, string word)
        {
            var n = results.Count(r => r.Outcome == outcome);
            if (n > 0)
            {
                parts.Add($"{n} {word}");
            }
        }

        Add(ProposedChangeOutcome.Skipped, "skipped");
        Add(ProposedChangeOutcome.Failed, "failed");
        Add(ProposedChangeOutcome.NotTicked, "not ticked");
        return string.Join("; ", parts) + ".";
    }

    private async Task<ProposedChange> RunOneAsync(ProposedChange change, IReadOnlyDictionary<string, string>? volumes, List<UndoStep> steps, CancellationToken cancellationToken)
    {
        // Asked for every item, not once: a drive can be swapped while a long proposal runs.
        if (_guard != null && ProposalVolumes.Swapped(_guard, change, volumes) is { } swapped)
        {
            return change with { Outcome = ProposedChangeOutcome.Skipped, Error = swapped };
        }

        // Checked again: the item may be gone, protected now, or its new name taken since it was proposed.
        var check = ChangeProposalRules.CheckItem(change.Kind, change.Path, change.To, _queue.Folder);
        if (check.Problem != null)
        {
            return change with { Outcome = ProposedChangeOutcome.Skipped, Error = check.Problem };
        }

        if (check.IsFolder != change.IsFolder || !string.Equals(check.Target, change.Target, StringComparison.OrdinalIgnoreCase))
        {
            return change with { Outcome = ProposedChangeOutcome.Skipped, Error = "it changed since it was proposed" };
        }

        // The same path through a link that was put in or turned elsewhere is another item.
        if (ChangeProposalRules.Behind(check.Path) != change.RealPath || (check.Target != null && ChangeProposalRules.Behind(check.Target) != change.RealTarget))
        {
            return change with { Outcome = ProposedChangeOutcome.Skipped, Error = "its path leads to another place than when it was proposed" };
        }

        try
        {
            switch (change.Kind)
            {
                case ProposedChangeKind.Move:
                {
                    var result = await _transfers.TransferAsync(
                        new TransferRequest(TransferKind.Move, new[] { check.Path }, check.To!),
                        _ => Task.FromResult(ConflictChoice.Skip), // never replace: a name taken since is skipped
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (result.Undo != null)
                    {
                        steps.AddRange(result.Undo.Steps);
                    }

                    var item = result.Items.FirstOrDefault();
                    return item?.Outcome switch
                    {
                        TransferOutcome.Done => change with { Outcome = ProposedChangeOutcome.Done, Error = null },
                        TransferOutcome.Skipped => change with { Outcome = ProposedChangeOutcome.Skipped, Error = item.Error ?? "a name was taken since it was proposed" },
                        _ => change with { Outcome = ProposedChangeOutcome.Failed, Error = item?.Error ?? "it could not be moved" },
                    };
                }

                case ProposedChangeKind.Rename:
                {
                    var target = check.Target!;
                    await Task.Run(() => Rename(check.Path, target, check.IsFolder), cancellationToken).ConfigureAwait(false);
                    steps.Add(new UndoStep(UndoStepKind.MoveBack, target, check.Path));
                    return change with { Outcome = ProposedChangeOutcome.Done, Error = null };
                }

                default:
                {
                    var result = await _transfers.RecycleAsync(new[] { check.Path }, cancellationToken).ConfigureAwait(false);
                    if (result.Undo != null)
                    {
                        steps.AddRange(result.Undo.Steps);
                    }

                    return result.Recycled.Count == 1
                        ? change with { Outcome = ProposedChangeOutcome.Done, Error = null }
                        : change with { Outcome = ProposedChangeOutcome.Failed, Error = result.Errors.FirstOrDefault() ?? "it could not be sent to the Recycle Bin" };
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return change with { Outcome = ProposedChangeOutcome.Failed, Error = ex.Message };
        }
        catch (OperationCanceledException)
        {
            return change with { Outcome = ProposedChangeOutcome.Skipped, Error = "cancelled before it ran" };
        }
    }

    private static void Rename(string path, string target, bool isFolder)
    {
        if (!isFolder)
        {
            File.Move(path, target, overwrite: false);
            return;
        }

        if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase))
        {
            // Only the letter case changes: through a free temporary name.
            var step = path + ".rename-" + Guid.NewGuid().ToString("N")[..8];
            Directory.Move(path, step);
            Directory.Move(step, target);
            return;
        }

        Directory.Move(path, target);
    }

    private ChangeProposal Write(ChangeProposal proposal)
    {
        try
        {
            _queue.Save(proposal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Could not write the result of assistant proposal {proposal.Id}: {ex.Message}");
        }

        return proposal;
    }
}
