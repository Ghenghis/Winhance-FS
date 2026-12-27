using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Asks Windows (see <see cref="IAccessProbe"/>). Nothing is changed, and no administrator rights are needed.</summary>
internal sealed class WindowsAccessProbe : IAccessProbe
{
    private const uint ShareAll = 7;
    private const uint BackupSemantics = 0x02000000; // needed to open a folder
    private const uint OpenReparsePoint = 0x00200000;
    private const uint OpenNoRecall = 0x00100000; // never downloads a cloud file

    public bool MayDoMore => AccessRights.HasMoreThanOrdinary();

    public DriveFacts Drive(string root) => Quietly(() =>
    {
        if (!GetVolumeInformation(root, IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var flags, IntPtr.Zero, 0))
        {
            return new DriveFacts(Marshal.GetLastWin32Error());
        }

        GetDiskFreeSpaceEx(root, out var forUser, out var total, out var free);
        return new DriveFacts(0)
        {
            IsReadOnly = (flags & 0x00080000) != 0, // FILE_READ_ONLY_VOLUME
            HasPermissions = (flags & 0x00000008) != 0, // FILE_PERSISTENT_ACLS
            FreeForUser = forUser,
            Free = free,
            Total = total,
        };
    });

    public ItemFacts Item(string path) => Quietly(() =>
    {
        if (!GetFileAttributesEx(ExactPath.ForNative(path), 0, out var data))
        {
            return new ItemFacts(Marshal.GetLastWin32Error());
        }

        return new ItemFacts(0)
        {
            Attributes = data.Attributes,
            Length = ((long)data.SizeHigh << 32) | data.SizeLow,
            LinkTarget = data.Attributes.HasFlag(FileAttributes.ReparsePoint) ? LinkTarget(path) : null,
        };
    });

    public int Follow(string path) => Open(path, 0, ShareAll, BackupSemantics);

    // Renaming or moving a link is about the link itself, reading and writing about what it leads to.
    public int Try(string path, AccessOperation operation, bool folder, bool strict) =>
        Open(path, AccessRights.Required(operation, folder), strict ? 1u : ShareAll, (operation is AccessOperation.Rename or AccessOperation.Move ? OpenReparsePoint : 0) | (folder ? BackupSemantics : 0));

    public uint? Granted(string path)
    {
        try
        {
            return AccessRights.Granted(AccessRights.Read(path, Directory.Exists(path)).GetSecurityDescriptorBinaryForm());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or PrivilegeNotHeldException)
        {
            return null;
        }
    }

    public bool IsControlledFolder(string path)
    {
        const string key = @"Windows Defender\Windows Defender Exploit Guard\Controlled Folder Access";
        try
        {
            using var policy = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\" + key);
            using var setting = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\" + key);
            if ((policy?.GetValue("EnableControlledFolderAccess") ?? setting?.GetValue("EnableControlledFolderAccess")) is not 1)
            {
                return false; // off, or only recording
            }

            return Folders(policy).Concat(Folders(setting)).Concat(PersonalFolders()).Any(f => f.Length > 0 && ChangeProposalRules.IsSameOrInside(path, f));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }

        static IEnumerable<string> Folders(RegistryKey? key)
        {
            using var list = key?.OpenSubKey("ProtectedFolders");
            return list?.GetValueNames().Select(Environment.ExpandEnvironmentVariables).ToList() ?? Enumerable.Empty<string>();
        }

        // The folders Windows always covers.
        static IEnumerable<string> PersonalFolders() => new[]
        {
            Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.MyVideos,
            Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.Favorites, Environment.SpecialFolder.CommonDocuments,
            Environment.SpecialFolder.CommonPictures, Environment.SpecialFolder.CommonVideos, Environment.SpecialFolder.CommonMusic,
        }.Select(Environment.GetFolderPath);
    }

    public IReadOnlyList<string> LockedDrives() =>
        DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable).Select(d => d.Name)
            .Where(root => Drive(root).Error == WindowsError.BitLockerLocked).ToList();

    private static string? LinkTarget(string path)
    {
        try
        {
            return new FileInfo(ExactPath.ForNative(path)).LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int Open(string path, uint access, uint share, uint flags) => Quietly(() =>
    {
        using var handle = CreateFile(ExactPath.ForNative(path), access, share, IntPtr.Zero, 3 /* OPEN_EXISTING */, OpenNoRecall | flags, IntPtr.Zero);
        return handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
    });

    /// <summary>Runs a question without Windows' own "insert a disk" box.</summary>
    private static T Quietly<T>(Func<T> ask)
    {
        SetThreadErrorMode(0x0001 | 0x8000, out var old);
        try
        {
            return ask();
        }
        finally
        {
            SetThreadErrorMode(old, out _);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileData
    {
        public FileAttributes Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created;
        public System.Runtime.InteropServices.ComTypes.FILETIME Accessed;
        public System.Runtime.InteropServices.ComTypes.FILETIME Written;
        public uint SizeHigh;
        public uint SizeLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetFileAttributesExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributesEx(string name, int level, out FileData data);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumeInformationW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformation(string root, IntPtr name, int nameSize, IntPtr serial, IntPtr maxComponent, out uint flags, IntPtr fileSystem, int fileSystemSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string root, out long freeForUser, out long total, out long free);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadErrorMode(uint newMode, out uint oldMode);
}
