using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>A folder a pinned project used to be at.</summary>
/// <param name="Project">The project, as it is pinned now.</param>
/// <param name="Old">Without a separator at the end, e.g. <c>D:\Work\Game</c>.</param>
/// <param name="New">Where it is now; null when that is not certain, so nothing may be changed to it.</param>
/// <param name="State">See <see cref="Core.Features.Agent.BrokenPath.State"/>.</param>
/// <param name="Problem">What happened to it, in a sentence.</param>
internal sealed record PathMove(KnownProject Project, string Old, string? New, string State, string Problem)
{
    /// <summary>Gets why <see cref="New"/> is null.</summary>
    public string? WhyNoFix { get; init; }
}

/// <summary>Works out where pinned projects used to be, from the letters their drives had and from what was pinned before.</summary>
internal static class PathMoves
{
    public static IReadOnlyList<PathMove> Of(IVolumeIdentityService volumes)
    {
        var now = volumes.Current();
        var places = now.Projects.Select(p => volumes.Locate(p.Id)).OfType<ProjectLocation>().ToList();
        return places.SelectMany(p => Of(p, places, now, Directory.Exists))
            .OrderBy(m => m.New != null) // a doubt about a folder counts for every pin of the project
            .DistinctBy(m => (m.Project.Id, m.Old.ToUpperInvariant()))
            .OrderByDescending(m => m.Old.Length) // the most exact folder decides
            .ToList();
    }

    internal static IEnumerable<PathMove> Of(ProjectLocation at, IReadOnlyList<ProjectLocation> all, VolumeSnapshot now, Func<string, bool> exists)
    {
        if (at.Volume is not { } home)
        {
            yield break;
        }

        // The same project, pinned before at a folder that is gone: this is where it went, unless there are two of it.
        var target = at;
        if (at.State == ProjectState.Missing && IsTelling(at.Project))
        {
            var same = all.Where(o => o.State == ProjectState.Ready && o.Project.Marker == at.Project.Marker).Take(2).ToList();
            target = same.Count == 1 ? same[0] : at;
        }

        var current = target.State == ProjectState.Ready ? Trim(target.Path!) : null;
        foreach (var root in Roots(home))
        {
            var old = Trim(Path.Combine(root + "\\", at.Project.RelativePath));
            if (string.Equals(old, current, StringComparison.OrdinalIgnoreCase) || (ReferenceEquals(target, at) && home.Root != null && Same(root, home.Root)))
            {
                continue;
            }

            var holder = now.Volumes.FirstOrDefault(v => v.Id != home.Id && v.Root != null && Same(v.Root, root));
            if (holder == null && current == null && Same(root, home.LastRoot))
            {
                continue; // its drive is unplugged; the path is right again when it comes back
            }

            // Drives take turns at a letter. When another one that has or had it holds that folder too, nobody can tell
            // which one is meant, also while that drive is unplugged.
            var other = all.FirstOrDefault(o => o.Volume is { } drive && drive.Id != home.Id && o.Project.Id != target.Project.Id
                && string.Equals(o.Project.RelativePath, at.Project.RelativePath, StringComparison.OrdinalIgnoreCase) && Roots(drive).Contains(root, StringComparer.OrdinalIgnoreCase));
            var where = current == null ? $"{at.Project.Name} was there" : $"{at.Project.Name} is at {current} now";
            var letter = holder == null ? string.Empty : $"; {root} is {holder.DisplayName} now, another drive";
            if (other != null || (holder != null && at.Project.RelativePath.Length == 0) || exists(old))
            {
                yield return new PathMove(target.Project, old, null, "uncertain", $"{where}{letter}.")
                {
                    WhyNoFix = other != null
                        ? $"It may be meant for the pinned project {other.Project.Name} on {other.Volume!.DisplayName}, which {(other.Volume.Id == holder?.Id ? "has" : "also had")} that letter."
                        : $"{holder?.DisplayName ?? "Another drive"} has that folder too, so it is not certain which one is meant.",
                };
                continue;
            }

            yield return new PathMove(target.Project, old, current, holder != null ? "held_by_other_drive" : current != null ? "moved" : target.State == ProjectState.Offline ? "offline" : "uncertain", $"{where}{letter}.")
            {
                WhyNoFix = current == null ? target.Problem ?? "Where it is now is not known." : null,
            };
        }
    }

    /// <summary>Every letter a drive had, e.g. <c>D:</c>.</summary>
    internal static IEnumerable<string> Roots(KnownVolume volume) =>
        volume.PastRoots.Split(';', StringSplitOptions.RemoveEmptyEntries).Append(volume.LastRoot).Select(Trim).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether the project's mark names it (a repository, a product id), and not just its kind.</summary>
    private static bool IsTelling(KnownProject project) =>
        project.Marker.Length > 0 && project.Marker != VolumeIdentityService.Hash(string.Join('\n', project.Engine, null, null, null, null));

    internal static string Trim(string path) => path.TrimEnd('\\', '/');

    internal static bool Same(string a, string b) => string.Equals(Trim(a), Trim(b), StringComparison.OrdinalIgnoreCase);
}
