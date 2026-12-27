using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Toolchain;

namespace Winhance.Mcp;

/// <summary>
/// The tools a project gets, whether its export can start, and its gates and evidence (agent contract WF-39, WF-42 to
/// WF-45, WF-47 to WF-49). Everything is read from files: no tool, engine or test is started, and nothing is approved.
/// </summary>
[McpServerToolType]
public sealed class ToolchainTools(IVolumeIdentityService volumes, IProjectChecks checks, IAgentJobs jobs, ResultPager pager) : IAgentTools
{
    /// <summary>How long a call waits before it answers "queued": most projects are read well within it.</summary>
    private static readonly TimeSpan Foreground = TimeSpan.FromSeconds(8);

    [McpServerTool(Name = "toolchain_check", Title = "Tools, editors and export preflight of a project", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Says which copy of Node, Python, .NET, Rust, Java, Git and Git LFS a project really gets from PATH and whether that " +
                 "is the version it pins; which Unity, Godot or Unreal editors are installed; what changed since the app's last " +
                 "check; and whether each export can start (editor, export template, packages, room, destination drive). " +
                 "conflicts and missing carry the resolving path and one suggestion that can be undone. Never start an export whose " +
                 "state is stop or unknown. Nothing found is run. May answer queued: ask job_status, or call again.")]
    public Task<string> Toolchain(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The projectId from volume_list.")] string projectId,
        [Description("deltaToken of an earlier reply: when nothing changed since, the lists are empty.")] string? since = null,
        [Description("nextCursor of the previous page.")] string? cursor = null,
        [Description("Most entries of each list per page, 1-100 (default 50).")] int limit = ResultPager.DefaultLimit,
        CancellationToken cancellationToken = default) => RunAsync("toolchain_check", requestId, projectId, since, cursor, limit, ct => Shape(checks.Tools(projectId, ct)), cancellationToken);

    [McpServerTool(Name = "gate_summary", Title = "Which gates a game project passed, and what waits for the user", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads the engine's own test results (Unity, Godot GUT or gdUnit, Unreal automation) for input, controls, camera, " +
                 "geometry, collision, physics and the core loop, and which changed files made a result stale; recorded replays; the " +
                 "last performance comparison; the app's last try; assets without a source or licence; and the user's feedback. " +
                 "decision: hold_art (a gate is missing, failed or stale: no work on looks, other work may go on), " +
                 "provisional_continue (all gates pass, the user has not decided: this is not an approval), continue, " +
                 "reopen_affected (the user asked for changes to the parts in reopened, and only those) or not_a_game. " +
                 "pendingFeedback stays pending until the user decides in Winhance-FS; silence is never a yes. " +
                 "Files it reads: *.replay.json {name, engine, build, seed, stepMs, controllers[], inputs[{t}], endState, " +
                 "played{endState, atUtc}, samples[]} and *.perf.json {machine{gpu, cpu}, route, replay, frameTimesMs[], memoryMb[], " +
                 "stallsMs[]}; a test counts for a gate by its name or its category gate:collision. " +
                 "Nothing is run. May answer queued: ask job_status, or call again.")]
    public Task<string> Gates(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The projectId from volume_list.")] string projectId,
        [Description("deltaToken of an earlier reply: when nothing changed since, the lists are empty.")] string? since = null,
        [Description("nextCursor of the previous page.")] string? cursor = null,
        [Description("Most entries of each list per page, 1-100 (default 20); page has the totals when a list is longer.")] int limit = 20,
        CancellationToken cancellationToken = default) => RunAsync("gate_summary", requestId, projectId, since, cursor, limit, ct => Shape(checks.Gates(projectId, ct)), cancellationToken);

    private static object Shape(ToolchainReport report) => new
    {
        resolvedTools = report.Tools.Where(t => t.Path != null).Select(t => new
        {
            tool = t.Tool,
            state = Reply.Snake(t.State),
            version = t.Version,
            path = t.Path,
            pin = t.Pin?.Wants,
            pinnedIn = t.Pin?.File,
            hides = t.Hidden.Count > 0 ? t.Hidden.Select(h => new { path = h.Path, version = h.Version }) : null,
            reason = t.State == ToolState.Conflict ? null : t.Reason,
        }),
        conflicts = report.Tools.Where(t => t.State == ToolState.Conflict).Select(t => new { tool = t.Tool, wanted = t.Pin?.Wants, pinnedIn = t.Pin?.File, found = t.Version, path = t.Path, reason = t.Reason, suggestion = t.Suggestion }),
        missing = report.Tools.Where(t => t.State == ToolState.Missing).Select(t => new { tool = t.Tool, wanted = t.Pin?.Wants, reason = t.Reason, suggestion = t.Suggestion }),
        editors = report.Editors.Select(e => new { engine = e.Engine, version = e.Version, path = e.Path }),
        drift = report.Drift.Count > 0 ? report.Drift.Select(d => new { tool = d.Tool, was = d.Was, now = d.Now }) : null,
        exports = report.Exports.Select(e => new
        {
            engine = e.Engine,
            target = e.Target.Length > 0 ? e.Target : null,
            state = Reply.Snake(e.State),
            checks = e.Checks.Select(c => new { id = c.Id, state = Reply.Snake(c.State), detail = c.Detail, next = c.Next }),
        }),
        notes = report.Notes.Count > 0 ? report.Notes : null,
        partial = report.Tools.Any(t => t.State == ToolState.Unknown) ? true : (bool?)null,
    };

    private static object Shape(GateSummary s) => new
    {
        gates = s.Gates.Select(g => new { id = g.Id, passed = g.State == GateState.Passed, state = Reply.Snake(g.State), tests = g.Tests, failures = g.Failures, reason = g.Reason, review = Reply.Snake(g.Review), receiptId = g.ReceiptId }),
        decision = s.Decision.Decision,
        blockedWork = s.Decision.Blocked,
        reopened = s.Decision.Reopened,
        stale = s.Gates.Where(g => g.State == GateState.Stale).Select(g => (Id: "gate:" + g.Id, g.Changed))
            .Concat(s.Replays.Where(r => r.State == ReplayState.Stale).Select(r => (Id: "replay:" + r.Name, r.Changed)))
            .Concat(new[] { s.Performance }.Where(p => p.Verdict == "stale").Select(p => (Id: "performance", Changed: p.Reasons)))
            .Select(r => new { id = r.Id, changed = r.Changed.Take(5), changedTotal = r.Changed.Count }),
        replayRefs = s.Replays.Select(r => new { name = r.Name, @ref = r.File, state = Reply.Snake(r.State), reason = r.Reason, engine = r.Engine, build = r.Build, seed = r.Seed, stepMs = r.StepMs, durationMs = r.DurationMs, inputs = r.Inputs, gates = r.Gates, samples = r.Samples, receiptId = r.ReceiptId }),
        pendingFeedback = s.Feedback.Where(f => f.State == FeedbackState.Pending).Select(f => new
        {
            id = f.Id,
            about = f.Affects,
            text = f.Text.Length > 300 ? f.Text[..297] + "..." : f.Text,
            since = Reply.Iso(f.CreatedUtc),
            continuedMeanwhile = f.ContinuedUtc != null,
            links = f.Links.Select(Path.GetFileName),
        }),
        changesAsked = s.Feedback.Where(f => f.State == FeedbackState.Changes && f.Affects.Any(s.Decision.Reopened.Contains)).Select(f => new { id = f.Id, about = f.Affects.Where(s.Decision.Reopened.Contains), text = f.Text, note = f.Note.Length > 0 ? f.Note : null }),
        application = new { state = s.App.State, reason = s.App.Reason, launched = s.App.Launched, windowSeen = s.App.WindowSeen, crashes = s.App.Crashes.Select(c => new { at = Reply.Iso(c.TimeUtc), kind = c.Kind, module = c.Module, code = c.Code }), logErrors = s.App.LogErrors, screenshots = s.App.Screenshots, receiptId = s.App.ReceiptId },
        performance = s.Performance.Verdict == "none" ? null : new
        {
            verdict = s.Performance.Verdict,
            before = s.Performance.Before?.File,
            after = s.Performance.After?.File,
            gpu = s.Performance.After?.Gpu,
            route = s.Performance.After?.Route,
            metrics = s.Performance.Metrics.Select(m => new { name = m.Name, before = Math.Round(m.Before, 2), after = Math.Round(m.After, 2), unit = m.Unit, worse = m.Worse }),
            reasons = s.Performance.Reasons,
            receiptId = s.Performance.ReceiptId,
        },
        assets = new
        {
            total = s.Assets.Assets.Count,
            withoutSource = s.Assets.Assets.Count(a => a.Source == null),
            withoutLicence = s.Assets.Assets.Count(a => a.Licence == null),
            changed = s.Assets.Assets.Count(a => a.Changes != null),
            protectedInCacheTotal = s.Assets.Assets.Count(a => a.InCache && a.Protected),
            protectedInCache = s.Assets.Assets.Where(a => a.InCache && a.Protected).OrderByDescending(a => a.UsedBy.Count).Take(20).Select(a => new { @ref = a.File, kind = a.Kind, because = a.ProtectedBecause }),
            complete = s.Assets.Complete,
        },
        notes = s.Notes.Count > 0 ? s.Notes : null,
        partial = s.Notes.Count > 0 || !s.Assets.Complete ? true : (bool?)null,
    };

    /// <summary>Runs a check as a job, waits a little for it and answers with its result, or "queued" when it takes longer.</summary>
    private async Task<string> RunAsync(string tool, string requestId, string projectId, string? since, string? cursor, int limit, Func<CancellationToken, object> check, CancellationToken cancellationToken)
    {
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_request_id", Reply.RequestIdHelp);
        }

        var now = volumes.Current();
        if (volumes.Locate(projectId) is not { } at)
        {
            return Reply.Fail(requestId, now, "unknown_project", "No pinned project has that id. volume_list shows them; the user pins projects in Winhance-FS > Drive library.");
        }

        var scope = $"{tool}|{projectId}";
        if (cursor != null)
        {
            return Page(pager.Next(scope, cursor, limit));
        }

        if (at.State != ProjectState.Ready)
        {
            return Reply.Fail(requestId, now, Reply.Snake(at.State), at.Problem ?? "The project cannot be worked on now.", at.State switch { ProjectState.Offline => "offline", ProjectState.Ambiguous => "ambiguous", _ => "blocked" });
        }

        var ticket = jobs.Start(tool, $"{projectId}|{at.Path}|{at.Volume?.Generation}", (_, ct) => Task.FromResult(check(ct)));
        try
        {
            for (var end = DateTime.UtcNow + Foreground; DateTime.UtcNow < end; await Task.Delay(50, cancellationToken))
            {
                if (jobs.Status(ticket.JobId) is not { EndedUtc: not null } job)
                {
                    continue;
                }

                if (job.State != AgentJobState.Done || Reply.Result(job) is not JsonObject data)
                {
                    return Reply.Fail(requestId, volumes.Current(), job.ReasonCode ?? "failed", job.ReasonCode == "source_removed" ? "The project's drive was removed while it was being looked at. Nothing was concluded." : job.Error ?? "The check did not finish.", job.State == AgentJobState.Cancelled ? "cancelled" : "failed");
                }

                return Page(pager.First(scope, data, limit, since));
            }
        }
        catch (OperationCanceledException)
        {
            jobs.Unsubscribe(ticket.JobId, ticket.SubscriptionId);
            throw;
        }

        return Reply.Queued(requestId, now, ticket, at.Project.VolumeId);

        string Page(ResultPage page) => page.IsRefused
            ? Reply.Fail(requestId, now, page.Problem!, ResultPager.Explain(page.Problem), page.Problem == "stale_cursor" ? "stale" : "failed")
            : Reply.Of(
                requestId,
                now,
                page.Data!,
                page.Problem == "unchanged" || page.Data!["partial"] == null ? "ok" : "partial",
                volumeId: at.Project.VolumeId,
                reasonCode: page.Problem,
                nextCursor: page.NextCursor,
                deltaToken: page.DeltaToken);
    }
}
