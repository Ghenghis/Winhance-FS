using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Core.Features.Agent;

/// <summary>What a place that holds a project is for (agent contract WF-13).</summary>
public enum CheckoutKind
{
    /// <summary>Where the project is worked on, as far as the evidence goes.</summary>
    Authoring,

    /// <summary>A linked Git worktree: its commits are kept in another checkout's repository.</summary>
    LinkedWorktree,

    /// <summary>A clone with no commits or edits of its own; another copy holds the commit it is on.</summary>
    ValidationClone,

    /// <summary>Another clone, whose purpose the evidence does not tell.</summary>
    Clone,

    /// <summary>A project folder without Git history.</summary>
    Copy,

    /// <summary>An exported or installed game. It is never source.</summary>
    PlayerBuild,

    /// <summary>A repository without working files.</summary>
    BareRepository,

    /// <summary>A checkout that belongs to the project around it.</summary>
    Submodule,
}

/// <summary>Why a file counts as local work.</summary>
public enum LocalFileKind
{
    Changed,
    Deleted,
    Staged,
    Conflict,
    Untracked,

    /// <summary>Git was told to ignore it, so it is in no commit.</summary>
    Ignored,
}

/// <param name="Path">In the checkout, with forward slashes.</param>
public sealed record LocalFile(string Path, LocalFileKind Kind, long Bytes);

/// <summary>Commits that no remote branch has, as of the last fetch or push.</summary>
/// <param name="Name">The branch, or "detached HEAD".</param>
public sealed record UnpushedCommits(string Name, int Commits);

/// <summary>Another checkout whose work goes with this one.</summary>
/// <param name="Relation">"worktree", "submodule" or "nested" (a separate repository inside the folder).</param>
/// <param name="State">"clean", "has_work", "unknown" or "not_here" (nothing of it is on this PC, or its folder is gone).</param>
public sealed record AttachedCheckout(string Name, string Relation, string State, string? Detail = null)
{
    public string? Branch { get; init; }
}

/// <summary>What exists only in a checkout, as far as its own Git data tells (agent contract WF-14).</summary>
public sealed record LocalWork
{
    /// <summary>Gets a value indicating whether the files were looked at; without that, their counts mean nothing.</summary>
    public bool FilesRead { get; init; } = true;

    /// <summary>Gets a value indicating whether what is staged could be told; without that, its count means nothing.</summary>
    public bool StagedRead { get; init; } = true;

    /// <summary>Gets a value indicating whether there is a history whose branches could be read; without that, the counts
    /// of commits and stashes mean nothing.</summary>
    public bool CommitsRead { get; init; } = true;

    public int Changed { get; init; }

    public int Deleted { get; init; }

    public int Staged { get; init; }

    public int Conflicts { get; init; }

    public int Untracked { get; init; }

    /// <summary>Gets how many ignored files are not something a tool makes again.</summary>
    public int Ignored { get; init; }

    /// <summary>Gets how many files are what engines and build tools write (in Library, node_modules, obj...). They were
    /// counted, not compared. In a checkout only files that Git ignores count as such; in a folder without Git nothing
    /// proves it, so that is told in <see cref="Unknown"/> too.</summary>
    public int ToolFiles { get; init; }

    public long ToolBytes { get; init; }

    public int Stashes { get; init; }

    /// <summary>Gets a merge, rebase or similar that was started and not finished; null when there is none.</summary>
    public string? InProgress { get; init; }

    /// <summary>Gets how many Git LFS files are only pointers here: their contents are not on this PC.</summary>
    public int LfsNotHere { get; init; }

    /// <summary>Gets how many commits no remote branch had at the last fetch or push; each counts once.</summary>
    public int NotPushed { get; init; }

    public IReadOnlyList<UnpushedCommits> Unpushed { get; init; } = Array.Empty<UnpushedCommits>();

    public IReadOnlyList<AttachedCheckout> Attached { get; init; } = Array.Empty<AttachedCheckout>();

    /// <summary>Gets the files counted above, art and source first, up to a limit.</summary>
    public IReadOnlyList<LocalFile> Files { get; init; } = Array.Empty<LocalFile>();

    /// <summary>Gets what could not be told, in sentences. While there is any, the checkout is not called clean.</summary>
    public IReadOnlyList<string> Unknown { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether tracked files were edited, or commits or stashes are only here.</summary>
    public bool HasOwnChanges => Changed + Deleted + Staged + Conflicts + Stashes + Unpushed.Count > 0 || InProgress != null;

    public bool HasWork => HasOwnChanges || Untracked + Ignored > 0 || Attached.Any(a => a.State == "has_work");

    /// <summary>Gets "has_work", "unknown" or "clean".</summary>
    public string State => HasWork ? "has_work" : Unknown.Count > 0 || Attached.Any(a => a.State == "unknown") ? "unknown" : "clean";
}

/// <summary>Something the project names that is not there.</summary>
/// <param name="What">E.g. "main scene", "autoload Music", "module Combat".</param>
public sealed record MissingLink(string What, string Target);

/// <summary>A Unity, Godot or Unreal project (agent contract WF-19).</summary>
/// <param name="Engine">"Unity", "Godot" or "Unreal".</param>
/// <param name="Folder">Where it is in the checkout, with forward slashes; empty when it is the checkout itself.</param>
public sealed record EngineProject(string Engine, string Folder, string Name)
{
    /// <summary>Gets the engine version the project asks for; null when it does not say.</summary>
    public string? Version { get; init; }

    /// <summary>Gets the project's own GUID, which copies of it share; null for engines without one.</summary>
    public string? ProjectGuid { get; init; }

    public string? MainScene { get; init; }

    public IReadOnlyList<string> Scenes { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> AssetRoots { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> ExportPresets { get; init; } = Array.Empty<string>();

    public IReadOnlyList<MissingLink> MissingLinks { get; init; } = Array.Empty<MissingLink>();
}

/// <summary>One place that holds a project.</summary>
/// <param name="Id">Opaque, the same as long as the folder and its drive are the same.</param>
public sealed record ProjectCheckout(string Id, string Folder, CheckoutKind Kind)
{
    public string? VolumeId { get; init; }

    /// <summary>Gets the folder on its volume, without a letter.</summary>
    public string RelativePath { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether its drive cannot be mistaken for another one.</summary>
    public bool VolumeCertain { get; init; }

    /// <summary>Gets the pinned project it is; null when the user did not pin it.</summary>
    public string? PinnedId { get; init; }

    /// <summary>Gets a value indicating whether it lies outside the folder that was looked through (it is pinned).</summary>
    public bool OutsideRoot { get; init; }

    public string? Branch { get; init; }

    public string? Commit { get; init; }

    public DateTime? CommitUtc { get; init; }

    /// <summary>Gets the remote's host and path, without any user name or password.</summary>
    public string? Remote { get; init; }

    public IReadOnlyList<EngineProject> Engines { get; init; } = Array.Empty<EngineProject>();

    public LocalWork Work { get; init; } = new();

    public WorkCoverage Coverage { get; init; } = new(string.Empty, CoverageDecision.Unknown, string.Empty);

    /// <summary>Gets why it is ranked where it is, in short sentences.</summary>
    public IReadOnlyList<string> Because { get; init; } = Array.Empty<string>();
}

/// <summary>What ties two checkouts together.</summary>
/// <param name="Kind">"same_history", "same_repository", "same_project_guid", "same_name", "same_remote_address", or the
/// kind of a <see cref="CoverageCheck"/>.</param>
/// <param name="Result">"match", or the result of a <see cref="CoverageCheck"/>.</param>
public sealed record ProjectMatch(string From, string To, string Kind, string Result, string? Detail = null);

/// <summary>One project with every place it was found in, the one to work in first.</summary>
/// <param name="WorkIn">The id of the checkout to work in; null while the evidence does not decide it.</param>
/// <param name="Choice">"pinned", "only_one", "likely", "undecided" or "no_source".</param>
public sealed record ProjectFamily(string Id, string Name, string Engine, string? WorkIn, string Choice, string Reason, IReadOnlyList<ProjectCheckout> Checkouts)
{
    public IReadOnlyList<ProjectMatch> Matches { get; init; } = Array.Empty<ProjectMatch>();
}

/// <summary>Where an inventory looks; <see cref="Folder"/> is null when it may not, and <see cref="Problem"/> says why.</summary>
/// <param name="Reason">A code: "unknown_root", "offline", "ambiguous", "missing", "changed", "invalid_root" or "link".</param>
public sealed record InventoryRoot(string? Folder, KnownVolume? Volume, string? Reason = null, string? Problem = null);

/// <summary>What was found below one folder.</summary>
/// <param name="Id">Names this result while Winhance keeps it.</param>
/// <param name="Generation">The drive's attachment it was read under.</param>
/// <param name="Token">The same as long as nothing that is reported here changes.</param>
public sealed record ProjectInventoryResult(string Id, InventoryRoot Root, int Generation, DateTime TakenUtc, string Token, IReadOnlyList<ProjectFamily> Projects)
{
    public int Folders { get; init; }

    /// <summary>Gets a value indicating whether part of the folder could not be looked through.</summary>
    public bool IsPartial { get; init; }

    /// <summary>Gets what was left out and why.</summary>
    public IReadOnlyList<string> LeftOut { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Finds the projects below a folder, their copies, what exists only in each, and which copy is the one to work in
/// (agent contract WF-13, WF-14, WF-19). Reads files only: no Git command, hook or project code runs, links are not
/// followed, and nothing is written.
/// </summary>
public interface IProjectInventory
{
    /// <summary>The folder a reference names now: a pinned project's id, or a volume id, a colon and a path on it.</summary>
    InventoryRoot Find(string rootRef);

    /// <summary>The same for a folder the user chose.</summary>
    InventoryRoot FindFolder(string folder);

    /// <exception cref="System.IO.DirectoryNotFoundException">The drive was removed or replaced while it was read.</exception>
    Task<ProjectInventoryResult> ScanAsync(InventoryRoot root, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default);

    /// <summary>One of the last results, whichever program made it; null when it is no longer kept.</summary>
    ProjectInventoryResult? Recent(string id);
}
