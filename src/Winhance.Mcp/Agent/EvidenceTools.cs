using System.ComponentModel;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Mcp;

/// <summary>
/// Receipts, shared jobs and handoffs (agent contract WF-05 to WF-07, WF-28, WF-29, WF-40, WF-50). They read and
/// answer; leaving a job is the only thing an assistant can change, and only its own place in it.
/// </summary>
[McpServerToolType]
public sealed class EvidenceTools(
    IVolumeIdentityService volumes,
    IEvidenceStore evidence,
    IEvidenceChecks checks,
    IAgentJobBoard jobs,
    IAgentJobs subscriptions,
    IReadBudget budget,
    IHandoffs handoffs,
    IHermesBridge hermes,
    IReleaseBundles releases,
    ResultPager pager) : IAgentTools
{
    private const string None = "none";
    private const int KnownChecksShown = 20;

    [McpServerTool(Name = "evidence_lookup", Title = "Does an earlier check still hold?", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Call this before running a test or check of a pinned project again. It compares what the last result depended on " +
                 "(files, tools, commit...) with the project as it is now. decision: reuse (it passed and nothing it depends on " +
                 "changed: do not run it again), rerun_affected (run it; invalidatedBy names what changed, inputsMissing what cannot " +
                 "be told), join (the same check is running now: follow jobId with job_status) or invalidate (the project's drive is " +
                 "away, so nothing can be said). Much to read is answered with status queued: poll job_status for the same answer.")]
    public async Task<string> Lookup(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The projectId from volume_list.")] string projectId,
        [Description("The check, as in knownChecks; write '.' for ':' (gate.collision).")] string checkId,
        [Description("nextCursor of the previous page.")] string? cursor = null,
        [Description("Most names per page, 1-100 (default 50).")] int limit = ResultPager.DefaultLimit,
        [Description("deltaToken of an earlier reply: when nothing changed since, no names are listed.")] string? since = null,
        CancellationToken cancellationToken = default)
    {
        var now = volumes.Current();
        if (Refuse(requestId, now, projectId, checkId) is { } refusal)
        {
            return refusal;
        }

        if (volumes.Locate(projectId) is not { } at)
        {
            return UnknownProject(requestId, now);
        }

        var all = evidence.Of(projectId).Select(r => r.CheckId).Distinct(StringComparer.Ordinal).ToList();
        var check = all.FirstOrDefault(k => k == checkId) ?? all.FirstOrDefault(k => k.Replace(':', '.') == checkId) ?? checkId;
        var known = all.Take(KnownChecksShown).ToList();
        var scope = $"evidence_lookup|{projectId}|{check}";
        if (cursor != null)
        {
            return Page(requestId, now, pager.Next(scope, cursor, limit), at.Project.VolumeId);
        }

        if (checks.Cost(projectId, check).IsLarge)
        {
            var receipt = evidence.Of(projectId).FirstOrDefault(r => r.CheckId == check)?.Id;
            var ticket = subscriptions.Start("evidence_lookup", $"1|{scope}|{receipt}|{at.Volume?.Generation}", async (progress, token) =>
                Decision(await checks.LookAsync(projectId, check, ReadPriority.Background, progress, token), known));
            return Reply.Queued(requestId, now, ticket, at.Project.VolumeId);
        }

        try
        {
            var decision = await checks.LookAsync(projectId, check, cancellationToken: cancellationToken);
            var gone = decision.Decision == "invalidate";
            return Page(requestId, now, pager.First(scope, Decision(decision, known), limit, since), at.Project.VolumeId, gone ? State(volumes.Locate(projectId)?.State) : "ok", gone ? "source_unavailable" : null);
        }
        catch (IOException ex)
        {
            return NotRead(requestId, ex);
        }
    }

    [McpServerTool(Name = "job_status", Title = "How far a shared job is, and its result", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("A job another tool started or joined: its state (queued, running, done, failed, cancelled), how far it is, its speed, " +
                 "how long it may still take and how sure that is, how many wait for it, and when done the tool's answer under result. " +
                 "Works for jobs of other assistants too. Long lists in result come in pages (cursor). Poll every few seconds, not faster.")]
    public string Status(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The jobId from the queued reply.")] string jobId,
        [Description("nextCursor of the previous page of the result.")] string? cursor = null,
        [Description("Most rows of each list per page, 1-100 (default 50).")] int limit = ResultPager.DefaultLimit,
        [Description("deltaToken of an earlier reply: when nothing changed since, the result's lists are left empty.")] string? since = null)
    {
        var now = volumes.Current();
        if (Refuse(requestId, now, jobId) is { } refusal)
        {
            return refusal;
        }

        if (jobs.Find(jobId) is not { } job)
        {
            return Reply.Fail(requestId, now, "unknown_job", "No job has that id. Jobs are kept for a week after they end; ask the tool again.");
        }

        var scope = "job_status|" + jobId;
        var status = job.Status.State switch
        {
            AgentJobState.Failed => "failed",
            AgentJobState.Cancelled => "cancelled",
            _ => "ok",
        };
        if (cursor != null)
        {
            return Page(requestId, now, pager.Next(scope, cursor, limit), null, status);
        }

        var running = job.Status.EndedUtc == null;
        var pause = running && job.Status.Kind is not ("toolchain_check" or "gate_summary" or "agent_handoff") ? budget.BackgroundPause : null; // those read as for someone who waits
        var data = new
        {
            state = Reply.Snake(job.Status.State),
            kind = job.Status.Kind,
            completed = job.Status.Completed,
            total = job.Status.Total,
            unit = job.Status.Unit,
            subscriberCount = job.Status.Subscribers,
            checkpointRef = job.Status.CheckpointRef ?? None,
            attempt = job.Attempt,
            perSecond = job.Pace == null ? (double?)null : Math.Round(job.Pace.PerSecond, 1),
            secondsLeft = job.Pace?.SecondsLeft is { } left ? Math.Round(left) : (double?)null,
            etaConfidence = job.Pace?.Confidence,
            waitsFor = pause,
            startedAt = Reply.Iso(job.Status.StartedUtc),
            endedAt = job.Status.EndedUtc is { } ended ? Reply.Iso(ended) : null,
            message = (job.Status.Kind == "agent_handoff" ? WithoutPlaces(job.Status.Error) : job.Status.Error) ?? (job.Status.State == AgentJobState.Done && job.Status.ResultJson == null ? "Its result is not kept any more. Ask the tool again." : null),
            result = Reply.Result(job.Status),
        };
        return Page(requestId, now, pager.First(scope, data, limit, since), null, status, job.Status.ReasonCode);
    }

    [McpServerTool(Name = "job_unsubscribe", Title = "Stop waiting for a job", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Say that you no longer need a job's result. The job goes on while anybody else waits for it (jobContinues) and stops " +
                 "otherwise. Only the subscription you were given with the job can be left.")]
    public string Unsubscribe(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The jobId from the queued reply.")] string jobId,
        [Description("The subscriptionId from the same reply.")] string subscriptionId)
    {
        var now = volumes.Current();
        if (Refuse(requestId, now, jobId, subscriptionId) is { } refusal)
        {
            return refusal;
        }

        return subscriptions.Unsubscribe(jobId, subscriptionId) is { } left
            ? Reply.Of(requestId, now, new { detached = left.Detached, jobContinues = left.JobContinues })
            : Reply.Fail(requestId, now, "unknown_subscription", "That job has no such subscription; it may have been left already.");
    }

    [McpServerTool(Name = "agent_handoff", Title = "What another PC or assistant needs to go on", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("A preview of a pinned project's handoff, without paths of this PC, names or secrets: the project and commit, open " +
                 "HermesProof tasks, which checks passed and whether they still hold, what is unresolved, and what still blocks a " +
                 "release. Nothing is sent: the user reviews and exports it in Winhance-FS > Projects > Evidence and jobs. " +
                 "coordination says who may edit files directly and names HermesProof's newest evidence by id and hash; Winhance gives no locks or approvals.")]
    public async Task<string> Handoff(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The projectId from volume_list.")] string projectId,
        [Description("nextCursor of the previous page.")] string? cursor = null,
        [Description("Most rows of each list per page, 1-100 (default 50).")] int limit = ResultPager.DefaultLimit,
        [Description("deltaToken of an earlier reply: when nothing changed since, the lists are left empty.")] string? since = null,
        CancellationToken cancellationToken = default)
    {
        var now = volumes.Current();
        if (Refuse(requestId, now, projectId) is { } refusal)
        {
            return refusal;
        }

        if (volumes.Locate(projectId) is not { } at)
        {
            return UnknownProject(requestId, now);
        }

        var scope = "agent_handoff|" + projectId;
        if (cursor != null)
        {
            return Page(requestId, now, pager.Next(scope, cursor, limit), at.Project.VolumeId);
        }

        var withRelease = releases.Draft(projectId).Version.Length > 0;
        if (withRelease && evidence.Of(projectId).Select(r => r.CheckId).Distinct(StringComparer.Ordinal).Any(c => checks.Cost(projectId, c).IsLarge))
        {
            var ticket = subscriptions.Start("agent_handoff", $"1|{scope}|{evidence.Of(projectId)[0].Id}|{at.Volume?.Generation}", (_, token) => PacketAsync(projectId, true, token));
            return Reply.Queued(requestId, now, ticket, at.Project.VolumeId);
        }

        try
        {
            return Page(requestId, now, pager.First(scope, await PacketAsync(projectId, withRelease, cancellationToken), limit, since), at.Project.VolumeId, at.State == ProjectState.Ready ? "ok" : State(at.State));
        }
        catch (IOException ex)
        {
            return NotRead(requestId, ex, WithoutPlaces(ex.Message));
        }
    }

    private async Task<object> PacketAsync(string projectId, bool withRelease, CancellationToken cancellationToken)
    {
        var manifest = await handoffs.BuildAsync(projectId, cancellationToken) ?? throw new DirectoryNotFoundException("The project is not pinned any more.");
        var release = withRelease ? await releases.BuildAsync(projectId, cancellationToken) : null;
        var state = hermes.Read(projectId);
        var found = new HashSet<string>();
        return new
        {
            manifest = new
            {
                schemaVersion = manifest.SchemaVersion,
                id = manifest.Id,
                madeBy = manifest.MadeBy,
                project = manifest.Project,
                work = manifest.Work,
                evidence = manifest.Evidence.Select(e => new { reference = e.Reference, decision = e.Decision, summary = e.Summary, numbers = e.Numbers, inputs = e.Inputs.Count + e.InputsOmitted }),
            },
            unresolved = manifest.Unresolved,
            redactions = manifest.Redactions,
            reviewState = handoffs.ReviewState(manifest),
            coordination = new
            {
                hermesProof = state.Present,
                problem = state.Problem,
                ledgerLinked = state.Present ? state.LedgerLinked : (bool?)null,
                directEdits = "blocked",
                rule = !state.Present || state.Problem != null
                    ? "No locks can be confirmed, so no file may be edited directly: propose changes and the user decides in Winhance-FS."
                    : "Only the owner of a HermesProof lock may edit that file. Claim it there; Winhance does not give locks.",
                locks = state.Locks.Select(l => new { file = Redactor.Text(l.File, found), owner = Redactor.Text(l.Owner, found), taskId = Redactor.Text(l.TaskId, found), expiresAt = l.ExpiresUtc }),
                evidence = state.Evidence.Select(e => new { id = Redactor.Text(e.Id, found), kind = Redactor.Text(e.Kind, found), taskId = Redactor.Text(e.TaskId, found), at = e.Utc, entryHash = e.EntryHash }),
            },
            release = release == null ? null : new { version = release.Version, ready = release.Ready, blockers = release.Blockers },
        };
    }

    private static object Decision(EvidenceDecision d, IReadOnlyList<string> known) => new
    {
        decision = d.Decision,
        receiptId = d.Receipt?.Id ?? None,
        invalidatedBy = d.InvalidatedBy,
        inputsMissing = d.InputsMissing,
        reason = string.Join(" ", d.Reasons),
        jobId = d.JobId,
        outcome = d.Receipt?.Outcome,
        checkedAt = d.Receipt == null ? null : Reply.Iso(d.Receipt.EndedUtc),
        summary = d.Receipt?.Summary is { Length: > 0 } summary ? Redactor.Text(summary, new HashSet<string>()) : null,
        numbers = d.Receipt is { Numbers.Count: > 0 } receipt ? receipt.Numbers : null,
        knownChecks = d.Receipt == null ? known : null,
    };

    private static string Page(string requestId, VolumeSnapshot now, ResultPage page, string? volumeId, string status = "ok", string? reasonCode = null) =>
        page.IsRefused
            ? Reply.Fail(requestId, now, page.Problem!, ResultPager.Explain(page.Problem), page.Problem == "stale_cursor" ? "stale" : "failed")
            : Reply.Of(requestId, now, page.Data!, status, volumeId: volumeId, reasonCode: reasonCode ?? page.Problem, nextCursor: page.NextCursor, deltaToken: page.DeltaToken);

    private static string? Refuse(string requestId, VolumeSnapshot now, params string[] ids) =>
        !Reply.IsId(requestId) || requestId.Length > 96 ? Reply.Fail(requestId, now, "invalid_request_id", Reply.RequestIdHelp)
        : ids.Any(i => !Reply.IsId(i)) ? Reply.Fail(requestId, now, "invalid_id", "Ids have letters, digits, '.', '_' and '-' only, up to 128.")
        : null;

    /// <summary>The project went away while it was read, or its drive is to be left alone now.</summary>
    private string NotRead(string requestId, IOException ex, string? message = null) => ex is DirectoryNotFoundException or DriveNotFoundException
        ? Reply.Fail(requestId, volumes.Current(), "source_removed", message ?? ex.Message, "offline")
        : Reply.Fail(requestId, volumes.Current(), "io_error", message ?? ex.Message, "blocked");

    /// <summary>An error of the handoff, which names no place of this PC in anything it says.</summary>
    private static string? WithoutPlaces(string? error) => error == null ? null : Redactor.Text(error, new HashSet<string>());

    private static string UnknownProject(string requestId, VolumeSnapshot now) =>
        Reply.Fail(requestId, now, "unknown_project", "No pinned project has that id. volume_list shows them; the user pins projects in Winhance-FS > Drive library.");

    private static string State(ProjectState? state) => state switch
    {
        ProjectState.Offline => "offline",
        ProjectState.Ambiguous => "ambiguous",
        _ => "blocked",
    };
}
