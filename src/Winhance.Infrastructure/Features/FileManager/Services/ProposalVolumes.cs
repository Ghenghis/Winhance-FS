using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Ties a proposal to the drives it was made for, not to their letters (agent contract WF-01).</summary>
internal static class ProposalVolumes
{
    /// <summary>Why an item may not be changed on the drives its paths are on now; null when it may.</summary>
    public static string? Problem(IVolumeGuard guard, string path, string? target) =>
        guard.WhyNotWritable(path) ?? (target == null ? null : guard.WhyNotWritable(target));

    /// <summary>The volume of every drive the changes touch.</summary>
    public static IReadOnlyDictionary<string, string> Of(IVolumeGuard guard, IEnumerable<ProposedChange> changes) =>
        changes.SelectMany(Roots).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(root => (Root: root, Id: guard.VolumeIdOf(root + "\\")))
            .Where(v => v.Id != null)
            .ToDictionary(v => v.Root, v => v.Id!, StringComparer.OrdinalIgnoreCase);

    /// <summary>Why a change no longer has the drives it was proposed for; null when it does.</summary>
    public static string? Swapped(IVolumeGuard guard, ProposedChange change, IReadOnlyDictionary<string, string>? volumes)
    {
        foreach (var root in Roots(change))
        {
            // The file may have been read with a case-sensitive dictionary; letters are stored in one form anyway.
            if (volumes != null && volumes.TryGetValue(root, out var id) && guard.VolumeIdOf(root + "\\") != id)
            {
                return $"{root}\\ is not the drive it was proposed for";
            }
        }

        return Problem(guard, change.Path, change.Target);
    }

    private static IEnumerable<string> Roots(ProposedChange change) =>
        new[] { change.Path, change.Target }
            .Where(p => !string.IsNullOrEmpty(p))
            .Select(p => (Path.GetPathRoot(p) ?? string.Empty).TrimEnd('\\').ToUpperInvariant())
            .Where(r => r.Length == 2 && r[1] == ':');
}
