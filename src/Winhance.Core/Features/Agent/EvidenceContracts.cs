using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Core.Features.Agent;

// The Evidence area (agent contract WF-05 to WF-07, WF-28, WF-29, WF-40, WF-41 and WF-50): what jobs, receipts,
// reading limits, handoffs and release bundles offer beyond IAgentJobs and IEvidenceStore.

/// <summary>How fast a job goes.</summary>
/// <param name="PerSecond">Units a second, over the last seconds.</param>
/// <param name="SecondsLeft">Null when the total is not known or nothing moves.</param>
/// <param name="Confidence">"low", "medium" or "high": how long and how evenly it has been going.</param>
public sealed record AgentJobPace(double PerSecond, double? SecondsLeft, string Confidence);

/// <summary>A job as the job list shows it.</summary>
/// <param name="Attempt">1, and one more each time another program took over a job whose program closed.</param>
public sealed record AgentJobView(AgentJobStatus Status, AgentJobPace? Pace, int Attempt);

/// <summary>Every job of this PC's user, whichever program runs it.</summary>
public interface IAgentJobBoard
{
    /// <summary>All jobs that are kept, running ones first, then the newest.</summary>
    IReadOnlyList<AgentJobView> Jobs();

    AgentJobView? Find(string jobId);

    /// <summary>Stops a job for everybody who waits for it (the user's decision, in the app).</summary>
    /// <returns>False when it does not exist or has ended.</returns>
    bool Stop(string jobId);

    /// <summary>As <see cref="IAgentJobs.Start"/>. <paramref name="published"/> runs just before the job is marked as
    /// done, and only for the one worker whose result counts: a worker that was replaced never gets there.</summary>
    AgentJobTicket Start(string kind, string key, Func<IAgentJobProgress, CancellationToken, Task<object>> work, Action? published);
}

/// <summary>The progress object a job gets offers this too: where to go on when another program takes the job over.</summary>
public interface IAgentJobCheckpoints
{
    /// <summary>Gets the last checkpoint an earlier worker of this job saved, or that of a lost job for the same work;
    /// null when there is none.</summary>
    string? Last { get; }

    /// <param name="reference">A short reference of the work's own, with no secret in it (shown in job_status).</param>
    void Save(string reference);
}

/// <summary>Tells what an input of a check is now (<see cref="EvidenceInput"/>). An area that names inputs of its own,
/// such as <c>tool:unity</c>, registers one.</summary>
public interface IEvidenceInputSource
{
    bool Reads(string name);

    /// <summary>The fingerprint now; null when it cannot be told.</summary>
    string? Read(ProjectLocation at, string name);

    /// <summary>The same for an input that is about the others of its check, such as which files it uses.</summary>
    /// <param name="all">All inputs of the check as they were: one list for one reading, and another for the next.</param>
    string? Read(ProjectLocation at, string name, IReadOnlyList<EvidenceInput> all) => Read(at, name);
}

/// <summary>What reading a check's inputs costs.</summary>
public sealed record EvidenceCost(int Files, long Bytes)
{
    /// <summary>Gets a value indicating whether it is worth a job instead of an immediate answer.</summary>
    public bool IsLarge => Files > 400 || Bytes > 48L * 1024 * 1024;
}

/// <summary>A check that is running now, and on what.</summary>
public sealed record EvidenceRunning(string JobId, IReadOnlyList<EvidenceInput> Inputs);

/// <summary>What a check found.</summary>
public sealed record EvidenceResult(EvidenceOutcome Outcome, string Summary)
{
    public IReadOnlyDictionary<string, double> Numbers { get; init; } = new Dictionary<string, double>();

    public IReadOnlyList<string> LocalRefs { get; init; } = Array.Empty<string>();
}

/// <summary>What came of asking for a check.</summary>
/// <param name="Ticket">The job that does it, started or joined; null when nothing has to run or nothing can.</param>
public sealed record EvidenceRun(EvidenceDecision Decision, AgentJobTicket? Ticket);

/// <summary>Checks of a pinned project, bound to the contents they ran on (WF-05).</summary>
public interface IEvidenceChecks
{
    /// <summary>What <see cref="Look"/> would have to read; stops counting once it is large.</summary>
    EvidenceCost Cost(string projectId, string checkId);

    /// <summary>Reads the inputs of the check's last receipt (or of its running job) as they are now, and decides.</summary>
    /// <exception cref="System.IO.DirectoryNotFoundException">The drive went away while reading.</exception>
    Task<EvidenceDecision> LookAsync(string projectId, string checkId, ReadPriority priority = ReadPriority.Interactive, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default);

    /// <summary>The inputs with these names as they are now; the ones that cannot be told are left out.</summary>
    Task<IReadOnlyList<EvidenceInput>> ReadAsync(ProjectLocation at, IReadOnlyList<EvidenceInput> like, ReadPriority priority = ReadPriority.Interactive, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Runs a check once: a receipt that still holds is reused, the same check already running is joined, and
    /// otherwise it runs as a job whose receipt is recorded when it ends.</summary>
    EvidenceRun Run(string projectId, string checkId, IReadOnlyList<EvidenceInput> inputs, Func<IAgentJobProgress, CancellationToken, Task<EvidenceResult>> work);
}

public enum ReadPriority
{
    /// <summary>Waits while someone reads interactively and while a build runs.</summary>
    Background,

    /// <summary>Someone is waiting for the answer.</summary>
    Interactive,
}

/// <summary>The user's reading limits in MB a second for each controller; null is automatic, 0 is no limit.</summary>
public sealed record ReadingLimits(int? External = null, int? Internal = null)
{
    public bool PauseForBuilds { get; init; } = true;
}

/// <summary>
/// One reading limit for all programs that work on this contract (WF-41), kept per USB controller for external drives
/// and per volume for the others.
/// </summary>
public interface IReadBudget
{
    /// <summary>Waits until so many bytes may be read from where <paramref name="path"/> is. Call it before each read,
    /// with the size of that read.</summary>
    Task WaitAsync(string path, long bytes, ReadPriority priority, CancellationToken cancellationToken = default);

    /// <summary>Gets why background reading waits everywhere now ("build"), or null.</summary>
    string? BackgroundPause { get; }

    ReadingLimits Limits { get; set; }
}

/// <summary>Tells whether a build is running on this PC.</summary>
public interface IBuildActivity
{
    bool IsBuilding();
}

/// <summary>A task HermesProof keeps for a project.</summary>
/// <param name="State">As written there: "pending", "claimed", "released", "done"...</param>
public sealed record HermesTask(string Id, string Title, string Owner, string State, IReadOnlyList<string> DependsOn)
{
    public bool IsOpen => State is not ("released" or "done" or "completed" or "cancelled" or "canceled");
}

public sealed record HermesLock(string File, string Owner, string TaskId, DateTime? ExpiresUtc)
{
    /// <summary>Whether its time is over. One without a time never runs out.</summary>
    public bool HasRunOut(DateTime nowUtc) => ExpiresUtc <= nowUtc;
}

/// <param name="EntryHash">HermesProof's own hash of the entry; it is passed on, not recomputed.</param>
public sealed record HermesEvidence(string Id, string Kind, string TaskId, string Summary, DateTime? Utc, string EntryHash);

/// <summary>What HermesProof's folder in a project says. Winhance reads it and never writes there.</summary>
/// <param name="Present">False when the project has no such folder.</param>
/// <param name="Problem">Why it could not be read, or not all of it; null when it was.</param>
public sealed record HermesState(bool Present, string? Problem)
{
    public IReadOnlyList<HermesTask> Tasks { get; init; } = Array.Empty<HermesTask>();

    public IReadOnlyList<HermesLock> Locks { get; init; } = Array.Empty<HermesLock>();

    /// <summary>Gets the newest entries of its evidence ledger, newest first.</summary>
    public IReadOnlyList<HermesEvidence> Evidence { get; init; } = Array.Empty<HermesEvidence>();

    /// <summary>Gets a value indicating whether each of those entries names the hash of the one before it.</summary>
    public bool LedgerLinked { get; init; }
}

/// <summary>A receipt named so that another program can tell whether it still has the same one.</summary>
/// <param name="Digest">SHA-256 of the receipt.</param>
public sealed record EvidenceRef(string ReceiptId, string CheckId, EvidenceOutcome Outcome, DateTime EndedUtc, string Digest);

/// <summary>What Winhance tells a coordinator about a project, as one versioned file.</summary>
/// <param name="RootRef">The project's place as <c>volumeId:relative/path</c>, never with a letter.</param>
public sealed record EvidenceExchange(int SchemaVersion, string ProjectId, string RootRef, string Marker, DateTime CreatedUtc, IReadOnlyList<HermesTask> Tasks, IReadOnlyList<EvidenceRef> Evidence);

/// <summary>
/// The bridge to HermesProof (WF-29). HermesProof owns the tasks, locks and approvals; Winhance reads who has what and
/// gives back references to its receipts. Nothing here gives a lock or an approval.
/// </summary>
public interface IHermesBridge
{
    HermesState Read(string projectId);

    /// <summary>Everything the folder says about who does what, for the board.</summary>
    /// <param name="before">What the last look gave; it is given back when no file changed since.</param>
    BoardProject Look(string projectId, BoardProject? before = null, CancellationToken cancellationToken = default);

    /// <summary>Why this assistant may not edit a file of the project itself; null only when HermesProof has given it the
    /// file, and no one else a lock on it, above it or below it. The path must be plain: no "..", drive or link in it.
    /// Without HermesProof every direct edit stays blocked and changes go through a proposal.</summary>
    string? WhyNotEditable(string projectId, string relativePath, string? agent);

    /// <summary>Why a change the user approved must wait: another agent holds a lock in HermesProof on this place, above it or
    /// below it, or the project's locks cannot be read. Null when nobody does, and for a place outside every pinned project.</summary>
    string? LockOn(string fullPath);

    /// <summary>What is given to the coordinator; null when no project has that id.</summary>
    EvidenceExchange? Exchange(string projectId);
}

public sealed record HandoffProject(string ProjectId, string Name, string Engine, string Marker, string? Branch, string? Commit);

/// <summary>A receipt as it travels: no local file references, and what it depended on by name and fingerprint.</summary>
/// <param name="Decision">Whether it still held on the sending PC ("reuse", "rerun_affected"...; "unknown" when that was not checked).</param>
public sealed record HandoffEvidence(EvidenceRef Reference, string Decision, string Summary, IReadOnlyDictionary<string, double> Numbers, IReadOnlyList<EvidenceInput> Inputs)
{
    /// <summary>Gets how many inputs were left out because there are too many.</summary>
    public int InputsOmitted { get; init; }
}

/// <summary>Something the receiving PC has to settle.</summary>
/// <param name="Kind">"project", "check", "task" or "dependency".</param>
public sealed record HandoffGap(string Kind, string What, string Why);

/// <summary>What one PC tells another about a project. It holds facts only: there is nowhere in it to put a command.</summary>
public sealed record HandoffManifest(
    int SchemaVersion,
    string Id,
    DateTime CreatedUtc,
    string MadeBy,
    HandoffProject Project,
    IReadOnlyList<HermesTask> Work,
    IReadOnlyList<HandoffEvidence> Evidence,
    IReadOnlyList<HandoffGap> Unresolved,
    IReadOnlyList<string> Redactions);

/// <summary>Makes the handoff of a project (WF-40), already redacted.</summary>
public interface IHandoffs
{
    /// <summary>The handoff as it would be exported; null when no project has that id.</summary>
    Task<HandoffManifest?> BuildAsync(string projectId, CancellationToken cancellationToken = default);

    /// <summary>"pending", or "exported" when the user exported exactly this.</summary>
    string ReviewState(HandoffManifest manifest);
}

/// <summary>What the user writes for a release. Everything else in the bundle is read from the project and its receipts.</summary>
/// <param name="Features">One feature a line: an id, or an id and its checks (<c>WF-05: physics-tests, gate:collision</c>).</param>
public sealed record ReleaseDraft(string ProjectId, string Version = "", string Features = "", string Limitations = "", string Migration = "", string Rollback = "")
{
    /// <summary>Gets a hash of what was signed off, with its commit; null when it was not signed off.</summary>
    public string? SignedScope { get; init; }

    public DateTime? SignedUtc { get; init; }
}

/// <param name="Checks">The checks named for it; empty when it ships untested.</param>
public sealed record ReleaseFeature(string Id, IReadOnlyList<string> Checks);

public sealed record ReleaseTest(string CheckId, string ReceiptId, EvidenceOutcome Outcome, string Decision, DateTime EndedUtc, IReadOnlyDictionary<string, double> Numbers, string Digest);

/// <summary>One thing that stops a release from being called ready.</summary>
/// <param name="Code">E.g. <c>rollback_drill_missing</c>.</param>
public sealed record ReleaseBlocker(string Code, string Problem);

/// <summary>The evidence of a release (WF-50): small, and without host paths or secrets.</summary>
/// <param name="SignedOffUtc">When the user signed off exactly this scope for this commit; null when not.</param>
public sealed record ReleaseBundle(
    int SchemaVersion,
    string Id,
    DateTime CreatedUtc,
    string Project,
    string Version,
    string? Branch,
    string? Commit,
    bool Ready,
    IReadOnlyList<ReleaseBlocker> Blockers,
    IReadOnlyList<ReleaseFeature> Features,
    IReadOnlyList<string> Untested,
    IReadOnlyList<string> ToolVersions,
    IReadOnlyList<ReleaseTest> Tests,
    string Limitations,
    string Migration,
    string Rollback,
    DateTime? SignedOffUtc,
    ReleaseTest? RollbackDrill,
    IReadOnlyList<string> Redactions);

public interface IReleaseBundles
{
    /// <summary>The check that proves going back to the version before was tried.</summary>
    public const string DrillCheck = "rollback-drill";

    ReleaseDraft Draft(string projectId);

    /// <summary>Saves the draft; <paramref name="signOff"/> signs off what it says now for the commit checked out now.</summary>
    ReleaseDraft Save(ReleaseDraft draft, bool signOff);

    /// <summary>Remembers that the user tried going back from this version, for the commit checked out now.</summary>
    /// <returns>False when the commit or the version is not known, so there is nothing to tie it to.</returns>
    bool RecordDrill(string projectId, bool passed, string notes);

    /// <summary>The bundle as it would be exported; null when no project has that id.</summary>
    Task<ReleaseBundle?> BuildAsync(string projectId, CancellationToken cancellationToken = default);
}

/// <summary>A handoff file that was read. Nothing in it was run or believed.</summary>
/// <param name="Intact">Whether the file is what its digest says.</param>
/// <param name="Ignored">Names in the file that mean nothing to Winhance, such as commands someone put there.</param>
/// <param name="Matches">Projects pinned on this PC that are recognised by the same marker.</param>
public sealed record ReceivedHandoff(string FileName, HandoffManifest Manifest, bool Intact, IReadOnlyList<string> Ignored, IReadOnlyList<KnownProject> Matches)
{
    /// <summary>Gets the project of this PC the user chose for it; null until then.</summary>
    public string? BoundProjectId { get; init; }

    public DateTime ReceivedUtc { get; init; }
}

/// <summary>Whether a received receipt speaks of the same contents as this PC has.</summary>
/// <param name="State">"same", "different" or "unknown".</param>
public sealed record HandoffMatch(string CheckId, string State, string Detail);

/// <summary>Handoffs and release bundles as files in a folder the user chooses. Only in the app.</summary>
public interface IHandoffExchange
{
    /// <summary>Writes the project's handoff to a new file and returns its path.</summary>
    Task<string> ExportAsync(string projectId, string folder, CancellationToken cancellationToken = default);

    Task<string> ExportReleaseAsync(string projectId, string folder, CancellationToken cancellationToken = default);

    /// <summary>Writes the references for HermesProof into Winhance's own folder and returns the file.</summary>
    string WriteExchange(string projectId);

    /// <summary>Reads the handoffs in a folder and keeps the good ones; the others are named with what is wrong.</summary>
    (IReadOnlyList<ReceivedHandoff> Read, IReadOnlyList<string> Problems) Import(string folder);

    IReadOnlyList<ReceivedHandoff> Received();

    /// <summary>Says which project of this PC a handoff is about (null takes it back).</summary>
    bool Bind(string handoffId, string? projectId);

    bool Forget(string handoffId);

    /// <summary>Compares the received receipts with the bound project's own files. They never become receipts of this PC.</summary>
    Task<IReadOnlyList<HandoffMatch>> CompareAsync(string handoffId, CancellationToken cancellationToken = default);
}
