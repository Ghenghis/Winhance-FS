using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Where a pinned project stands, in a few lines (agent contract WF-04).</summary>
/// <param name="Changed">What differs from the brief whose token was given; empty without one.</param>
/// <param name="Token">Names this state; given back later, only what changed is reported.</param>
public sealed record ProjectBrief(
    ProjectLocation Location,
    string? Branch,
    string? Commit,
    IReadOnlyList<string> Changed,
    string NextAction,
    string Token)
{
    private static readonly string[] Parts = { "drive", "location", "branch", "commit", "staged files", "dependency files", "recorded checks", "drive health" };

    /// <summary>Gets why its drive is left alone for now although the project is there; null when nothing is known against it.</summary>
    public string? Paused { get; private init; }

    /// <summary>Gets a value indicating whether the token given belongs to a brief, so that <see cref="Changed"/> says something.</summary>
    public bool IsCompared { get; private init; }

    /// <summary>Gets the last result of each check of the project, newest first.</summary>
    public IReadOnlyList<EvidenceReceipt> Checks { get; private init; } = Array.Empty<EvidenceReceipt>();

    /// <summary>Reads the brief: the drive list, what is recorded about the project and a few small files of it. No folder is walked.</summary>
    /// <param name="locked">The drives BitLocker holds locked now; only asked when the project's drive is not here.</param>
    public static ProjectBrief? Read(IVolumeIdentityService volumes, string projectId, string? since = null, IVolumeHealth? health = null, IEvidenceStore? evidence = null, Func<IReadOnlyList<string>>? locked = null)
    {
        if (volumes.Locate(projectId) is not { } at)
        {
            return null;
        }

        var (branch, commit) = at.Path == null ? (null, null) : ProjectMarkers.Head(at.Path);
        var staged = at.Path == null ? null : ProjectMarkers.StagedUtc(at.Path);
        var paused = at.State == ProjectState.Ready && health?.Of(at.Project.VolumeId) is { State: VolumeIoState.Stop } trouble ? trouble.Reason : null;
        var checks = evidence?.Of(projectId).DistinctBy(r => r.CheckId, StringComparer.Ordinal).ToList() ?? new List<EvidenceReceipt>();
        var state = new[]
            {
                at.Volume?.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), at.State + at.Path, branch, commit, staged?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture),
                at.Path == null ? null : ProjectMarkers.Dependencies(at.Path), string.Join('|', checks.Select(r => r.Id)), paused == null ? null : "paused",
            }
            .Select(v => VolumeIdentityService.Hash(v ?? string.Empty)[..6]).ToArray();
        var before = since?.Split('-');
        var compared = before?.Length == state.Length;
        var changed = compared ? Parts.Where((_, i) => before![i] != state[i]).ToList() : new List<string>();
        var failed = checks.FirstOrDefault(r => r.Outcome == EvidenceOutcome.Failed)?.CheckId;
        var next = at.State switch
        {
            ProjectState.Ready when paused != null => "Do not read or write there now. Ask the user to look at Winhance-FS > Projects > Drive care.",
            ProjectState.Ready when changed.Contains("location") && at.Volume?.PastRoots.Contains(';') == true =>
                "Work in the path given here. Its drive had another letter before: path_audit finds what still names the old one, such as a backup.",
            ProjectState.Ready when failed != null => $"Work in the path given here. {OutsideText.Name(failed.Length > 60 ? failed[..60] : failed)} failed last: ask evidence_lookup before you run it again.",
            ProjectState.Ready => "Work in the path given here.",
            ProjectState.Offline when locked?.Invoke() is { Count: > 0 } roots => $"The drive at {string.Join(" and ", roots)} is locked by BitLocker. If that is {at.Volume?.DisplayName ?? "its drive"}, ask the user to unlock it in Windows (Control Panel > BitLocker Drive Encryption), else to connect it. Do not use the old path, and never ask for the password or key.",
            ProjectState.Offline => $"Ask the user to connect {at.Volume?.DisplayName ?? "its drive"}. Do not use the old path.",
            ProjectState.Ambiguous => "Ask the user to disconnect the copy and then forget the drive that is away in Winhance-FS > Projects > Drive library.",
            ProjectState.Missing => "Ask the user where the project went, and to pin it again.",
            _ => "Ask the user which project belongs there, and to pin it again.",
        };
        return new ProjectBrief(at, branch, commit, changed, next, string.Join('-', state)) { Paused = paused, IsCompared = compared, Checks = checks };
    }
}
