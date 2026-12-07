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
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.StartsWith("//", StringComparison.Ordinal) || root.StartsWith(new string(Path.DirectorySeparatorChar, 2), StringComparison.Ordinal))
            {
                return false;
            }

            // The volume that holds the path, not its drive letter: a USB disk or a share can be mounted at a
            // folder of a fixed drive (C:\Mounted\Usb), and what is deleted there has no Recycle Bin.
            var volume = new System.Text.StringBuilder(Math.Max(full.Length + 2, 260));
            if (!GetVolumePathName(full, volume, (uint)volume.Capacity))
            {
                return false;
            }

            return GetDriveType(volume.ToString()) == DriveFixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    private const uint DriveFixed = 3;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string fileName, System.Text.StringBuilder volumePathName, uint bufferLength);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetDriveType(string rootPathName);
}
