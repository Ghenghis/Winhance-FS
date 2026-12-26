using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Winhance.Core.Features.Agent;

/// <summary>A coding agent that HermesProof's folder names.</summary>
/// <param name="Status">As the agent said itself ("working", "waiting", "blocked"...); "unknown" when it only holds something there.</param>
public sealed record BoardAgent(string Name, string Status)
{
    public string TaskId { get; init; } = string.Empty;

    /// <summary>Gets what it says it waits for, in its own words or as a task's id.</summary>
    public string WaitsFor { get; init; } = string.Empty;

    public string Note { get; init; } = string.Empty;

    /// <summary>Gets when it last gave a sign of life: its presence, a heartbeat of its locks and tasks, or evidence it
    /// added. Null when none has a time.</summary>
    public DateTime? SeenUtc { get; init; }

    /// <summary>Gets until when it said it need not be heard of; null when it did not say.</summary>
    public DateTime? QuietUntilUtc { get; init; }
}

/// <summary>A task of HermesProof, with what stops it.</summary>
public sealed record BoardTask(HermesTask Task)
{
    /// <summary>Gets why its agent called it blocked; empty when it did not.</summary>
    public string BlockedReason { get; init; } = string.Empty;

    /// <summary>Gets the last heartbeat of its claim, or when it was over.</summary>
    public DateTime? SeenUtc { get; init; }

    /// <summary>Gets when the claim runs out without a new heartbeat; null when nobody has it or its kind never does.</summary>
    public DateTime? ExpiresUtc { get; init; }
}

public enum BoardRequestKind
{
    /// <summary>An agent asks for files another one has locked.</summary>
    Unlock,

    /// <summary>An agent hands work to another one.</summary>
    Handoff,

    /// <summary>An agent asks for help.</summary>
    Help,
}

/// <summary>A request that nobody has answered.</summary>
/// <param name="To">Who may answer it; several for a request for help.</param>
/// <param name="What">The files it is about, or its subject.</param>
/// <param name="AnswerByUtc">When the asker needs the answer; null when it did not say.</param>
public sealed record BoardRequest(string Id, BoardRequestKind Kind, string From, IReadOnlyList<string> To, string What, DateTime? AskedUtc, DateTime? AnswerByUtc);

/// <summary>An open bug ticket.</summary>
/// <param name="Severity">As HermesProof writes it: "critical", "high", "medium", "low" or "info".</param>
public sealed record BoardTicket(string Id, string Title, string Severity, string State, string Assignee, bool BlocksRelease, DateTime? ChangedUtc);

public enum LedgerState
{
    /// <summary>There is no evidence ledger yet.</summary>
    None,

    /// <summary>Every entry has the hash of its contents and follows the one before it.</summary>
    Whole,

    Broken,

    /// <summary>It could not be checked, or not all of it.</summary>
    Unchecked,
}

/// <summary>Whether HermesProof's evidence ledger is as it was written.</summary>
/// <param name="Detail">What is wrong or was not checked, in a sentence; null when it is whole.</param>
public sealed record BoardLedger(LedgerState State, string? Detail);

/// <summary>Another checkout of the same repository that has a coordination folder of its own.</summary>
/// <param name="Place">Names its folder on this PC, as <see cref="BoardProject.Place"/> does.</param>
/// <param name="LockedUntilUtc">When its last lock runs out; null when it has none.</param>
public sealed record BoardTwin(string Name, string Place, bool HasOpenTasks, DateTime? LockedUntilUtc)
{
    public bool HasOpenWork(DateTime nowUtc) => HasOpenTasks || LockedUntilUtc > nowUtc;
}

/// <summary>What HermesProof's folder in one pinned project says about who does what. Shown, never obeyed.</summary>
public sealed record BoardProject(string ProjectId, string Name)
{
    /// <summary>Gets why nothing is known about it now (its drive is away, the folder is a link...); null when it was read.</summary>
    public string? Problem { get; init; }

    /// <summary>Gets a value indicating whether the project has a HermesProof folder that was read.</summary>
    public bool HasCoordinator { get; init; }

    /// <summary>Gets what was not read, a sentence each: a damaged file, a format this version does not know, too many files.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether every task was read, so that one that is not listed does not exist.</summary>
    public bool KnowsAllTasks { get; init; }

    public IReadOnlyList<BoardAgent> Agents { get; init; } = Array.Empty<BoardAgent>();

    /// <summary>Gets the open tasks, and the newest of those that are done.</summary>
    public IReadOnlyList<BoardTask> Tasks { get; init; } = Array.Empty<BoardTask>();

    /// <summary>Gets the ids of all tasks that are over, also those not listed, and since when.</summary>
    public IReadOnlyDictionary<string, DateTime> Done { get; init; } = new Dictionary<string, DateTime>();

    public IReadOnlyList<HermesLock> Locks { get; init; } = Array.Empty<HermesLock>();

    public IReadOnlyList<BoardRequest> Requests { get; init; } = Array.Empty<BoardRequest>();

    public IReadOnlyList<BoardTicket> Tickets { get; init; } = Array.Empty<BoardTicket>();

    public BoardLedger Ledger { get; init; } = new(LedgerState.None, null);

    /// <summary>Gets the last sign of life of any agent there.</summary>
    public DateTime? SeenUtc { get; init; }

    /// <summary>Gets what its repository is recognised by (its Git folder, its address), as hashes. Two checkouts share one.</summary>
    public IReadOnlyList<string> Repository { get; init; } = Array.Empty<string>();

    /// <summary>Gets a hash of its folder's path.</summary>
    public string Place { get; init; } = string.Empty;

    /// <summary>Gets the other checkouts its Git folder knows of that have a coordination folder.</summary>
    public IReadOnlyList<BoardTwin> Twins { get; init; } = Array.Empty<BoardTwin>();

    /// <summary>Gets a hash of the names, sizes and times of the files it was read from: the same while nothing changed.</summary>
    public string Stamp { get; init; } = string.Empty;

    /// <summary>Whether somebody still has work there: an open task, or a lock that has not run out.</summary>
    public bool HasOpenWork(DateTime nowUtc) => Tasks.Any(t => t.Task.IsOpen) || Locks.Any(l => !l.HasRunOut(nowUtc));
}

public enum BoardSeverity
{
    /// <summary>Good to know. No notice is given.</summary>
    Low,

    /// <summary>Somebody should look at it.</summary>
    Medium,

    /// <summary>It holds others up, or the evidence cannot be relied on.</summary>
    High,
}

/// <summary>Something among the agents that a person or an agent should settle.</summary>
/// <param name="Id">The same for as long as it is the same finding.</param>
/// <param name="Kind">"silent_agent", "lock_ran_out", "claim_ran_out", "waits_for_done", "waits_for_unknown", "waits_in_circle",
/// "no_answer", "ledger_broken" or "separate_folders".</param>
/// <param name="What">What is the matter, in a sentence.</param>
/// <param name="NextStep">What a person can do about it.</param>
/// <param name="Message">A ready message for the agent concerned.</param>
public sealed record BoardFinding(string Id, string Kind, BoardSeverity Severity, string ProjectId, string ProjectName, string What, string NextStep, string Message)
{
    /// <summary>Gets the agent the message is for; empty when it is for any of them.</summary>
    public string Agent { get; init; } = string.Empty;

    /// <summary>Gets since when it is so; null when that is not known.</summary>
    public DateTime? SinceUtc { get; init; }
}

/// <summary>The board at one moment.</summary>
/// <param name="Findings">The most severe first.</param>
public sealed record BoardState(DateTime ReadUtc, IReadOnlyList<BoardProject> Projects, IReadOnlyList<BoardFinding> Findings)
{
    /// <summary>Gets a value indicating whether the PC slept until a moment ago, so that no agent could give a sign of life.</summary>
    public bool HasJustWoken { get; init; }
}

/// <summary>
/// What the coding agents of all pinned projects are doing, read from the HermesProof folder of each. HermesProof stays the
/// one owner of tasks, locks and approvals (WF-29): nothing is written there and no lock is given here.
/// </summary>
public interface IAgentBoard
{
    /// <summary>Looks at every pinned project that is there now. A project whose files did not change is not read again.</summary>
    BoardState Read(CancellationToken cancellationToken = default);
}
