using System.ComponentModel;
using System.Text.Json.Nodes;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Mcp;

/// <summary>
/// Projects, their copies and the work that is only in one of them (agent contract WF-13, WF-14, WF-15, WF-19). Only
/// reads files: no Git command, hook or project code runs. Remote addresses are given without user names or passwords.
/// </summary>
[McpServerToolType]
public sealed class ProjectTools(IVolumeIdentityService volumes, IProjectInventory inventory, IAgentJobs jobs, IPathAliases names) : IAgentTools
{
    private const string Kind = "project_inventory";

    [McpServerTool(Name = Kind, Title = "Projects, their copies and what is only in one", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds the Git, Unity, Godot and Unreal projects below a folder and compares their copies. projects: each project with " +
                 "workIn, the variant to work in (null while the evidence does not decide it: ask the user to pin one). variants: every " +
                 "place, by kind (authoring, linked_worktree, validation_clone, clone, copy, player_build, bare_repository, submodule), " +
                 "with branch, commit, engine details and its local work. matchEvidence: what ties variants together and what was " +
                 "compared. unprotected: variants whose work was not proven to exist elsewhere; protect_unique means it is only there. " +
                 "The same remote address is never proof. projectId only groups variants here: the other tools take a variant's " +
                 "pinnedProjectId, and one without it has to be pinned by the user first. Nothing is run or changed. Starts a job " +
                 "and answers queued: read the result with job_status, then further pages here with nextCursor.")]
    public string Inventory(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("Where to look: a rootRef of volume_list or project_brief (volumeId:folder/below), a short name (@games/below), or the projectId of a pinned project.")] string rootRef,
        [Description("nextCursor of the previous page; or the jobId of an inventory, for its result.")] string? cursor = null,
        [Description("Most variants per page, 1-100 (default 25). The first page of a search someone else started is as long as they asked.")] int limit = 25,
        [Description("deltaToken of an earlier inventory: when nothing changed since, nothing is listed.")] string? since = null)
    {
        var now = volumes.Current();
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, now, "invalid_request_id", Reply.RequestIdHelp);
        }

        if (string.IsNullOrWhiteSpace(rootRef) || rootRef.Length > 1024)
        {
            return Reply.Fail(requestId, now, "invalid_root", "rootRef is a rootRef of volume_list or project_brief.");
        }

        var root = inventory.Find(names.RootRef(rootRef));
        if (root.Folder == null)
        {
            return Reply.Fail(requestId, now, root.Reason!, root.Problem!, root.Reason is "offline" or "ambiguous" ? root.Reason : "blocked");
        }

        var size = Math.Clamp(limit, 1, 100);
        if (!string.IsNullOrEmpty(cursor))
        {
            return Page(requestId, now, root, cursor, size);
        }

        var ticket = jobs.Start(Kind, $"{root.Folder.ToUpperInvariant()}|{root.Volume!.Id}|{root.Volume.Generation}|{since}",
            async (progress, cancellationToken) => ProjectInventoryPage.Of(await inventory.ScanAsync(root, progress, cancellationToken), 0, size, since));
        return Reply.Queued(requestId, now, ticket, root.Volume.Id);
    }

    private string Page(string requestId, VolumeSnapshot now, InventoryRoot root, string cursor, int size)
    {
        var offset = 0;
        string? id;
        JsonNode? finished = null;
        if (jobs.Status(cursor) is { Kind: Kind } job)
        {
            if (job.State is AgentJobState.Queued or AgentJobState.Running)
            {
                return Reply.Of(requestId, now, new { jobId = job.JobId, state = Reply.Snake(job.State), completed = job.Completed, total = job.Total, unit = job.Unit }, "queued", volumeId: root.Volume!.Id);
            }

            if (job.State != AgentJobState.Done)
            {
                return Reply.Fail(requestId, now, job.ReasonCode ?? "failed", job.Error ?? "The inventory was stopped.", job.State == AgentJobState.Cancelled ? "cancelled" : "failed");
            }

            finished = Reply.Result(job);
            id = (string?)finished?["inventoryId"];
        }
        else
        {
            id = ProjectInventoryPage.ReadCursor(cursor, out offset);
        }

        if (id == null || inventory.Recent(id) is not { } result || result.Root.Volume?.Id != root.Volume!.Id || !string.Equals(result.Root.Folder, root.Folder, StringComparison.OrdinalIgnoreCase))
        {
            return Reply.Fail(requestId, now, "stale_cursor", "That inventory is no longer kept, or it is of another folder. Start again without a cursor.", "stale");
        }

        if (result.Generation != root.Volume.Generation)
        {
            return Reply.Fail(requestId, now, "stale_volume", "The drive was attached again since. Start again without a cursor.", "stale");
        }

        var page = finished == null ? Reply.Fit(size, rows => ProjectInventoryPage.Of(result, offset, rows, null)) : null;
        return Reply.Of(requestId, now, finished ?? (object)page!, result.IsPartial ? "partial" : "ok", "cache", root.Volume.Id, result.LeftOut, result.IsPartial ? "not_all_read" : null,
            page == null ? (string?)finished!["nextCursor"] : page.NextCursor, result.Token);
    }
}

/// <summary>One page of an inventory, as an assistant reads it: whole projects are listed, variants are paged.</summary>
internal sealed record ProjectInventoryPage(string InventoryId, int Total, IEnumerable<object> Projects, IEnumerable<object> Variants, IEnumerable<object> MatchEvidence, IEnumerable<object> Unprotected)
{
    private const int MostMatches = 20;
    private const int MostFiles = 5;
    private const int MostNames = 10;

    public bool? Unchanged { get; init; }

    /// <summary>Gets a value indicating whether part of the folder could not be looked through.</summary>
    public bool? Partial { get; init; }

    public IReadOnlyList<string>? LeftOut { get; init; }

    public string? NextCursor { get; init; }

    public string DeltaToken { get; init; } = string.Empty;

    public static ProjectInventoryPage Of(ProjectInventoryResult result, int offset, int size, string? since)
    {
        var all = result.Projects.SelectMany(p => p.Checkouts.Select(c => (Project: p, Checkout: c))).ToList();
        var unchanged = since == result.Token;
        var rows = unchanged ? new() : all.Skip(offset).Take(size).ToList();
        return new ProjectInventoryPage(
            result.Id,
            all.Count,
            rows.Select(r => r.Project).Distinct().Select(p => new { projectId = p.Id, name = p.Name, engine = p.Engine, workIn = p.WorkIn, choice = p.Choice, reason = p.Reason, variants = p.Checkouts.Count }),
            rows.Select(r => Variant(r.Project, r.Checkout)),
            rows.SelectMany(r => r.Project.Matches.Where(m => m.From == r.Checkout.Id).Take(MostMatches)).Select(m => new { from = m.From, to = m.To, kind = m.Kind, result = m.Result, detail = m.Detail }),
            rows.Where(r => r.Checkout.Kind != CheckoutKind.PlayerBuild && r.Checkout.Coverage.Decision != CoverageDecision.VerifiedCopy).OrderByDescending(r => r.Checkout.Coverage.Decision).Select(r => new
            {
                variantId = r.Checkout.Id,
                decision = Reply.Snake(r.Checkout.Coverage.Decision),
                reason = r.Checkout.Coverage.Reason,
                onlyHere = Some(r.Checkout.Coverage.OnlyHere.Select(o => new { kind = o.Kind, name = o.Name }), MostNames),
                files = Some(r.Checkout.Work.Files.Select(f => new { path = f.Path, why = Reply.Snake(f.Kind), size = Out.Size(f.Bytes) }), MostFiles),
            }))
        {
            Unchanged = unchanged ? true : null,
            Partial = result.IsPartial ? true : null,
            LeftOut = result.LeftOut.Count > 0 ? result.LeftOut : null,
            NextCursor = !unchanged && offset + rows.Count < all.Count ? Reply.WriteCursor(result.Id, offset + rows.Count) : null,
            DeltaToken = result.Token,
        };
    }

    /// <summary>The inventory a cursor belongs to; null when it is not one of ours.</summary>
    public static string? ReadCursor(string cursor, out int offset)
    {
        offset = 0;
        var bytes = new byte[768];
        if (cursor.Length > 768 || !Convert.TryFromBase64String(cursor, bytes, out var length))
        {
            return null;
        }

        var id = System.Text.Encoding.UTF8.GetString(bytes, 0, length).Split(':')[0];
        return Reply.ReadCursor(cursor, id, out offset) ? id : null;
    }

    private static object Variant(ProjectFamily project, ProjectCheckout c) => new
    {
        variantId = c.Id,
        projectId = project.Id,
        kind = Reply.Snake(c.Kind),
        rootRef = c.VolumeId == null ? null : $"{c.VolumeId}:{c.RelativePath.Replace('\\', '/')}",
        path = c.VolumeCertain ? c.Folder : null,
        pinnedProjectId = c.PinnedId,
        outsideRoot = c.OutsideRoot ? true : (bool?)null,
        branch = c.Branch,
        commit = c.Commit?[..12],
        committed = c.CommitUtc is { } utc ? Reply.Iso(utc) : null,
        remote = c.Remote,
        because = c.Because,
        protection = Reply.Snake(c.Coverage.Decision),
        engines = Some(c.Engines.Select(e => new
        {
            engine = e.Engine,
            name = e.Name,
            folder = e.Folder.Length > 0 ? e.Folder : null,
            version = e.Version,
            mainScene = e.MainScene,
            scenes = Some(e.Scenes, MostNames),
            assetRoots = Some(e.AssetRoots, MostNames),
            exportPresets = Some(e.ExportPresets, MostNames),
            missingLinks = Some(e.MissingLinks.Select(l => new { what = l.What, target = l.Target }), MostNames),
        }), MostNames),
        work = Work(c.Work),
    };

    private static object Work(LocalWork w) => new
    {
        state = w.State,
        // A count that was not made is left out, never given as zero.
        changed = w.FilesRead ? w.Changed : (int?)null,
        staged = w.StagedRead ? w.Staged : (int?)null,
        deleted = w.FilesRead ? w.Deleted : (int?)null,
        conflicts = w.FilesRead ? w.Conflicts : (int?)null,
        untracked = w.FilesRead ? w.Untracked : (int?)null,
        ignored = w.FilesRead ? w.Ignored : (int?)null,
        toolFiles = w.FilesRead ? w.ToolFiles : (int?)null,
        lfsNotHere = w.LfsNotHere > 0 ? w.LfsNotHere : (int?)null,
        stashes = w.CommitsRead ? w.Stashes : (int?)null,
        commitsNotPushed = w.CommitsRead ? w.NotPushed : (int?)null,
        notPushed = Some(w.Unpushed.Select(u => new { name = u.Name, commits = u.Commits }), MostNames),
        attached = Some(w.Attached.OrderBy(a => a.State switch { "has_work" => 0, "unknown" => 1, _ => 2 }).Select(a => new { name = a.Name, relation = a.Relation, state = a.State, branch = a.Branch, detail = a.Detail }), MostNames),
        inProgress = w.InProgress,
        unknown = Some(w.Unknown, MostNames),
    };

    private static List<T>? Some<T>(IEnumerable<T> items, int most) => items.Take(most).ToList() is { Count: > 0 } some ? some : null;
}
