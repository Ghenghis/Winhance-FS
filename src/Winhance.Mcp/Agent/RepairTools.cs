using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Mcp;

/// <summary>
/// Hands a plan to the user (agent contract WF-30). It names a plan an inspection made; it cannot make, change, approve
/// or run one, and there is no tool here that can.
/// </summary>
[McpServerToolType]
public sealed class RepairTools(IRepairQueue queue, IVolumeIdentityService volumes) : IAgentTools
{
    /// <summary>Where the user finds a proposal.</summary>
    private const string ReviewIn = "Winhance-FS > File Manager > Projects > Repairs";

    [McpServerTool(Name = "propose_repair", Title = "Ask the user to review a plan", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Queues a plan for the user's review in the Winhance-FS app. The planId comes from an inspection (path_audit, " +
                 "access_diagnose, storage_plan...) and names a fixed plan: nothing in it can be changed here. Nothing runs: the user " +
                 "sees every step, approves or rejects it in the app, and can undo it there. There is no tool that approves or runs a " +
                 "plan. Call again with the same requestId and arguments to learn what was decided (state).")]
    public string Propose(
        McpServer server,
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The planId an inspection returned. It is valid for 24 hours and for the drives as they were.")] string planId,
        [Description("The operation the plan is for.")]
        [AllowedValues("patch_refs", "copy_verified", "request_close", "repair_acl", "restore_letter", "folder_mount", "eject", "guard_backup")] string operation)
    {
        var now = volumes.Current();
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, now, "invalid_request_id", Reply.RequestIdHelp);
        }

        var client = server.ClientInfo?.Name;
        var result = queue.Propose(requestId, planId, operation, string.IsNullOrWhiteSpace(client) ? "An unnamed client" : client);
        if (result.Proposal is not { } proposal)
        {
            return Reply.Fail(requestId, now, result.ReasonCode!, result.Problem!, result.ReasonCode switch
            {
                "operation_off" => "unsupported",
                "plan_unavailable" or "volume_changed" or "plan_used" => "stale",
                "queue_full" => "blocked",
                _ => "failed",
            });
        }

        return Reply.Of(requestId, now, new
        {
            proposalId = proposal.Id,
            reviewIn = ReviewIn,
            expiresAt = Reply.Iso(proposal.ExpiresUtc),
            state = Reply.Snake(proposal.State),
            summary = proposal.Summary ?? "Waiting for the user. Nothing was changed.",
        });
    }
}
