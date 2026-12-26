using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>
/// Shows that a journal, the record of a copy or a switch was written by this Winhance running as administrator. Those files are in the
/// user's own folder, where any program of the user can write; the key is not. Without it a program could have the app
/// "undo" something that never happened.
/// </summary>
public sealed class RepairSeal
{
    private static readonly SecurityIdentifier[] Trusted =
    {
        new(WellKnownSidType.BuiltinAdministratorsSid, null),
        new(WellKnownSidType.LocalSystemSid, null),
    };

    private const int KeyLength = 32;

    private readonly string? _file;
    private readonly bool _adminOnly;
    private byte[]? _key;
    private byte[]? _kept;

    /// <summary>The key of this PC in <c>%ProgramData%\Winhance-FS</c>, for administrators only. A portable copy, which
    /// leaves nothing on the PC and may be on a drive without permissions, keeps an unprotected one beside its data.</summary>
    public RepairSeal()
        : this(AppDataPaths.IsRelocated ? AgentFiles.Folder("repair.key") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Winhance-FS", "repair.key"), !AppDataPaths.IsRelocated)
    {
    }

    internal RepairSeal(string file, bool adminOnly)
    {
        _file = file;
        _adminOnly = adminOnly;
        using var user = WindowsIdentity.GetCurrent();
        Problem = adminOnly && !new WindowsPrincipal(user).IsInRole(WindowsBuiltInRole.Administrator)
            ? "Winhance makes repairs only when it runs as administrator."
            : null;
    }

    internal RepairSeal(byte[] key) => _key = key;

    /// <summary>Gets why nothing can be sealed, or null.</summary>
    public string? Problem { get; }

    /// <summary>The seal of a text. Makes the key when there is none yet.</summary>
    public string Of(string text) => Convert.ToHexString(HMACSHA256.HashData(_key ??= Read() ?? Create(), Encoding.UTF8.GetBytes(text)));

    public bool Fits(string text, string? seal) =>
        seal != null && (_key ??= Read()) != null && CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Of(text)), Encoding.ASCII.GetBytes(seal));

    /// <summary>Remembers which text of its kind is the last one, beside the key: a seal alone also fits an older text.</summary>
    public void Keep(string text)
    {
        _key ??= Read() ?? Create();
        _kept = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        if (_file != null)
        {
            using var file = new FileStream(_file, FileMode.Open, FileAccess.Write, FileShare.Read, 1, FileOptions.WriteThrough);
            file.Position = KeyLength;
            file.Write(_kept);
        }
    }

    /// <summary>Whether this is the text that was kept last; null when none ever was.</summary>
    /// <param name="text">Null when there is no such text any more.</param>
    public bool? IsKept(string? text)
    {
        _key ??= _file == null ? null : Read();
        return _kept == null ? null : text != null && _kept.AsSpan().SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }

    private byte[]? Read()
    {
        try
        {
            using var file = new FileStream(_file!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var all = new byte[2 * KeyLength];
            if ((_adminOnly && !IsAdminOnly(file.GetAccessControl())) || file.Length is not (KeyLength or 2 * KeyLength) || file.ReadAtLeast(all, all.Length, throwOnEndOfStream: false) != file.Length)
            {
                return null;
            }

            _kept = file.Length > KeyLength ? all[KeyLength..] : null;
            return all[..KeyLength];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private byte[] Create()
    {
        var key = RandomNumberGenerator.GetBytes(KeyLength);
        Directory.CreateDirectory(Path.GetDirectoryName(_file!)!);
        File.Delete(_file!); // one that could not be read above was not made by Winhance as administrator
        if (!_adminOnly)
        {
            File.WriteAllBytes(_file!, key);
            return key;
        }

        var access = new FileSecurity();
        access.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        access.SetOwner(Trusted[0]);
        foreach (var who in Trusted)
        {
            access.AddAccessRule(new FileSystemAccessRule(who, FileSystemRights.FullControl, AccessControlType.Allow));
        }

        using var file = new FileInfo(_file!).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.WriteThrough, access);
        file.Write(key);
        return key;
    }

    /// <summary>Whether only administrators and Windows own and can open a file.</summary>
    internal static bool IsAdminOnly(FileSecurity access) =>
        access.GetOwner(typeof(SecurityIdentifier)) is SecurityIdentifier owner && Trusted.Contains(owner)
        && access.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().All(r => r.AccessControlType == AccessControlType.Deny || Trusted.Contains((SecurityIdentifier)r.IdentityReference));
}
