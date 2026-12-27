using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Agent;

/// <summary>The only kinds of repair there are. A plan naming another one is never queued, shown or run.</summary>
public static class RepairOperations
{
    public const string CopyVerified = "copy_verified";

    /// <summary>Connects an assistant to the MCP server. Only a page of the app makes it.</summary>
    public const string ConnectClient = "connect_client";

    /// <summary>What an assistant may propose.</summary>
    public static readonly IReadOnlyList<string> ForAssistants = new[]
    {
        "patch_refs", CopyVerified, "request_close", "repair_acl", "restore_letter", "folder_mount", "eject", "guard_backup",
    };

    public static readonly IReadOnlyList<string> Names = new List<string>(ForAssistants) { ConnectClient };
}

/// <summary>Where a proposed plan stands.</summary>
public enum RepairProposalState
{
    /// <summary>It waits for the user.</summary>
    Waiting,

    Running,

    /// <summary>Every step was made and checked.</summary>
    Done,

    /// <summary>Some of it was made. The page says what, and what can be done.</summary>
    Partial,

    Rejected,

    Expired,

    Undone,
}

/// <summary>A plan somebody asks the user to review. It says which plan; it never carries a right to run it.</summary>
/// <param name="PlanDigest">What the plan was when it was proposed: a plan changed since is not run.</param>
public sealed record RepairProposal(string Id, string PlanId, string Operation, string Title, string PlanDigest, DateTime CreatedUtc, DateTime ExpiresUtc)
{
    /// <summary>Gets the assistant that proposed it; null when the user made the plan in the app.</summary>
    public string? Principal { get; init; }

    public RepairProposalState State { get; init; }

    public DateTime? DecidedUtc { get; init; }

    /// <summary>Gets the outcome in one sentence with no paths or names (assistants read it).</summary>
    public string? Summary { get; init; }
}

/// <param name="ReasonCode">Why it was not queued, as a code; null when it was.</param>
/// <param name="Problem">The same in a sentence.</param>
public sealed record RepairProposeResult(RepairProposal? Proposal, string? ReasonCode, string? Problem);

/// <summary>
/// The plans waiting for the user's review. The MCP server adds to it; deciding and running happen only in the app.
/// </summary>
public interface IRepairQueue
{
    /// <summary>
    /// Queues a plan. The same request id with the same arguments answers the same proposal again; with other
    /// arguments it is refused.
    /// </summary>
    /// <param name="principal">Who asks (the assistant's name); null for the user in the app.</param>
    RepairProposeResult Propose(string requestId, string planId, string operation, string? principal);

    /// <summary>Puts a plan the user made on a page of the app on the Repairs page. Answers why it cannot be there, or null.</summary>
    string? ProposeFromApp(string planId, string operation) => Propose("app-" + planId, planId, operation, null).Problem;

    /// <summary>The proposals, newest first. One past its time is listed as expired.</summary>
    IReadOnlyList<RepairProposal> List();

    /// <summary>Gets when a proposal was last added or decided: while that is the same, <see cref="List"/> is too. Null when it
    /// cannot be told.</summary>
    DateTime? SettledUtc => null;

    /// <summary>Records what became of a proposal (the app only).</summary>
    void Record(string proposalId, RepairProposalState state, string summary);
}

/// <summary>How far a long step is.</summary>
/// <param name="Text">What it is doing, for the page.</param>
public sealed record RepairProgress(string PlanId, long Done, long Total, string Text);

/// <summary>What the user can look at before and after a long step: every file, what is left out, what was lost.</summary>
/// <param name="Summary">Null until the step ran.</param>
public sealed record RepairDetails(string? Summary, IReadOnlyList<string> Lines);

/// <summary>
/// An operation whose steps take long. It keeps its own checkpoints and knows its files by volume and not by letter, so
/// a step can go on after an interruption; its result is checked apart from making it.
/// </summary>
public interface ILongRepairOperation : IRepairOperation
{
    event EventHandler<RepairProgress>? Progress;

    /// <summary>Checks a step that was made. Must change nothing the user has: it runs again after an interruption.</summary>
    Task<RepairStepResult> VerifyAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken);

    RepairDetails Details(RepairPlan plan, RepairStep step);
}

/// <summary>Whether a plan may run now.</summary>
public enum RepairDecision
{
    EligibleForBroker,

    /// <summary>The user has not approved it.</summary>
    PendingUser,

    /// <summary>It can never run: an operation that does not exist, an approval used before, a path it may not touch...</summary>
    Refused,

    /// <summary>What it was made for has changed: inspect again and make a new plan.</summary>
    Replan,

    /// <summary>The user or this PC does not allow it now. Nothing was changed.</summary>
    NoChange,
}

/// <param name="Reason">Why, in a sentence; null when it may run.</param>
public sealed record RepairRuling(RepairDecision Decision, string? Reason)
{
    public static RepairRuling Eligible { get; } = new(RepairDecision.EligibleForBroker, null);

    public bool MayRun => Decision == RepairDecision.EligibleForBroker;
}

/// <summary>The user's yes to one plan as it was shown, for one run. Only the broker makes one, and takes it back when used.</summary>
/// <param name="Volumes">The volumes and the attachments (generations) it holds for.</param>
public sealed record RepairApproval(string Id, string PlanId, string PlanDigest, string User, DateTime ExpiresUtc, IReadOnlyDictionary<string, int> Volumes);

/// <summary>A proposal as the user reviews it.</summary>
/// <param name="Plan">Null when the plan expired or was changed since it was proposed.</param>
/// <param name="StepProblems">For each step why it could not run now, or null.</param>
/// <param name="Ruling">What approving it now would come to.</param>
public sealed record RepairReview(RepairProposal Proposal, RepairPlan? Plan, IReadOnlyList<string?> StepProblems, RepairRuling Ruling);

/// <summary>How far a step of a run is, as the journal has it.</summary>
public enum RepairStepState
{
    Waiting,

    /// <summary>It was about to be made. After a crash it is not known how far it got.</summary>
    Prepared,

    /// <summary>It was made and is not checked yet.</summary>
    Applied,

    Verified,

    /// <summary>What it expects was not there, so it was left out.</summary>
    Skipped,

    Failed,

    /// <summary>It was taken back.</summary>
    Compensated,

    /// <summary>It could not be taken back; the problem says what stays.</summary>
    Kept,
}

public sealed record RepairStepRecord(RepairStepState State, string? Problem, RepairStepResult? Result);

public enum RepairRunState
{
    Running,

    /// <summary>The app ended while it ran. It goes on only when the user says so.</summary>
    Interrupted,

    /// <summary>Every step was made and checked.</summary>
    Done,

    /// <summary>It ended before every step was made and checked.</summary>
    Stopped,

    Undone,

    /// <summary>Some steps were taken back and some could not be.</summary>
    PartlyUndone,

    /// <summary>Its record is damaged or was not written by this Winhance: nothing may be continued or undone from it.</summary>
    Unverified,
}

/// <summary>What was run, from its journal.</summary>
public sealed record RepairRun(string Id, RepairRunState State, RepairPlan? Plan, IReadOnlyList<RepairStepRecord> Steps, DateTime StartedUtc)
{
    public DateTime? EndedUtc { get; init; }

    /// <summary>Gets why it stopped, in a sentence.</summary>
    public string? Problem { get; init; }

    /// <summary>Gets the volumes and attachments it was approved for last.</summary>
    public IReadOnlyDictionary<string, int> Volumes { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets where those volumes were last (<c>vol-... → D:\</c>): at its end, since a repair can change a letter itself.</summary>
    public IReadOnlyDictionary<string, string> Roots { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets what continuing it would come to; null when there is nothing to continue.</summary>
    public RepairRuling? Continue { get; init; }

    /// <summary>Gets what undoing it would come to; null when there is nothing to undo.</summary>
    public RepairRuling? Undo { get; init; }
}

/// <param name="Run">What was run; null when nothing was.</param>
public sealed record RepairOutcome(RepairRuling Ruling, RepairRun? Run);

/// <summary>A kind of repair and whether the user allows it.</summary>
/// <param name="TurnedOff">Turned off for this PC by <see cref="AgentSwitch"/>; the page cannot turn it on.</param>
public sealed record RepairKind(string Operation, string Title, bool IsOn, bool TurnedOff);

/// <summary>
/// Runs approved plans, inside the app, which already has the administrator rights the user gave it: there is no second
/// helper and no command line. Only the fixed list of <see cref="RepairOperations"/> runs, once per approval, and every
/// condition is looked at again right before every step. Assistants cannot reach it.
/// </summary>
public interface IRepairBroker
{
    /// <summary>Raised when a proposal, a run or a switch changed. May come from any thread.</summary>
    event EventHandler? Changed;

    event EventHandler<RepairProgress>? Progress;

    /// <summary>Gets why nothing can run at all, or null.</summary>
    string? Problem { get; }

    IReadOnlyList<RepairKind> Kinds();

    /// <summary>Allows a kind of repair, or not. Saved by the app only.</summary>
    void Allow(string operation, bool on);

    /// <summary>The proposals to decide on, newest first, each looked at as it is now.</summary>
    IReadOnlyList<RepairReview> Waiting();

    /// <summary>What was run, newest first.</summary>
    IReadOnlyList<RepairRun> Runs();

    /// <summary>The user approves the plan with exactly this digest. Null with the reason when it cannot be.</summary>
    (RepairApproval? Approval, RepairRuling Ruling) Approve(string proposalId, string planDigest);

    void Reject(string proposalId);

    Task<RepairOutcome> RunAsync(RepairApproval approval, CancellationToken cancellationToken = default);

    /// <summary>The user continues an interrupted or stopped run. What was made is checked, never made again.</summary>
    Task<RepairOutcome> ContinueAsync(string runId, CancellationToken cancellationToken = default);

    /// <summary>The user takes a run back, last step first. What cannot be restored is said in the steps.</summary>
    Task<RepairOutcome> UndoAsync(string runId, CancellationToken cancellationToken = default);

    /// <summary>The files and losses of a long step; null when its kind has none.</summary>
    RepairDetails? Details(RepairPlan plan, int step);

    /// <summary>Whether the steps of a plan have <see cref="Details"/>, without reading them: they can name 500,000 files.</summary>
    bool HasDetails(RepairPlan plan);
}
