using System.ComponentModel;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Mcp;

/// <summary>
/// Why a file operation fails (agent contract WF-11, WF-12, WF-35). It only looks: no program is closed, no permission
/// changed, no file downloaded, no drive unlocked. Window titles, account names and other people's ids are never returned.
/// </summary>
[McpServerToolType]
public sealed class AccessTools(IAccessDiagnosis access, IVolumeIdentityService volumes) : IAgentTools
{
    private const int MaxOwners = 10;

    [McpServerTool(Name = "access_diagnose", Title = "Why a file operation fails", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Explains why reading, writing, renaming or moving one file or folder fails, instead of guessing: the drive is away or " +
                 "locked, the path or a link is broken, a program has the file open (and which one), the permissions, antivirus or a " +
                 "policy, encryption, no space, a file that is only in the cloud, or too long a path. cause names it, nextStep is the " +
                 "least disruptive thing to do. sharing_violation is about a program, not about permissions: wait or have it closed, " +
                 "never change rights for it. Nothing is changed. When Winhance-FS could help, planId names a saved plan: it asks a " +
                 "program to close all its windows (never forced) or gives the user's own account one right. The user sees it only once " +
                 "you give it to propose_repair with planOperation; servicePlanId is one more request_close plan, for a service.")]
    public string Diagnose(
        McpServer server,
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("volumeId:relative/path with a volumeId from volume_list (forward slashes, no letter), a short name of its pathAliases (@games/Harbor), or a projectId for the project's own folder.")] string targetRef,
        [Description("read, write, rename or move: what failed.")] string operation,
        CancellationToken cancellationToken = default)
    {
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_request_id", Reply.RequestIdHelp);
        }

        AccessOperation? asked = operation switch
        {
            "read" => AccessOperation.Read,
            "write" => AccessOperation.Write,
            "rename" => AccessOperation.Rename,
            "move" => AccessOperation.Move,
            _ => null,
        };
        if (asked == null)
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_operation", "operation is read, write, rename or move.");
        }

        var report = access.Diagnose(targetRef, asked.Value, Caller.NameOf(server), cancellationToken);
        var now = volumes.Current();
        if (report.Refusal != null)
        {
            return Reply.Fail(requestId, now, report.Refusal, report.Summary);
        }

        var cause = Reply.Snake(report.Cause);
        return Reply.Of(
            requestId,
            now,
            new
            {
                cause,
                summary = report.Summary,
                owners = report.Owners.Take(MaxOwners).Select(o => new
                {
                    name = o.Name,
                    program = o.Program,
                    pid = o.ProcessId,
                    startedAt = Reply.Iso(o.StartedUtc),
                    startId = o.Started.ToString("x", System.Globalization.CultureInfo.InvariantCulture),
                    kind = Reply.Snake(o.Kind),
                    service = o.Service,
                    account = o.SameUser switch { true => "same", false => "other", null => "unknown" },
                    session = o.SameSession ? "same" : "other",
                    canClose = o.CanClose,
                    windows = o.CanClose ? o.Windows : (int?)null,
                    canRestart = o.CanRestart,
                    whyNot = o.WhyNot,
                    unsavedWork = o.ShowsUnsavedWork ? "shown" : "unknown",
                    files = o.Files.Count > 1 ? o.Files.Take(5) : null,
                }),
                requiredRights = report.RequiredRights,
                options = report.Options,
                nextStep = report.NextStep,
                path = report.Path,
                planId = report.PlanId,
                planOperation = report.PlanId == null ? null : report.PlanOperation,
                planTitle = report.PlanTitle,
                servicePlanId = report.ServicePlanId,
                servicePlanTitle = report.ServicePlanTitle,
            },
            status: report.Cause == AccessCause.OfflineVolume ? "offline" : report.IsCertain ? "ok" : "partial",
            volumeId: report.VolumeId,
            warnings: report.Owners.Count > MaxOwners ? report.Notes.Append($"Only {MaxOwners} of {report.Owners.Count} programs are listed.") : report.Notes,
            reasonCode: report.Cause == AccessCause.None ? null : cause);
    }
}
