using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Agent;

/// <summary>What stops or allows letting go of a folder (kit scenarios CASE-15 to CASE-17).</summary>
public enum CoverageDecision
{
    /// <summary>Not everything could be compared, or nothing was found to compare with. Treat it as the only copy.</summary>
    Unknown,

    /// <summary>It holds work that none of the compared places has.</summary>
    ProtectUnique,

    /// <summary>One other, independent place holds every commit, object and file of it, compared byte by byte.</summary>
    VerifiedCopy,
}

/// <summary>What was compared with another place, and how it ended.</summary>
/// <param name="Kind">"commits", "stash", "file", "asset", "lfs", "submodule" or "worktree".</param>
/// <param name="Name">A branch, a file's path in the folder, or a count in words.</param>
/// <param name="Result">"same", "missing" or "unknown".</param>
public sealed record CoverageCheck(string Kind, string Name, string Result, string? Detail = null);

/// <summary>One other place, compared with the folder.</summary>
/// <param name="Other">The other place's folder.</param>
public sealed record CopyComparison(string Other, CoverageDecision Decision, string Reason)
{
    /// <summary>Gets a value indicating whether both name the same remote address. It proves nothing by itself.</summary>
    public bool SameRemote { get; init; }

    /// <summary>Gets a value indicating whether losing the folder leaves the other place whole.</summary>
    public bool Independent { get; init; }

    /// <summary>Gets a value indicating whether the other place has every commit and object that is needed.</summary>
    public bool AllObjectsPresent { get; init; }

    /// <summary>Gets a value indicating whether what the other place holds was read and matches.</summary>
    public bool VerifiedBytes { get; init; }

    /// <summary>Gets what was compared: everything missing or unknown first, up to a limit.</summary>
    public IReadOnlyList<CoverageCheck> Checks { get; init; } = Array.Empty<CoverageCheck>();
}

/// <summary>Whether a folder's work exists somewhere else too.</summary>
/// <param name="Reason">One sentence.</param>
public sealed record WorkCoverage(string Folder, CoverageDecision Decision, string Reason)
{
    /// <summary>Gets the place that holds all of it; only for <see cref="CoverageDecision.VerifiedCopy"/>.</summary>
    public string? CoveredBy { get; init; }

    public IReadOnlyList<CopyComparison> Comparisons { get; init; } = Array.Empty<CopyComparison>();

    /// <summary>Gets what none of the compared places has, up to a limit.</summary>
    public IReadOnlyList<CoverageCheck> OnlyHere { get; init; } = Array.Empty<CoverageCheck>();
}

/// <summary>
/// Compares a folder with other places that may hold the same work: exact commits with all their objects, Git LFS
/// objects, submodules and files by content (agent contract WF-15). Only reads; no Git command, hook or project code runs.
/// Empty folders, hidden data streams of files, and files Git ignores that engines and build tools write themselves are not
/// compared. What the other place's Git keeps only until it cleans up does not count. The answer is about the moment it was
/// given: check again right before anything is removed.
/// </summary>
public interface IWorkCoverage
{
    /// <param name="folder">A project, a Git checkout, or any folder with files.</param>
    /// <param name="others">Where to look; null for the pinned projects and the copies found by the last inventories.</param>
    /// <exception cref="System.IO.DirectoryNotFoundException">The folder is not there, or its drive was removed.</exception>
    Task<WorkCoverage> CheckAsync(string folder, IReadOnlyList<string>? others = null, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default);
}
