using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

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
    private static readonly string[] Parts = { "drive", "location", "branch", "commit", "staged files" };

    /// <summary>Reads the brief: the drive list and a few small files of the project. No folder is walked.</summary>
    /// <param name="locked">The drives BitLocker holds locked now; only asked when the project's drive is not here.</param>
    public static ProjectBrief? Read(IVolumeIdentityService volumes, string projectId, string? since = null, Func<IReadOnlyList<string>>? locked = null)
    {
        if (volumes.Locate(projectId) is not { } at)
        {
            return null;
        }

        var (branch, commit) = at.Path == null ? (null, null) : ProjectMarkers.Head(at.Path);
        var staged = at.Path == null ? null : ProjectMarkers.StagedUtc(at.Path);
        var state = new[] { at.Volume?.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture), at.State + at.Path, branch, commit, staged?.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) }
            .Select(v => VolumeIdentityService.Hash(v ?? string.Empty)[..6]).ToArray();
        var before = since?.Split('-');
        var changed = before?.Length == state.Length
            ? Parts.Where((_, i) => before[i] != state[i]).ToList()
            : new List<string>();
        var next = at.State switch
        {
            ProjectState.Ready => "Work in the path given here.",
            ProjectState.Offline when locked?.Invoke() is { Count: > 0 } roots => $"The drive at {string.Join(" and ", roots)} is locked by BitLocker. If that is {at.Volume?.DisplayName ?? "its drive"}, ask the user to unlock it in Windows (Control Panel > BitLocker Drive Encryption), else to connect it. Do not use the old path, and never ask for the password or key.",
            ProjectState.Offline => $"Ask the user to connect {at.Volume?.DisplayName ?? "its drive"}. Do not use the old path.",
            ProjectState.Ambiguous => "Ask the user to disconnect the copy and forget one of the two drives in Winhance-FS > Drive library.",
            ProjectState.Missing => "Ask the user where the project went, and to pin it again.",
            _ => "Ask the user which project belongs there, and to pin it again.",
        };
        return new ProjectBrief(at, branch, commit, changed, next, string.Join('-', state));
    }
}
