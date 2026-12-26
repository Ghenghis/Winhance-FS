using System.ComponentModel;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Mcp;

/// <summary>What a moved project left behind (agent contract WF-16, WF-18, WF-46). Nothing the user has is changed.</summary>
[McpServerToolType]
public sealed class PathsTools(IVolumeIdentityService volumes, IPathAudit audit, IAgentJobs jobs) : IAgentTools
{
    [McpServerTool(Name = "path_audit", Title = "Paths a moved project left behind", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds what still names a pinned project's old folder after its drive changed letter or the folder moved: Unity Hub, " +
                 "Unity, Godot, Unreal, VS Code and Rider lists, MCP client and project settings, shortcuts, links, and scheduled tasks " +
                 "such as a backup that would write to another drive. Also lists assets a Unity or Godot project uses and no longer has. " +
                 "Runs as a job: poll job_status with the jobId; data.result has broken, affected, proposedTargets (field by field, before " +
                 "and after), unsupported (with the reason), notChecked (what could not be looked at) and, when something can be fixed, a " +
                 "planId for propose_repair with operation patch_refs. Changes nothing itself.")]
    public string PathAudit(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The projectId from volume_list.")] string projectId,
        [Description("Most entries in each list of the result, 1-100 (default 50); the totals are always given.")] int limit = 50,
        McpServer? server = null)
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

        var size = Math.Clamp(limit, 1, 100);
        var client = server?.ClientInfo is { } info ? (string.IsNullOrWhiteSpace(info.Title) ? info.Name : info.Title) : null;
        var ticket = jobs.Start("path_audit", $"{projectId}|{now.Generation}|{at.State}|{size}|{client}", async (progress, cancel) =>
            Result(await audit.AuditAsync(projectId, progress, cancel) ?? throw new InvalidOperationException("The project was unpinned meanwhile."), size, client));
        return Reply.Queued(requestId, now, ticket, at.Project.VolumeId);
    }

    private object Result(PathAuditReport report, int size, string? client)
    {
        var plan = audit.Propose(report, client);
        var fixes = report.Broken.Where(b => b.After != null).ToList();
        var left = report.Broken.Where(b => b.After == null).ToList();
        return new
        {
            projectState = Reply.Snake(report.State),
            broken = report.Broken.Take(size).Select(b => new { targetId = b.Id, source = b.Source, place = b.Place, field = b.Field.Length > 0 ? b.Field : null, state = b.State, path = b.Before, inProject = b.InProjectId, problem = b.Problem }),
            brokenTotal = report.Broken.Count,
            affected = report.Affected.Select(a => new { projectId = a.ProjectId, name = a.Name }),
            proposedTargets = fixes.Take(size).Select(b => new { targetId = b.Id, before = b.Before, after = b.After }),
            proposedTotal = fixes.Count,
            unsupported = left.Take(size).Select(b => new { targetId = b.Id, reason = b.WhyNoFix }),
            unsupportedTotal = left.Count,
            missingAssets = report.Assets.Take(size).Select(a => new { id = a.Id, kind = a.Kind, state = a.State, usedBy = a.UsedBy, uses = a.Uses, foundAt = a.FoundAt, foundInProject = a.FoundInProjectId, suggestion = a.Suggestion }),
            missingAssetsTotal = report.Assets.Count,
            unity = report.Unity is not { } u ? null : new
            {
                kind = u.Kind,
                editorVersion = u.EditorVersion,
                hubVersion = u.HubVersion,
                scenes = u.Scenes,
                scenesNotDownloaded = u.SceneStubs,
                scripts = u.Scripts,
                buildScenes = u.BuildScenes.Take(size),
                missingBuildScenes = u.MissingBuildScenes.Take(size),
            },
            notChecked = report.NotChecked,
            planId = plan?.Id,
            operation = plan?.Operation,
            planExpires = plan == null ? null : Reply.Iso(plan.ExpiresUtc),
            nextAction = plan != null ? "Show the user proposedTargets, then call propose_repair with this planId and operation patch_refs. The user approves it in Winhance-FS."
                : report.Broken.Count > 0 ? "Nothing here can be changed for the user. Tell them what unsupported says."
                : report.IsAllClear ? "Nothing names an old folder of this project."
                : "What was looked at does not name an old folder, but not everything was. Tell the user what notChecked says; it is not an all-clear.",
        };
    }
}
