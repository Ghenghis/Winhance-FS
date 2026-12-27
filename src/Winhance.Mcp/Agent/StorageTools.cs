using System.ComponentModel;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Repairs;

namespace Winhance.Mcp;

/// <summary>
/// Storage plans (agent contract WF-20, WF-21, WF-22, WF-24): what a place holds, what is protected and what could be
/// freed, backed up, retired or moved. A plan changes nothing; what comes of it goes through propose_recycle.
/// </summary>
[McpServerToolType]
public sealed class StorageTools(IStoragePlanner planner, IVolumeIdentityService volumes, IStorageMeter meter, IAgentJobs jobs, ICopyPlanner copies, IPathAliases names) : IAgentTools
{
    private const int MaxReasons = 20;
    private const int MaxModels = 25;

    [McpServerTool(Name = "storage_plan", Title = "What takes the space, and what may go", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads every file below a folder on one of the user's drives and sorts what it takes on the disk into four numbers " +
                 "that never overlap: verifiedBytes (exact copies compared in full, or verified elsewhere), conditionalBytes (likely, " +
                 "only on the condition the reason names), protectedBytes (never offered; unknown files are here too) and " +
                 "recycleBinBytes. goal: inspect (what could be freed, with AI models of Ollama and LM Studio), backup (what a backup " +
                 "must hold and may leave out), retire (what would be lost if the place were erased) or relocate (what can move to " +
                 "another drive). Sparse and compressed files count for the room they take, hard links once, cloud files are never " +
                 "fetched. It runs as a job: poll job_status with the jobId; the plan is its result. It changes nothing. Give the " +
                 "paths of candidates that are not blocked to propose_recycle when the user wants them gone; the user approves there. " +
                 "With copyTo, backup and relocate also prepare a copy (copy.planId, not planId): give it to propose_repair with operation " +
                 "copy_verified. It copies the whole folder, also what the plan would leave out; relocating a model folder of Ollama or " +
                 "LM Studio copies its complete models, and copy.notCopied names the rest. nextCursor lists the rest of the candidates, " +
                 "then every file or folder the plan leaves out and why.")]
    public string Plan(
        McpServer server,
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("Where to look: rootRef from volume_list or project_brief, 'volumeId:folder/on/the/drive', or a short name (@games/below). 'volumeId:' is the whole drive.")] string rootRef,
        [Description("inspect, backup, retire or relocate.")] string goal,
        [Description("nextCursor of a finished plan, for more of it. Give the same rootRef and goal; nothing is read again.")] string? cursor = null,
        [Description("Most candidates or omissions per answer, 1-100 (default 20). The first answer of a plan someone else started is as long as they asked.")] int limit = 20,
        [Description("For backup and relocate: the folder the copy goes into, 'volumeId:folder/on/the/drive'. Nothing is copied before the user approves it.")] string? copyTo = null)
    {
        var now = volumes.Current();
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, now, "invalid_request_id", Reply.RequestIdHelp);
        }

        if (goal is not ("inspect" or "backup" or "retire" or "relocate"))
        {
            return Reply.Fail(requestId, now, "invalid_goal", "goal is inspect, backup, retire or relocate.");
        }

        var place = Place(now, names.RootRef(rootRef));
        if (place.Folder is not { } folder || place.Volume is not { Root: { } root } volume)
        {
            return Reply.Fail(requestId, now, place.Code!, place.Problem!, place.Status);
        }

        var target = string.IsNullOrEmpty(copyTo) ? place : Place(now, names.RootRef(copyTo));
        if (target.Folder == null)
        {
            return Reply.Fail(requestId, now, target.Code == "invalid_root_ref" ? "invalid_copy_to" : target.Code!, "copyTo: " + target.Problem, target.Status);
        }

        if (!string.IsNullOrEmpty(copyTo) && goal is not ("backup" or "relocate"))
        {
            return Reply.Fail(requestId, now, "invalid_copy_to", "copyTo is for the goals backup and relocate.");
        }

        var asked = Enum.Parse<StorageGoal>(goal, ignoreCase: true);
        var size = Math.Clamp(limit, 1, 100);
        if (!string.IsNullOrEmpty(cursor))
        {
            return More(requestId, now, volume, folder, asked, cursor, size);
        }

        if (!Directory.Exists(folder))
        {
            return Reply.Fail(requestId, now, "not_found", "That folder is not on the drive.");
        }

        if (GoesThroughLink(root, folder))
        {
            return Reply.Fail(requestId, now, "link", "The path goes through a link to another place. Give the real folder.", "blocked");
        }

        var client = Caller.NameOf(server);
        var copy = string.IsNullOrEmpty(copyTo) ? string.Empty : $"|{target.Volume!.Id}|{target.Volume.Generation}|{target.Folder.ToUpperInvariant()}|{client}";
        var ticket = jobs.Start("storage_plan", $"1|{volume.Id}|{volume.Generation}|{folder.ToUpperInvariant()}|{goal}{copy}", async (progress, stop) =>
        {
            var plan = await planner.MakeAsync(new StorageRequest(asked, new[] { folder }), progress, stop);
            return Describe(plan, 0, size, out _, copy.Length == 0 ? null : Copy(asked, folder, target.Folder, client, stop));
        });
        return Reply.Queued(requestId, now, ticket, volume.Id);
    }

    /// <summary>A copy for the user's review: of the whole folder, or, when a model folder moves, of all its models that are
    /// complete. A backup of a model folder holds everything in it, like any other.</summary>
    private object Copy(StorageGoal goal, string folder, string destination, string? client, CancellationToken stop)
    {
        try
        {
            var store = goal == StorageGoal.Relocate ? ModelFolder(folder) : null;
            var models = store?.Models.Where(m => m.Problem == null).Select(m => m.Name).ToList();
            var plan = models is { Count: > 0 } ? copies.PlanModels(folder, models, destination, client, stop) : copies.PlanCopy(folder, destination, client, null, stop);
            var left = models is { Count: > 0 } ? store!.Models.Where(m => m.Problem != null).Select(m => $"{m.Name}: {m.Problem}").Append("files in this folder that belong to none of its models, if there are any").ToList() : null;
            return new { planId = plan.Id, operation = plan.Operation, title = plan.Title, expiresAt = Reply.Iso(plan.ExpiresUtc), notes = plan.Notes, notCopied = left };
        }
        catch (InvalidOperationException ex)
        {
            return new { problem = ex.Message };
        }
    }

    /// <summary>The model store a folder is; null for any other. An LM Studio store is two levels of folders with a model file
    /// somewhere below, and so is many a folder of projects: there only the folders LM Studio itself uses count.</summary>
    private ModelStore? ModelFolder(string folder) =>
        copies.ReadModels(folder) is { } store && (store.Kind == ModelStores.Ollama || copies.ModelFolders().Contains(folder.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)) ? store : null;

    /// <summary>A place given as 'volumeId:folder', or what is wrong with it as a code, a sentence and a status.</summary>
    private static (KnownVolume? Volume, string? Folder, string? Code, string? Problem, string Status) Place(VolumeSnapshot now, string? reference)
    {
        var at = (reference ?? string.Empty).IndexOf(':');
        var volumeId = at < 0 ? reference : reference![..at];
        if (now.Volumes.FirstOrDefault(v => v.Id == volumeId) is not { } volume)
        {
            return (null, null, "unknown_volume", "No drive has that id. Get rootRef from volume_list or project_brief.", "failed");
        }

        if (volume.Root is not { } root)
        {
            return (volume, null, "offline", $"{volume.DisplayName} is not connected.", "offline");
        }

        if (volume.Match == VolumeMatch.Ambiguous)
        {
            return (volume, null, "ambiguous_volume", volume.Problem ?? "Two drives report the same identity.", "ambiguous");
        }

        var (folder, problem) = Folder(root, at < 0 ? string.Empty : reference![(at + 1)..]);
        return (volume, folder, folder == null ? "invalid_root_ref" : null, problem, "failed");
    }

    /// <summary>The next page of a plan that is finished.</summary>
    private string More(string requestId, VolumeSnapshot now, KnownVolume volume, string folder, StorageGoal goal, string cursor, int size)
    {
        var offset = 0;
        var plan = PlanOf(cursor) is { } id && Reply.ReadCursor(cursor, id, out offset) ? planner.Load(id) : null;
        if (plan is not { Places: [var place] } || plan.Goal != goal || place.VolumeId != volume.Id || !place.Path.Equals(folder, StringComparison.OrdinalIgnoreCase))
        {
            return Reply.Fail(requestId, now, "stale_cursor", "No plan of this folder and goal has that cursor. Call without a cursor to make one.");
        }

        if (place.Generation != volume.Generation)
        {
            return Reply.Fail(requestId, now, "stale_plan", "The drive was disconnected or changed letter since that plan. Make it again.", "stale");
        }

        string? next = null;
        var data = Reply.Fit(size, rows => Describe(plan, offset, rows, out next));
        return Reply.Of(requestId, now, data, plan.IsComplete ? "ok" : "partial", "cache", volume.Id, plan.Notes, nextCursor: next);
    }

    private static string? PlanOf(string cursor)
    {
        var bytes = new byte[768];
        if (cursor.Length > 768 || !Convert.TryFromBase64String(cursor, bytes, out var length))
        {
            return null;
        }

        var text = System.Text.Encoding.UTF8.GetString(bytes, 0, length);
        return text.LastIndexOf(':') is > 0 and var end ? text[..end] : null;
    }

    /// <summary>A plan as the tool's data. The list goes through the candidates, then through everything left out.</summary>
    /// <param name="copy">The copy prepared with it, if one was asked for.</param>
    private object Describe(StoragePlan plan, int offset, int size, out string? next, object? copy = null)
    {
        var candidates = plan.Candidates.Skip(offset).Take(size).ToList();
        var omitted = planner.Omissions(plan.Id, Math.Max(offset - plan.Candidates.Count, 0)).Take(size - candidates.Count).ToList();
        var end = offset + candidates.Count + omitted.Count;
        next = end < plan.Candidates.Count + plan.OmissionLines && candidates.Count + omitted.Count > 0 ? Reply.WriteCursor(plan.Id, end) : null;
        var first = offset == 0;
        var totals = plan.Totals;
        var receipt = planner.Receipt(plan.Id);
        return new
        {
            verifiedBytes = totals.VerifiedBytes,
            conditionalBytes = totals.LikelyBytes,
            protectedBytes = totals.ProtectedBytes,
            recycleBinBytes = totals.RecycleBinBytes,
            planId = plan.Id,
            goal = Reply.Snake(plan.Goal),
            copy,
            madeAt = Reply.Iso(plan.MadeUtc),
            complete = plan.IsComplete,
            reasons = plan.Reasons.Take(first ? MaxReasons : 0).Select(r => new { @class = Reply.Snake(r.Class), reason = r.Text, files = r.Files, bytes = r.Bytes, examples = r.Examples.Take(2) }),
            files = totals.Files,
            logicalBytes = totals.LogicalBytes,
            allocatedBytes = totals.AllocatedBytes,
            thinFiles = Some(totals.ThinFiles),
            extraHardLinks = Some(totals.ExtraNames),
            onlineOnlyFiles = Some(totals.OnlineOnlyFiles),
            linksNotFollowed = Some(totals.LinksNotFollowed),
            includedFiles = plan.Goal == StorageGoal.Inspect ? (long?)null : plan.IncludedFiles,
            destinationBytesNeeded = plan.Goal == StorageGoal.Inspect ? (long?)null : plan.DestinationBytes,
            candidates = candidates.Select(c => new
            {
                number = c.Number,
                kind = Reply.Snake(c.Kind),
                name = c.Name,
                bytes = c.Bytes,
                verified = c.IsVerified,
                paths = c.Items.Count > 0 ? c.Items.Select(i => i.Path) : null,
                keptCopy = c.KeptCopy,
                reason = c.Reason,
                blocked = c.Blocked,
            }),
            candidatesTotal = plan.Candidates.Count + plan.CandidatesNotListed,
            models = first && plan.Models.Count > 0
                ? plan.Models.Take(MaxModels).Select(m => new
                {
                    name = m.Name,
                    program = m.Program,
                    revision = m.Revision,
                    architecture = m.Architecture,
                    size = m.SizeLabel,
                    quantization = m.Quantization,
                    bytes = m.Bytes,
                    freesBytes = m.FreesBytes,
                    complete = m.IsComplete,
                    customRisk = m.CustomRisk.Count > 0 ? m.CustomRisk : null,
                    sharedWith = m.SharedWith.Count > 0 ? m.SharedWith : null,
                    replacement = m.Replacement,
                })
                : null,
            modelsTotal = Some(plan.Models.Count),
            modelProgramsRunning = plan.ModelProgramsRunning.Count > 0 ? plan.ModelProgramsRunning : null,
            omittedFiles = plan.OmittedFiles,
            omittedBytes = plan.OmittedBytes,
            omissionsTotal = plan.OmissionLines,
            omissions = omitted.Select(o => new { path = o.Path, files = o.Files, bytes = o.Bytes, @class = Reply.Snake(o.Class), reason = o.Reason, keptInside = Some(o.Kept) }),
            problems = first && plan.ProblemCount > 0 ? new { count = plan.ProblemCount, first = plan.Problems.Take(5) } : null,
            notes = first ? plan.Notes : null,
            selectedBytes = receipt?.SelectedBytes,
            measuredBytes = receipt?.MeasuredBytes,
            nextCursor = next,
        };
    }

    private static long? Some(long count) => count > 0 ? count : null;

    /// <summary>The full path of a folder on the drive, or what is wrong with it.</summary>
    private static (string? Folder, string? Problem) Folder(string root, string relative)
    {
        var parts = relative.Replace('/', '\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (relative.Length > 1024 || parts.Any(p => p is "." or ".." or "?" || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            return (null, "After the drive's id comes a plain folder path: no '..', no stream or device name.");
        }

        // A plan keeps the long names of its folder, so one that was asked for by an old short name (ALONGF~1) is known by the same.
        var folder = parts.Length == 0 ? root : Path.Combine(root, string.Join('\\', parts));
        return (folder.Contains('~') ? Path.GetFullPath(folder) : folder, null);
    }

    private bool GoesThroughLink(string root, string folder)
    {
        for (var at = folder; at.Length > root.Length; at = Path.GetDirectoryName(at)!)
        {
            if (File.GetAttributes(at).HasFlag(FileAttributes.ReparsePoint) && meter.IsLink(at))
            {
                return true;
            }
        }

        return false;
    }
}
