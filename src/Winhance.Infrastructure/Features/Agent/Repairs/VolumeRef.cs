using System;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>
/// A place by its volume and not by its letter: <c>vol-1a2b:Work/Game</c>. It means the same folder after the drive
/// came back under another letter, and nothing at all while the drive is away.
/// </summary>
public static class VolumeRef
{
    public static string Of(string volumeId, string relative) => volumeId + ":" + relative.Replace('\\', '/');

    /// <summary>False for anything that is not a plain place below a volume: a full path, <c>..</c>, a data stream.</summary>
    public static bool TryRead(string? text, out string volumeId, out string relative)
    {
        (volumeId, relative) = (string.Empty, string.Empty);
        var at = text?.IndexOf(':') ?? -1;
        if (at < 5 || !(text!.StartsWith("vol-", StringComparison.Ordinal) || text.StartsWith("weak-", StringComparison.Ordinal)))
        {
            return false;
        }

        var path = text[(at + 1)..].Replace('/', '\\');
        if (!IsPlain(path))
        {
            return false;
        }

        (volumeId, relative) = (text[..at], path);
        return true;
    }

    /// <summary>Whether a path stays below the folder it is put under.</summary>
    public static bool IsPlain(string relative) =>
        relative.Length == 0 || relative.Split('\\', '/').All(p => p.Length > 0 && p != "." && p != ".." && p.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);

    /// <summary>The volume a full path is on and its place there; null when no connected volume holds it.</summary>
    public static (KnownVolume Volume, string Relative)? Find(VolumeSnapshot now, string path)
    {
        var volume = now.Volumes.Where(v => v.Root != null && IsBelow(path, v.Root)).MaxBy(v => v.Root!.Length);
        return volume == null ? null : (volume, path[Math.Min(path.Length, volume.Root!.TrimEnd('\\').Length + 1)..].TrimEnd('\\'));
    }

    /// <summary>The full path now; null when the volume is not connected or not certain.</summary>
    public static string? Resolve(VolumeSnapshot now, string? text) =>
        TryRead(text, out var id, out var relative) && now.Volumes.FirstOrDefault(v => v.Id == id) is { Root: { } root, Match: VolumeMatch.Unique }
            ? relative.Length == 0 ? root : Path.Combine(root, relative)
            : null;

    /// <summary>Whether a path is a folder or inside it.</summary>
    public static bool IsBelow(string path, string folder)
    {
        var parent = folder.TrimEnd('\\');
        return path.TrimEnd('\\').Equals(parent, StringComparison.OrdinalIgnoreCase) || path.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
    }
}
