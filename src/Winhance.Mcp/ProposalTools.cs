using System.ComponentModel;
using ModelContextProtocol.Server;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Mcp;

/// <summary>
/// Plan D8: tools that PROPOSE changes. They check the request and write a proposal to the queue folder; they never
/// move, rename or delete anything. The user approves or rejects the proposal in the Winhance-FS app, which runs only
/// the items the user ticks (with undo) and writes the result back for <c>proposal_status</c>.
/// </summary>
[McpServerToolType]
public sealed class ProposalTools(IChangeProposalQueue queue)
{
    private const string Approval =
        "Nothing is changed by this tool: it writes a proposal that the user reviews in the Winhance-FS app (a notice " +
        "'An assistant proposes N changes'), ticks the items to run and approves or rejects. Approved items can be " +
        "undone in the app. Proposals expire after 24 hours. Call proposal_status with the returned proposalId to learn " +
        "what the user decided and what was done.";

    [McpServerTool(Name = "propose_moves", Title = "Propose moving files (the user approves in the app)", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Proposes moving files or folders into a folder. " + Approval + " Each item is checked first: it must exist, " +
                 "must not be a drive, part of Windows, an installed program, program settings (AppData) or one of the user's main " +
                 "folders themselves; a folder cannot go into itself; an item whose name is already taken in the destination is " +
                 "refused as a name conflict. Refused items are listed with the reason.")]
    public string ProposeMoves(
        McpServer server,
        [Description("Full paths of the files or folders to move (up to 500).")] string[] paths,
        [Description("Full path of the existing folder to move them into.")] string destinationFolder,
        [Description("Why, in a sentence the user will read (for example 'Sort the 2019 holiday photos into one folder').")] string reason)
    {
        if (paths is not { Length: > 0 })
        {
            return Out.Error("Give at least one path to move.");
        }

        return Submit(ProposedChangeKind.Move, paths.Select(p => new ProposedItem(p, destinationFolder)).ToList(), reason, server);
    }

    [McpServerTool(Name = "propose_renames", Title = "Propose renaming files (the user approves in the app)", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Proposes new names for files or folders (in the same folder). " + Approval + " Each item is checked first: it " +
                 "must exist and not be protected (drives, Windows, installed programs, AppData, the user's main folders); the " +
                 "new name must be a valid Windows name without a folder; a name already taken (or given twice) is refused as a " +
                 "name conflict.")]
    public string ProposeRenames(
        McpServer server,
        [Description("Full paths of the files or folders to rename.")] string[] paths,
        [Description("The new name of each item, in the same order as paths (a name only, such as 'Holiday 2019.jpg').")] string[] newNames,
        [Description("Why, in a sentence the user will read.")] string reason)
    {
        if (paths is not { Length: > 0 })
        {
            return Out.Error("Give at least one path to rename.");
        }

        if (newNames == null || newNames.Length != paths.Length)
        {
            return Out.Error("Give one new name per path (paths and newNames must have the same length).");
        }

        return Submit(ProposedChangeKind.Rename, paths.Select((p, i) => new ProposedItem(p, newNames[i])).ToList(), reason, server);
    }

    [McpServerTool(Name = "propose_recycle", Title = "Propose deleting files to the Recycle Bin (the user approves in the app)", ReadOnly = false, Destructive = false, Idempotent = false, OpenWorld = false)]
    [Description("Proposes sending files or folders to the Recycle Bin (never a permanent delete). " + Approval + " Each item is " +
                 "checked first: it must exist, not be protected (drives, Windows, installed programs, AppData, the user's main " +
                 "folders) and be on a drive with a Recycle Bin (not USB sticks, memory cards or network drives).")]
    public string ProposeRecycle(
        McpServer server,
        [Description("Full paths of the files or folders to send to the Recycle Bin.")] string[] paths,
        [Description("Why, in a sentence the user will read (for example 'These 12 installers are already installed').")] string reason)
    {
        if (paths is not { Length: > 0 })
        {
            return Out.Error("Give at least one path.");
        }

        return Submit(ProposedChangeKind.Recycle, paths.Select(p => new ProposedItem(p)).ToList(), reason, server);
    }

    [McpServerTool(Name = "proposal_status", Title = "What happened to a proposal", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reports a proposal made with propose_moves, propose_renames or propose_recycle: 'pending' (waiting for the " +
                 "user), 'done' (approved: each item's outcome is done, skipped, failed or notTicked), 'rejected', 'expired' or " +
                 "'undone'. Without an id, lists the latest proposals.")]
    public string ProposalStatus(
        [Description("The proposalId a propose_ tool returned. Leave empty to list the latest proposals.")] string? id = null,
        [Description("When listing: how many, 1-50 (default 10).")] int limit = 10)
    {
        var now = DateTime.UtcNow;
        if (!string.IsNullOrWhiteSpace(id))
        {
            var proposal = queue.Load(id.Trim());
            return proposal == null
                ? Out.Error($"No proposal with the id '{id}'.", "Call proposal_status without an id to list the proposals.")
                : Out.Json(Describe(proposal, now, withItems: true));
        }

        var list = queue.List().Take(Math.Clamp(limit, 1, 50)).Select(p => Describe(p, now, withItems: false)).ToList();
        return Out.Json(new { proposals = list, queueFolder = queue.Folder });
    }

    private string Submit(ProposedChangeKind kind, List<ProposedItem> items, string? reason, McpServer? server)
    {
        var client = server?.ClientInfo is { } info ? (string.IsNullOrWhiteSpace(info.Title) ? info.Name : info.Title) : null;
        ProposalSubmitResult result;
        try
        {
            result = queue.Submit(kind, items, reason ?? string.Empty, client);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Out.Error($"Could not write the proposal to {queue.Folder}: {ex.Message}");
        }

        var refused = result.Refused.Select(r => new { path = r.Path, to = r.To, reason = r.Reason }).ToList();
        if (result.Proposal is not { } proposal)
        {
            return Out.Json(new
            {
                error = "Nothing to propose: every item was refused. Nothing was changed.",
                refused,
            });
        }

        return Out.Json(new
        {
            proposalId = proposal.Id,
            status = "pending",
            proposed = proposal.Changes.Count,
            expires = proposal.ExpiresUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            items = proposal.Changes.Select(Item).ToList(),
            refused = refused.Count == 0 ? null : refused,
            note = "Nothing was changed. The user reviews this proposal in the Winhance-FS app (it must be running to show " +
                   "the notice) and approves or rejects it. Call proposal_status with the proposalId to learn the outcome.",
        });
    }

    private static object Item(ProposedChange c) => new
    {
        number = c.Number,
        path = c.Path,
        type = c.IsFolder ? "folder" : "file",
        to = c.Kind == ProposedChangeKind.Recycle ? "Recycle Bin" : c.Target,
        outcome = c.Outcome == ProposedChangeOutcome.Pending ? null : Camel(c.Outcome.ToString()),
        error = c.Error,
    };

    private static object Describe(ChangeProposal p, DateTime nowUtc, bool withItems)
    {
        var state = p.IsExpiredAt(nowUtc) ? ProposalState.Expired : p.State;
        return new
        {
            proposalId = p.Id,
            status = Camel(state.ToString()),
            kind = p.Kind switch { ProposedChangeKind.Move => "move", ProposedChangeKind.Rename => "rename", _ => "recycle" },
            reason = p.Reason,
            items = p.Changes.Count,
            created = p.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            expires = p.ExpiresUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            decided = p.DecidedUtc?.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            summary = state == ProposalState.Expired && p.State == ProposalState.Pending
                ? "Expired before it was approved; nothing was changed."
                : p.Summary,
            changes = withItems ? p.Changes.Select(Item).ToList() : null,
            refused = withItems && p.Refused.Count > 0 ? p.Refused.Select(r => new { path = r.Path, to = r.To, reason = r.Reason }).ToList() : null,
        };
    }

    private static string Camel(string s) => s.Length == 0 ? s : char.ToLowerInvariant(s[0]) + s[1..];
}
