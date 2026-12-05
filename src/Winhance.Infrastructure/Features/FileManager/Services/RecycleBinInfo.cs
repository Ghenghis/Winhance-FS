using System;
using System.IO;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>What must be known about the Recycle Bin before one is promised.</summary>
public static class RecycleBinInfo
{
    /// <summary>The error of an item kept because its drive has no Recycle Bin.</summary>
    public const string NoRecycleBinMessage = "this drive has no Recycle Bin; it was kept";

    /// <summary>
    /// False for places where Windows keeps no Recycle Bin: network paths and mapped network drives, removable
    /// drives (USB sticks, memory cards), discs and RAM disks. A delete "to the Recycle Bin" there is permanent,
    /// so it must be asked as one.
    /// </summary>
    public static bool Available(string path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root) || root.StartsWith("//", StringComparison.Ordinal) || root.StartsWith(new string(Path.DirectorySeparatorChar, 2), StringComparison.Ordinal))
            {
                return false;
            }

            return new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }
}
