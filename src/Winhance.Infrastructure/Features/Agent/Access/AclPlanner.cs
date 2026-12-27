using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>The one change to an item's permissions that lets the account do an operation.</summary>
/// <param name="Before">The permissions as they are; undo puts exactly these back.</param>
/// <param name="HadRights">What the account may do now.</param>
internal sealed record AclChange(string Path, bool IsFolder, KnownProject Project, RawSecurityDescriptor Before, RawSecurityDescriptor After, uint HadRights);

/// <summary>
/// Works out the smallest permission change (agent contract WF-32): one right more for the user's own account, on one
/// file or folder of a pinned project the account owns. Never a parent, never a system folder, never for a group such as
/// Everyone, and never a new owner. The same rules make the preview and decide again right before it runs.
/// </summary>
internal static class AclPlanner
{
    public const AccessControlSections Parts = AccessControlSections.Owner | AccessControlSections.Group | AccessControlSections.Access;

    /// <summary>The account Winhance runs as: the only one a repair ever gives a right to.</summary>
    public static SecurityIdentifier User
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User!;
        }
    }

    /// <summary>The change, or why there is none.</summary>
    public static (AclChange? Change, string? Problem) Plan(IVolumeIdentityService volumes, string path, AccessOperation operation)
    {
        if (ProjectHolding(volumes, path) is not { } project)
        {
            return (null, "Permissions are only repaired inside a project you pinned.");
        }

        if (volumes.WhyNotWritable(path) is { } reason)
        {
            return (null, reason);
        }

        if (ChangeProposalRules.ProtectedSource(path) is { } area)
        {
            return (null, $"Its permissions are not changed ({area}).");
        }

        var folder = Directory.Exists(path);
        if (ExactPath.IsLink(folder ? new DirectoryInfo(path) : new FileInfo(path)))
        {
            return (null, "It is a link to another place. Repair the real one.");
        }

        FileSystemSecurity security;
        using (var handle = AclFile.Open(path, 0))
        {
            if (handle.IsInvalid)
            {
                return (null, "It cannot be opened to look at its permissions.");
            }

            if (!AclFile.IsAt(handle, path))
            {
                return (null, "The path goes through a link to another place. Repair the real folder.");
            }

            if (!folder && AclFile.Names(handle) > 1)
            {
                return (null, "The file has a second name elsewhere (a hard link), which the change would reach too.");
            }
        }

        try
        {
            security = AccessRights.Read(path, folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            return (null, "Its permissions cannot be read by this account.");
        }

        if (!IsOwn(security.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier))
        {
            return (null, "It belongs to another account.");
        }

        var before = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        var (after, problem) = Change(before, User, AccessRights.Grant(operation), folder);
        if (after == null)
        {
            return (null, problem);
        }

        var needed = AccessRights.Required(operation, folder);
        if (AccessRights.Granted(Bytes(after)) is not { } then || (then & needed) != needed)
        {
            return (null, "A rule for a group of accounts denies it. Rules that concern other people are not changed.");
        }

        return (new AclChange(path, folder, project, before, after, AccessRights.Granted(Bytes(before)) ?? 0), null);
    }

    /// <summary>
    /// Adds the rights for the account, and takes just these rights out of rules that deny them to the account itself. What
    /// is inside a folder gets them too, except the right to delete: renaming the folder does not need it there.
    /// </summary>
    internal static (RawSecurityDescriptor? After, string? Problem) Change(RawSecurityDescriptor before, SecurityIdentifier user, uint rights, bool folder)
    {
        var after = new RawSecurityDescriptor(Bytes(before), 0);
        if (after.DiscretionaryAcl is not { } rules)
        {
            return (null, "It has no permissions list, so nothing in it can refuse access.");
        }

        if (!IsInOrder(rules))
        {
            return (null, "Its permissions are in an unusual order, so a change could mean something else than it says.");
        }

        const AceFlags inside = AceFlags.ContainerInherit | AceFlags.ObjectInherit;
        var reaches = Reaches(rights, folder);
        for (var i = rules.Count - 1; i >= 0; i--)
        {
            if (rules[i] is CommonAce { IsInherited: false, AceQualifier: AceQualifier.AccessDenied } deny && deny.SecurityIdentifier == user && (deny.AccessMask & (int)rights) != 0)
            {
                rules.RemoveAce(i);
                var rest = deny.AccessMask & ~(int)rights;
                if (rest != 0)
                {
                    rules.InsertAce(i, new CommonAce(deny.AceFlags, AceQualifier.AccessDenied, rest, user, false, null));
                }

                if (!reaches && (deny.AceFlags & inside) != 0)
                {
                    // What is inside stays refused.
                    rules.InsertAce(i, new CommonAce(deny.AceFlags | AceFlags.InheritOnly, AceQualifier.AccessDenied, deny.AccessMask & (int)rights, user, false, null));
                }
            }
        }

        var inherited = Enumerable.Range(0, rules.Count).FirstOrDefault(i => rules[i].IsInherited, rules.Count);
        rules.InsertAce(inherited, new CommonAce(reaches ? inside : AceFlags.None, AceQualifier.AccessAllowed, (int)rights, user, false, null));
        return (after, null);
    }

    /// <summary>Whether the right is given for what is inside the item too.</summary>
    internal static bool Reaches(uint rights, bool folder) => folder && rights != AccessRights.Delete;

    /// <summary>The pinned project holding the path, on a drive that is certain.</summary>
    internal static KnownProject? ProjectHolding(IVolumeIdentityService volumes, string path)
    {
        var now = volumes.Current();
        foreach (var project in now.Projects)
        {
            var volume = now.Volumes.FirstOrDefault(v => v.Id == project.VolumeId);
            if (volume is not { Root: { } root, Match: VolumeMatch.Unique })
            {
                continue;
            }

            var folder = Path.Combine(root, project.RelativePath);

            // A project whose own folder refuses to be read cannot show that it is the project it was. The drive and the
            // folder are still the pinned ones, and only its owner gets here.
            if (ChangeProposalRules.IsSameOrInside(path, folder)
                && (volumes.Locate(project.Id)?.State == ProjectState.Ready || IsUnreadable(folder)))
            {
                return project;
            }
        }

        return null;
    }

    public static byte[] Bytes(RawSecurityDescriptor descriptor)
    {
        var bytes = new byte[descriptor.BinaryLength];
        descriptor.GetBinaryForm(bytes, 0);
        return bytes;
    }

    private static bool IsUnreadable(string folder)
    {
        try
        {
            return AccessRights.Granted(AccessRights.Read(folder, folder: true).GetSecurityDescriptorBinaryForm()) is { } rights && (rights & AccessRights.ReadFile) != AccessRights.ReadFile;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PrivilegeNotHeldException)
        {
            return false;
        }
    }

    /// <summary>Whether the account owns it, itself or as one of this PC's administrators.</summary>
    private static bool IsOwn(SecurityIdentifier? owner)
    {
        using var identity = WindowsIdentity.GetCurrent();
        return owner != null && (owner == identity.User
            || (owner.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid) && identity.Claims.Any(c => c.Value == owner.Value)));
    }

    /// <summary>Own rules before inherited ones, and among its own the refusals first: the order Windows itself keeps.</summary>
    private static bool IsInOrder(RawAcl rules)
    {
        var last = 0;
        foreach (var rule in rules)
        {
            var rank = rule.IsInherited ? 2 : rule is QualifiedAce { AceQualifier: AceQualifier.AccessDenied } ? 0 : 1;
            if (rank < last)
            {
                return false;
            }

            last = rank;
        }

        return true;
    }
}

/// <summary>A file or folder opened to look at (or change) its permissions only. A link itself is opened, not what it leads to.</summary>
internal static class AclFile
{
    public static SafeFileHandle Open(string path, uint access) =>
        CreateFile(ExactPath.ForNative(path), access, 7, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x02000000 | 0x00200000 | 0x00100000 /* folders too, links not followed, nothing downloaded */, IntPtr.Zero);

    /// <summary>Whether the opened item really is at the path: no link on the way led elsewhere.</summary>
    public static bool IsAt(SafeFileHandle handle, string path)
    {
        var text = new StringBuilder(path.Length + 64);
        var length = GetFinalPathNameByHandle(handle, text, text.Capacity, 0);
        return length > 0 && length < text.Capacity // a longer path is another path
            && string.Equals(ExactPath.Normal(text.ToString()).TrimEnd('\\'), Path.GetFullPath(path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>How many names (hard links) a file has; 1 when Windows does not say.</summary>
    public static uint Names(SafeFileHandle handle)
    {
        var info = new byte[52]; // BY_HANDLE_FILE_INFORMATION; the number of links is at 40
        return GetFileInformationByHandle(handle, info) ? BitConverter.ToUInt32(info, 40) : 1;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetFinalPathNameByHandleW", SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, int length, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, byte[] info);
}
