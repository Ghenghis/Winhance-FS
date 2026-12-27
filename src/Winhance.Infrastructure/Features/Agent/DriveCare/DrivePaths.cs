using System;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>Paths as a drive and the rest.</summary>
internal static class DrivePaths
{
    public static bool SameRoot(string? a, string? b) =>
        a != null && b != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The volume a full local path is on by its letter now, or null.</summary>
    public static KnownVolume? VolumeAt(VolumeSnapshot now, string path) => now.Volumes.FirstOrDefault(v => SameRoot(v.Root, Path.GetPathRoot(path)));

    /// <summary>A folder the user gave, as a full path with a drive letter. Throws <see cref="InvalidOperationException"/>.</summary>
    public static string Full(string folder)
    {
        var given = (folder ?? string.Empty).Trim().Trim('"');
        try
        {
            if (Path.IsPathFullyQualified(given) && Path.TrimEndingDirectorySeparator(Path.GetFullPath(given)) is var full
                && Path.GetPathRoot(full) is { Length: 3 } root && root[1] == ':' && full.IndexOf(':', 2) < 0)
            {
                return full;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        throw new InvalidOperationException($"\"{given}\" is not a full path with a drive letter.");
    }

    /// <summary>Whether a folder on the way is a junction, symbolic link or mounted drive: the path then leads elsewhere.</summary>
    public static bool HasLink(string full)
    {
        for (var path = full; Path.GetDirectoryName(path) is { } parent; path = parent)
        {
            if (new DirectoryInfo(path) is { Exists: true } folder && (folder.Attributes & FileAttributes.ReparsePoint) != 0
                && (folder.LinkTarget != null || SystemRemovableVolumeSource.VolumeName(path + "\\") != null))
            {
                return true;
            }
        }

        return false;
    }
}
