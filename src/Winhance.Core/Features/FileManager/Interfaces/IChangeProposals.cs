using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>What an assistant proposes to do with an item (plan D8).</summary>
public enum ProposedChangeKind
{
    /// <summary>Move the item into another folder (<see cref="ProposedChange.To"/> is the folder).</summary>
    Move,

    /// <summary>Give the item a new name in its folder (<see cref="ProposedChange.To"/> is the new name).</summary>
    Rename,

    /// <summary>Send the item to the Recycle Bin.</summary>
    Recycle,
}

/// <summary>Where a proposal is: waiting for the user, or decided.</summary>
public enum ProposalState
{
    /// <summary>Waiting for the user to approve or reject it in the app.</summary>
    Pending,

    /// <summary>The user approved it; the ticked items ran (see each item's outcome).</summary>
    Done,

    /// <summary>The user rejected it; nothing was changed.</summary>
    Rejected,

    /// <summary>Nobody decided before it expired; nothing was changed.</summary>
    Expired,

    /// <summary>It was approved and then undone in the app.</summary>
    Undone,
}

/// <summary>What happened to one proposed item.</summary>
public enum ProposedChangeOutcome
{
    /// <summary>Not decided yet.</summary>
    Pending,

    /// <summary>Done as proposed.</summary>
    Done,

    /// <summary>Not done: it changed since it was proposed (gone, a name now taken...), see the error.</summary>
    Skipped,

    /// <summary>Tried and failed, see the error.</summary>
    Failed,

    /// <summary>The user left it unticked, so it was not done.</summary>
    NotTicked,

    /// <summary>Done, then undone.</summary>
    Undone,
}

/// <summary>One item of a request, before it is checked.</summary>
/// <param name="Path">Full path of the file or folder.</param>
/// <param name="To">For a move, the folder it goes into; for a rename, the new name; null for the Recycle Bin.</param>
public sealed record ProposedItem(string Path, string? To = null);

/// <summary>One checked item of a proposal.</summary>
/// <param name="Number">Its number in the proposal, from 1 (what the app ticks and reports).</param>
/// <param name="Kind">What is proposed.</param>
/// <param name="Path">Full path of the file or folder.</param>
/// <param name="To">For a move, the folder it goes into; for a rename, the new name; null for the Recycle Bin.</param>
/// <param name="Target">Where it would end up (full path); null for the Recycle Bin.</param>
/// <param name="IsFolder">Whether the item is a folder.</param>
public sealed record ProposedChange(int Number, ProposedChangeKind Kind, string Path, string? To, string? Target, bool IsFolder)
{
    /// <summary>Gets where the item really was when it was proposed, when a link is on the way there; null when it was where its
    /// path says.</summary>
    public string? RealPath { get; init; }

    /// <summary>Gets the same for where it would end up.</summary>
    public string? RealTarget { get; init; }

    /// <summary>Gets what happened to it.</summary>
    public ProposedChangeOutcome Outcome { get; init; } = ProposedChangeOutcome.Pending;

    /// <summary>Gets why it was skipped or failed.</summary>
    public string? Error { get; init; }
}

/// <summary>An item that was not put into a proposal, and why.</summary>
public sealed record RefusedChange(string Path, string? To, string Reason);

/// <summary>
/// A plan of changes an assistant proposes: written to the queue folder by the MCP server (which never changes a file
/// itself), shown in the app, and run only for the items the user ticks and approves.
/// </summary>
/// <param name="Id">Unique id; also the file name in the queue folder.</param>
/// <param name="Kind">What every item proposes.</param>
/// <param name="Reason">What the assistant says the changes are for.</param>
/// <param name="Client">The assistant (MCP client) that proposed it, when known.</param>
/// <param name="CreatedUtc">When it was proposed.</param>
/// <param name="ExpiresUtc">After this it can no longer be approved.</param>
/// <param name="Changes">The checked items.</param>
/// <param name="Refused">Items of the request that were not accepted, and why.</param>
public sealed record ChangeProposal(
    string Id,
    ProposedChangeKind Kind,
    string Reason,
    string? Client,
    DateTime CreatedUtc,
    DateTime ExpiresUtc,
    IReadOnlyList<ProposedChange> Changes,
    IReadOnlyList<RefusedChange> Refused)
{
    /// <summary>Gets where the proposal is.</summary>
    public ProposalState State { get; init; } = ProposalState.Pending;

    /// <summary>Gets when the user approved, rejected or undid it, or when it was found expired.</summary>
    public DateTime? DecidedUtc { get; init; }

    /// <summary>Gets what happened, in a line ("3 of 4 moved; 1 skipped").</summary>
    public string? Summary { get; init; }

    /// <summary>Gets which volume each drive in the proposal was when it was proposed (<c>D:</c> to volume id). An item runs
    /// only while its drives are still those; null in proposals written before 2.4.</summary>
    public IReadOnlyDictionary<string, string>? Volumes { get; init; }

    /// <summary>Whether it is still waiting but past its expiry time (so it can no longer be approved).</summary>
    public bool IsExpiredAt(DateTime nowUtc) => State == ProposalState.Pending && nowUtc >= ExpiresUtc;
}

/// <summary>What checking (and maybe queueing) a request gave.</summary>
/// <param name="Proposal">The proposal written to the queue; null when no item could be accepted.</param>
/// <param name="Accepted">The accepted items.</param>
/// <param name="Refused">The refused items and why (missing, protected, a folder into itself, a name already taken...).</param>
public sealed record ProposalSubmitResult(ChangeProposal? Proposal, IReadOnlyList<ProposedChange> Accepted, IReadOnlyList<RefusedChange> Refused);

/// <summary>
/// The queue of proposals (plan D8): one JSON file per proposal in <see cref="Folder"/>. The MCP server only adds
/// proposals; the app shows them and writes the user's decision and the result back.
/// </summary>
public interface IChangeProposalQueue
{
    /// <summary>Gets the queue folder (<c>%LOCALAPPDATA%\Winhance\proposals</c>, or <c>WINHANCE_FS_PROPOSALS</c>).</summary>
    string Folder { get; }

    /// <summary>Gets how long a proposal can be approved.</summary>
    TimeSpan Lifetime { get; }

    /// <summary>
    /// Checks a request and, when at least one item is accepted, writes a proposal to the queue. Never changes the
    /// items themselves.
    /// </summary>
    ProposalSubmitResult Submit(ProposedChangeKind kind, IReadOnlyList<ProposedItem> items, string reason, string? client = null);

    /// <summary>Every readable proposal in the queue, newest first.</summary>
    IReadOnlyList<ChangeProposal> List();

    /// <summary>One proposal, or null when there is none with that id (or it cannot be read).</summary>
    ChangeProposal? Load(string id);

    /// <summary>Writes a proposal back (its decision and results).</summary>
    void Save(ChangeProposal proposal);
}

/// <summary>
/// Runs what the user approved of a proposal (plan D8): only the ticked items, each checked again, through the File
/// Browser's own move and Recycle Bin operations, recorded in the File Browser's undo history.
/// </summary>
public interface IChangeProposalRunner
{
    /// <summary>
    /// Runs the ticked items of a pending, unexpired proposal and writes the result back. A proposal that is no longer
    /// pending (decided elsewhere, expired) runs nothing and is returned as it is now.
    /// </summary>
    Task<ChangeProposal> ApproveAsync(ChangeProposal proposal, IReadOnlyCollection<int> ticked, CancellationToken cancellationToken = default);

    /// <summary>Marks a pending proposal rejected (nothing is changed) and writes it back.</summary>
    ChangeProposal Reject(ChangeProposal proposal);

    /// <summary>Whether this session ran the proposal and can still undo it.</summary>
    bool CanUndo(string proposalId);

    /// <summary>Undoes an approved proposal run in this session and writes the result back.</summary>
    Task<ChangeProposal> UndoAsync(ChangeProposal proposal, CancellationToken cancellationToken = default);
}
