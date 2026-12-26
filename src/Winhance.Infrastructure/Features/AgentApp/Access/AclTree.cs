using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>
/// Replaces the permissions of an item, and of what inherits them inside it. Windows works out what each item inherits.
/// An item that does not have exactly what it would inherit now (it was moved here, or has permissions of its own) is left
/// alone with all that is in it, so nobody gains or loses a right the plan did not show. Permissions are written as they
/// are given: nothing above or beside the item is read into them or touched.
/// </summary>
internal static class AclTree
{
    /// <summary>More items than this are not changed in one step.</summary>
    public const int MaxItems = 100_000;

    private const uint ReadAndChange = 0x20000 | 0x40000; // READ_CONTROL, WRITE_DAC
    private const uint Permissions = 0x4; // DACL_SECURITY_INFORMATION

    /// <summary>
    /// Does the whole change, or puts back what it did.
    /// </summary>
    /// <param name="from">What the item must have now.</param>
    /// <param name="folderLast">Changes a folder after what is in it (undo, when it is about to refuse to be listed again).</param>
    /// <returns>How many items inside were left alone, or what went wrong.</returns>
    public static (int Left, string? Problem) Replace(string path, bool folder, RawSecurityDescriptor from, RawSecurityDescriptor to, CancellationToken cancellationToken, bool folderLast = false)
    {
        using var held = AclFile.Open(path, ReadAndChange);
        if (held.IsInvalid)
        {
            return (0, "Its permissions cannot be changed by this account.");
        }

        if (!AclFile.IsAt(held, path) || ExactPath.IsLink(folder ? new DirectoryInfo(path) : new FileInfo(path)))
        {
            return (0, "The path goes through a link to another place now. Nothing was changed.");
        }

        if (Read(held) is not { } now || !Same(now, from))
        {
            return (0, "The permissions were changed since. Nothing was changed.");
        }

        using var account = WindowsIdentity.GetCurrent();
        var work = new Work(account.AccessToken, folderLast, cancellationToken);
        try
        {
            if (!folder || !folderLast)
            {
                work.Write(held, path, from, to);
            }

            if (folder)
            {
                work.Inside(path, from, to);
                if (folderLast)
                {
                    work.Write(held, path, from, to);
                }
            }

            return (work.Left, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException)
        {
            var stuck = work.PutBack();
            if (ex is OperationCanceledException && stuck == 0)
            {
                throw;
            }

            return (0, ex.Message.TrimEnd('.') + (stuck == 0 ? ". What had been changed was put back." : $". {stuck} items could not be put back and still have the new permission."));
        }
    }

    /// <summary>The permissions an item gets from the folder around it, given its own rules. Null when Windows cannot say.</summary>
    private static RawAcl? Inherited(byte[] parent, RawSecurityDescriptor item, bool folder, SafeAccessTokenHandle token)
    {
        var own = new RawAcl(GenericAcl.AclRevision, 0);
        foreach (var rule in item.DiscretionaryAcl!)
        {
            if (!rule.IsInherited)
            {
                own.InsertAce(own.Count, rule);
            }
        }

        var creator = new RawSecurityDescriptor(ControlFlags.DiscretionaryAclPresent, item.Owner, item.Group, null, own);
        var mapping = AccessRights.Mapping;
        const uint inherit = 0x1 | 0x8 | 0x10; // the permissions are inherited; owner and privileges are not at issue
        if (!CreatePrivateObjectSecurityEx(parent, AclPlanner.Bytes(creator), out var made, IntPtr.Zero, folder, inherit, token, ref mapping))
        {
            return null;
        }

        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(made)];
            Marshal.Copy(made, bytes, 0, bytes.Length);
            return new RawSecurityDescriptor(bytes, 0).DiscretionaryAcl;
        }
        finally
        {
            DestroyPrivateObjectSecurity(ref made);
        }
    }

    private static bool Same(RawSecurityDescriptor a, RawSecurityDescriptor b) =>
        a.GetSddlForm(AclPlanner.Parts) == b.GetSddlForm(AclPlanner.Parts);

    private static bool Same(RawAcl? a, RawAcl? b) =>
        a != null && b != null && a.Count == b.Count && Enumerable.Range(0, a.Count).All(i => a[i].Equals(b[i]));

    private static RawSecurityDescriptor? Read(SafeFileHandle item)
    {
        const uint parts = 0x1 | 0x2 | Permissions; // owner, group, permissions
        GetKernelObjectSecurity(item, parts, null, 0, out var length);
        var bytes = new byte[length];
        return length > 0 && GetKernelObjectSecurity(item, parts, bytes, length, out _) ? new RawSecurityDescriptor(bytes, 0) : null;
    }

    private static bool Write(SafeFileHandle item, RawSecurityDescriptor to)
    {
        var copy = new RawSecurityDescriptor(AclPlanner.Bytes(to), 0);
        if (copy.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclAutoInherited))
        {
            // Windows drops the "inherits automatically" mark unless it is asked for again.
            copy.SetFlags(copy.ControlFlags | ControlFlags.DiscretionaryAclAutoInheritRequired);
        }

        return SetKernelObjectSecurity(item, Permissions, AclPlanner.Bytes(copy));
    }

    private sealed class Work(SafeAccessTokenHandle account, bool folderLast, CancellationToken cancellationToken)
    {
        private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };
        private readonly List<(string Path, RawSecurityDescriptor Before)> _done = new();

        public int Left { get; private set; }

        public void Write(SafeFileHandle item, string path, RawSecurityDescriptor from, RawSecurityDescriptor to)
        {
            if (_done.Count >= MaxItems)
            {
                throw new InvalidOperationException($"There are more than {MaxItems:N0} items inside. Choose a folder further in");
            }

            if (!AclTree.Write(item, to))
            {
                throw new UnauthorizedAccessException($"The permissions of {Path.GetFileName(path)} cannot be changed by this account");
            }

            _done.Add((path, from));
            if (Read(item) is not { } now || !Same(now.DiscretionaryAcl, to.DiscretionaryAcl))
            {
                throw new InvalidOperationException($"Windows did not take the permissions of {Path.GetFileName(path)} as they were given");
            }
        }

        /// <summary>Changes what is inside a folder whose own permissions go from one to the other.</summary>
        public void Inside(string root, RawSecurityDescriptor from, RawSecurityDescriptor to)
        {
            var folders = new Stack<(string Path, RawSecurityDescriptor From, RawSecurityDescriptor To, bool Listed)>();
            folders.Push((root, from, to, false));
            while (folders.TryPop(out var folder))
            {
                if (folder.Listed)
                {
                    using var self = AclFile.Open(folder.Path, ReadAndChange);
                    Write(self, folder.Path, folder.From, folder.To); // undo: what is in it is done
                    continue;
                }

                if (folderLast && folder.Path != root)
                {
                    folders.Push(folder with { Listed = true });
                }

                List<FileSystemInfo> children;
                try
                {
                    children = new DirectoryInfo(ExactPath.ForNative(folder.Path)).EnumerateFileSystemInfos("*", Everything).ToList();
                }
                catch (UnauthorizedAccessException)
                {
                    Left++; // it does not let itself be listed: what is in it stays as it is
                    continue;
                }

                var (oldParent, newParent) = (AclPlanner.Bytes(folder.From), AclPlanner.Bytes(folder.To));
                foreach (var child in children)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var path = Path.Combine(folder.Path, child.Name);
                    var isFolder = child.Attributes.HasFlag(FileAttributes.Directory);
                    using var item = ExactPath.IsLink(child) ? null : AclFile.Open(path, ReadAndChange);
                    if (item is not { IsInvalid: false } || !AclFile.IsAt(item, path) // a folder on the way was replaced by a link
                        || Read(item) is not { DiscretionaryAcl: not null } before
                        || before.ControlFlags.HasFlag(ControlFlags.DiscretionaryAclProtected)
                        || (!isFolder && AclFile.Names(item) > 1) // the same file is somewhere else too
                        || !Same(Inherited(oldParent, before, isFolder, account), before.DiscretionaryAcl)
                        || Inherited(newParent, before, isFolder, account) is not { } rules)
                    {
                        Left++;
                        continue;
                    }

                    if (Same(rules, before.DiscretionaryAcl))
                    {
                        continue; // nothing changes here, nor further in
                    }

                    var after = new RawSecurityDescriptor(before.ControlFlags, before.Owner, before.Group, null, rules);
                    if (!folderLast || !isFolder)
                    {
                        Write(item, path, before, after);
                    }

                    if (isFolder)
                    {
                        folders.Push((path, before, after, false));
                    }
                }
            }
        }

        /// <summary>Takes back everything done, the last first.</summary>
        /// <returns>How many items could not be reached any more.</returns>
        public int PutBack()
        {
            var stuck = 0;
            foreach (var (path, before) in Enumerable.Reverse(_done))
            {
                using var item = AclFile.Open(path, ReadAndChange);
                if (item.IsInvalid || !AclTree.Write(item, before))
                {
                    stuck++;
                }
            }

            return stuck;
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle item, uint parts, byte[]? descriptor, int length, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(SafeFileHandle item, uint parts, byte[] descriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreatePrivateObjectSecurityEx(byte[] parent, byte[] creator, out IntPtr made, IntPtr type, [MarshalAs(UnmanagedType.Bool)] bool container, uint flags, SafeAccessTokenHandle token, ref AccessRights.GenericMapping mapping);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr descriptor);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyPrivateObjectSecurity(ref IntPtr descriptor);
}
