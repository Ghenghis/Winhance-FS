using System;
using System.Collections.Generic;
using System.IO;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>What Windows says about a drive. <paramref name="Error"/> is its error code, 0 when the drive answers.</summary>
internal sealed record DriveFacts(int Error)
{
    public bool IsReadOnly { get; init; }

    /// <summary>Gets a value indicating whether its file system keeps permissions (NTFS does, FAT and exFAT do not).</summary>
    public bool HasPermissions { get; init; }

    /// <summary>Gets the bytes this account may still use; less than <see cref="Free"/> when it has a quota.</summary>
    public long FreeForUser { get; init; }

    public long Free { get; init; }

    public long Total { get; init; }
}

/// <summary>What Windows says about an item itself; a link is not followed.</summary>
internal sealed record ItemFacts(int Error)
{
    public FileAttributes Attributes { get; init; }

    public long Length { get; init; }

    /// <summary>Gets where the item leads, when it is a link; null when it is none.</summary>
    public string? LinkTarget { get; init; }

    public bool IsFolder => Attributes.HasFlag(FileAttributes.Directory);
}

/// <summary>Windows' own answers behind a diagnosis (a fake in tests for what cannot be made to happen on a test PC).</summary>
internal interface IAccessProbe
{
    /// <summary>Gets a value indicating whether this program may do more than the account's ordinary programs: it runs as
    /// administrator, or uses the rights of a backup program, which open folders whatever their permissions say.</summary>
    bool MayDoMore { get; }

    DriveFacts Drive(string root);

    ItemFacts Item(string path);

    /// <summary>Whether a link leads to something: 0, or Windows' error code.</summary>
    int Follow(string path);

    /// <summary>
    /// Opens the item with just the rights the operation needs, and closes it again: 0, or Windows' error code. Nothing is
    /// read, written, downloaded or renamed.
    /// </summary>
    /// <param name="strict">Opens it as many programs do, not letting others write meanwhile.</param>
    int Try(string path, AccessOperation operation, bool folder, bool strict);

    /// <summary>The rights the account's ordinary programs have (without administrator rights, even when this program has
    /// them); null when the permissions cannot be read.</summary>
    uint? Granted(string path);

    /// <summary>Whether Controlled folder access is on and covers the path.</summary>
    bool IsControlledFolder(string path);

    /// <summary>The drives locked by BitLocker now, e.g. <c>E:\</c>.</summary>
    IReadOnlyList<string> LockedDrives();
}

/// <summary>Windows' error codes a diagnosis tells apart.</summary>
internal static class WindowsError
{
    public const int FileNotFound = 2;
    public const int PathNotFound = 3;
    public const int AccessDenied = 5;
    public const int WriteProtected = 19;
    public const int NotReady = 21;
    public const int SharingViolation = 32;

    /// <summary>FVE_E_LOCKED_VOLUME: the drive is locked by BitLocker.</summary>
    public const int BitLockerLocked = unchecked((int)0x80310000);

    /// <summary>The cause an error code stands for; null when it needs a closer look (access denied) or is not known.</summary>
    public static AccessCause? Cause(int error) => error switch
    {
        0 => AccessCause.None,
        FileNotFound or PathNotFound => AccessCause.MissingPath,
        SharingViolation or 33 or 303 or 1224 => AccessCause.SharingViolation, // in use, a part locked, being deleted, mapped by a program
        WriteProtected => AccessCause.ReadOnly,
        15 or NotReady or 53 or 55 or 64 or 67 or 433 or 1167 or 1231 or 1617 => AccessCause.OfflineVolume, // no drive, no disk in it, network gone, removed
        23 or 27 or 483 or 1005 or 1006 or 1117 or 1392 or 1393 => AccessCause.DamagedStorage,
        39 or 112 => AccessCause.LowSpace,
        1295 => AccessCause.Quota,
        111 or 206 => AccessCause.PathTooLong,
        225 or 226 or 1260 => AccessCause.PolicyBlock, // antivirus, group policy
        (>= 362 and <= 398) or 404 => AccessCause.CloudPlaceholder,
        1920 or 1921 or (>= 4390 and <= 4394) => AccessCause.BrokenLink,
        >= 6000 and <= 6023 => AccessCause.EncryptedFile,
        BitLockerLocked => AccessCause.VolumeLocked,
        _ => null,
    };
}
