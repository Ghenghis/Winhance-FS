using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Which rights an operation needs, and which ones the account really has.</summary>
internal static class AccessRights
{
    public const uint ReadFile = 0x120089;
    public const uint WriteFile = 0x120116;
    public const uint AddFiles = 0x100002;
    public const uint AddFolders = 0x100004;
    public const uint DeleteInside = 0x40;
    public const uint Delete = 0x110000;

    /// <summary>What an item must grant for the operation.</summary>
    public static uint Required(AccessOperation operation, bool folder) => operation switch
    {
        AccessOperation.Read => ReadFile,
        AccessOperation.Write => folder ? AddFiles | AddFolders : WriteFile,
        _ => Delete,
    };

    /// <summary>What a repair adds: the operation's rights and nothing more, for the folder and the files that inherit from it.</summary>
    public static uint Grant(AccessOperation operation) => operation switch
    {
        AccessOperation.Read => ReadFile,
        AccessOperation.Write => WriteFile,
        _ => Delete,
    };

    /// <summary>Rights in words.</summary>
    public static IReadOnlyList<string> Words(uint rights, bool folder)
    {
        var words = new List<string>();
        if ((rights & 0x1) != 0)
        {
            words.Add(folder ? "list the folder" : "read the file");
        }

        if ((rights & 0x6) != 0)
        {
            words.Add(folder ? "add files and folders" : "write the file");
        }

        if ((rights & 0x10000) != 0)
        {
            words.Add("delete, which renaming and moving need");
        }

        if (words.Count == 0 && rights != 0)
        {
            words.Add("read or change its attributes");
        }

        return words;
    }

    public static FileSystemSecurity Read(string path, bool folder)
    {
        const AccessControlSections parts = AccessControlSections.Access | AccessControlSections.Owner | AccessControlSections.Group;
        var native = ExactPath.ForNative(path);
        return folder ? new DirectoryInfo(native).GetAccessControl(parts) : new FileInfo(native).GetAccessControl(parts);
    }

    /// <summary>
    /// All rights a security descriptor grants to the account's ordinary programs, worked out by Windows. When this program
    /// runs as administrator, the account's token without those rights is asked about.
    /// </summary>
    public static uint? Granted(byte[] descriptor)
    {
        using var token = OrdinaryToken();
        if (token == null)
        {
            return null;
        }

        var mapping = Mapping;
        var privileges = new byte[256];
        var length = privileges.Length;
        return AccessCheck(descriptor, token, 0x02000000 /* MAXIMUM_ALLOWED */, ref mapping, privileges, ref length, out var granted, out var allowed)
            ? (allowed ? granted : 0)
            : null;
    }

    /// <summary>Whether this program runs as administrator while the account's ordinary programs do not, or uses the rights
    /// of a backup program now (they are off unless a program turns them on).</summary>
    public static bool HasMoreThanOrdinary()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
        if (IsElevated(identity.AccessToken))
        {
            return true;
        }

        var privileges = new byte[1024]; // a count, then for each privilege 8 bytes of number and 4 of state
        if (!GetTokenInformation(identity.AccessToken, 3 /* TokenPrivileges */, privileges, privileges.Length, out _))
        {
            return false;
        }

        for (var i = 0; i < BitConverter.ToInt32(privileges, 0); i++)
        {
            var at = 4 + (i * 12);
            if (BitConverter.ToInt64(privileges, at) is 17 or 18 /* SeBackupPrivilege, SeRestorePrivilege */ && (BitConverter.ToInt32(privileges, at + 8) & 0x2) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsElevated(SafeAccessTokenHandle token) =>
        GetTokenInformation(token, 18 /* TokenElevationType */, out int type, 4, out _) && type == 2; // full, with a limited twin

    private static SafeAccessTokenHandle? OrdinaryToken()
    {
        using var identity = WindowsIdentity.GetCurrent(TokenAccessLevels.Query | TokenAccessLevels.Duplicate);
        var asked = identity.AccessToken;
        SafeAccessTokenHandle? limited = null;
        try
        {
            if (IsElevated(asked) && GetTokenInformation(asked, 19 /* TokenLinkedToken */, out IntPtr linked, IntPtr.Size, out _))
            {
                limited = new SafeAccessTokenHandle(linked);
                asked = limited;
            }

            return DuplicateTokenEx(asked, 0x8 /* TOKEN_QUERY */, IntPtr.Zero, 1 /* SecurityIdentification */, 2 /* TokenImpersonation */, out var copy) ? copy : null;
        }
        finally
        {
            limited?.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct GenericMapping
    {
        public uint Read;
        public uint Write;
        public uint Execute;
        public uint All;
    }

    /// <summary>What "read", "write", "execute" and "all" mean for files.</summary>
    internal static GenericMapping Mapping => new() { Read = ReadFile, Write = WriteFile, Execute = 0x1200A0, All = 0x1F01FF };

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AccessCheck(byte[] descriptor, SafeAccessTokenHandle token, uint desired, ref GenericMapping mapping, byte[] privileges, ref int privilegesLength, out uint granted, [MarshalAs(UnmanagedType.Bool)] out bool allowed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out IntPtr value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, byte[] value, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint access, IntPtr attributes, int level, int type, out SafeAccessTokenHandle copy);
}
