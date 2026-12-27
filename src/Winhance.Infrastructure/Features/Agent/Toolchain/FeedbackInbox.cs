using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// The user's feedback, one JSON file each in a folder per project (WF-49). Nothing here decides by itself: there is no
/// time limit after which waiting counts as a yes.
/// </summary>
public sealed class FeedbackInbox(string? folder = null, Func<DateTime>? clock = null) : IFeedbackInbox
{
    private const int MaxText = 2000;

    private readonly string _folder = folder ?? AgentFiles.Folder("feedback");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    public IReadOnlyList<FeedbackItem> Of(string projectId)
    {
        var folder = Path.Combine(_folder, projectId);
        return !AgentFiles.IsId(projectId, "prj-")
            ? Array.Empty<FeedbackItem>()
            : ProjectFiles.Files(folder, "fbk-*.json").Select(AgentFiles.Read<FeedbackItem>).OfType<FeedbackItem>().Where(i => i.ProjectId == projectId && i.Affects != null)
                .OrderByDescending(i => i.CreatedUtc).ToList();
    }

    public FeedbackItem Add(string projectId, string text, IReadOnlyList<string> affects, IReadOnlyList<string> links)
    {
        ArgumentNullException.ThrowIfNull(affects);
        ArgumentNullException.ThrowIfNull(links);
        var parts = affects.Where(a => a == GateChecks.Polish || GateChecks.Ids.Contains(a)).Distinct().ToList();
        var words = (text ?? string.Empty).Trim();
        if (!AgentFiles.IsId(projectId, "prj-") || parts.Count == 0 || (words.Length == 0 && links.Count == 0))
        {
            throw new ArgumentException("Feedback needs a pinned project, what it is about, and a text or a picture.", nameof(affects));
        }

        return Save(new FeedbackItem("fbk-" + Guid.NewGuid().ToString("N"), projectId, words[..Math.Min(words.Length, MaxText)], parts, _clock()) { Links = links.Take(20).ToList() });
    }

    public FeedbackItem? Decide(string projectId, string id, FeedbackState decision, string note, IReadOnlyDictionary<string, string> evidence)
    {
        if (decision == FeedbackState.Pending)
        {
            throw new ArgumentException("A decision is a yes or a wish for changes.", nameof(decision));
        }

        ArgumentNullException.ThrowIfNull(evidence);
        return Find(projectId, id) is { } item
            ? Save(item with
            {
                State = decision,
                Note = (note ?? string.Empty).Trim() is var words && words.Length > MaxText ? words[..MaxText] : words,
                DecidedUtc = _clock(),
                Reviewed = item.Affects.ToDictionary(a => a, a => evidence.GetValueOrDefault(a, string.Empty)),
            })
            : null;
    }

    public FeedbackItem? ContinueMeanwhile(string projectId, string id) =>
        Find(projectId, id) is not { } item ? null : item.State == FeedbackState.Pending ? Save(item with { ContinuedUtc = _clock() }) : item;

    public bool Remove(string projectId, string id)
    {
        if (Find(projectId, id) == null)
        {
            return false;
        }

        File.Delete(FileOf(projectId, id));
        return true;
    }

    private FeedbackItem? Find(string projectId, string id) =>
        AgentFiles.IsId(projectId, "prj-") && AgentFiles.IsId(id, "fbk-") && AgentFiles.Read<FeedbackItem>(FileOf(projectId, id)) is { Affects: not null } item && item.Id == id ? item : null;

    private FeedbackItem Save(FeedbackItem item)
    {
        AgentFiles.Write(FileOf(item.ProjectId, item.Id), item);
        return item;
    }

    private string FileOf(string projectId, string id) => Path.Combine(_folder, projectId, id + ".json");
}

/// <summary>What the user chose for each project, one JSON file each.</summary>
public sealed class ProjectSetups(string? folder = null) : IProjectSetups
{
    private readonly string _folder = folder ?? AgentFiles.Folder("setups");

    public ProjectSetup Of(string projectId) =>
        AgentFiles.IsId(projectId, "prj-") && AgentFiles.Read<ProjectSetup>(FileOf(projectId)) is { } setup && setup.ProjectId == projectId
            ? setup with { Assets = setup.Assets ?? Array.Empty<AssetNote>() }
            : new ProjectSetup(projectId);

    public void Save(ProjectSetup setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        if (!AgentFiles.IsId(setup.ProjectId, "prj-"))
        {
            throw new ArgumentException("Not a pinned project.", nameof(setup));
        }

        AgentFiles.Write(FileOf(setup.ProjectId), setup);
    }

    public void Record(string projectId, string root, AssetNote note)
    {
        ArgumentNullException.ThrowIfNull(note);
        var setup = Of(projectId);
        var recorded = note with { Fingerprint = ProjectFiles.Inside(root, note.File.Replace('/', '\\')) is { } path ? ProjectFiles.Fingerprint(path) : null };
        Save(setup with { Assets = setup.Assets.Where(n => !n.File.Equals(note.File, StringComparison.OrdinalIgnoreCase)).Append(recorded).ToList() });
    }

    private string FileOf(string projectId) => Path.Combine(_folder, projectId + ".json");
}
