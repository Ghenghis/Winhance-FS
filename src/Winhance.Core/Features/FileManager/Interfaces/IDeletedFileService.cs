using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>How much of a deleted file can still be read back.</summary>
public enum DeletedFileVerdict
{
    /// <summary>None of its space was reused (or the data is inside the drive table record).</summary>
    Recoverable,

    /// <summary>Some of its space now belongs to other files, or reads back blank: the copy will have damaged parts.</summary>
    Partial,

    /// <summary>All of its space was reused by other files.</summary>
    Overwritten,

    /// <summary>The record cannot be recovered from (compressed, encrypted, or split across records).</summary>
    Unsupported,

    /// <summary>The drive erased the freed space (SSD TRIM): nothing is left to recover.</summary>
    Erased,
}

/// <summary>
/// A deleted file still described in a drive's Master File Table (NTFS) or folders (FAT32, exFAT), or a file found in
/// free space by its signature (<see cref="FoundBySignature"/>).
/// </summary>
public sealed record DeletedFile(
    long Record,
    string Name,
    string Path,
    bool FolderKnown,
    bool FolderDeleted,
    long Size,
    DateTime? Modified,
    DeletedFileVerdict Verdict,
    string? Reason,
    long ReusedClusters,
    long TotalClusters)
{
    /// <summary>
    /// The drive-table record's sequence number when the file was listed. Recovery checks the record still holds
    /// this file (a later file of the same name deleted from the same record has another number).
    /// </summary>
    public int? Seq { get; init; }

    /// <summary>
    /// When the file was deleted (local time): from the drive's change journal, or from the activity log of live
    /// index updates; null when neither knows. Only the automatic check of recently deleted files asks for it.
    /// </summary>
    public DateTime? Deleted { get; init; }

    /// <summary>
    /// Plan D6: found in free space by its signature (its file-table or folder entry is gone). <see cref="Record"/> is
    /// then where it starts on the drive (in bytes), the name says where it was found, and there is no folder or time.
    /// </summary>
    public bool FoundBySignature { get; init; }

    /// <summary>The kind of a file found by its signature: "jpeg", "png", "pdf", "zip" or "mp4".</summary>
    public string? Kind { get; init; }

    public bool CanRecover => Verdict is DeletedFileVerdict.Recoverable or DeletedFileVerdict.Partial;
}

public sealed record DeletedFileScanOptions
{
    /// <summary>Part of the name or old path (case-insensitive); empty for every deleted file.</summary>
    public string Query { get; init; } = string.Empty;

    public int Limit { get; init; } = 1000;

    /// <summary>Also list files whose space was entirely reused.</summary>
    public bool IncludeOverwritten { get; init; }

    /// <summary>
    /// Only files deleted at or after this time, newest first, with <see cref="DeletedFile.Deleted"/> read from the
    /// drive's change journal. A file the journal does not date is kept when it was modified after this time, or when
    /// the journal does not reach back that far (its time is then unknown).
    /// </summary>
    public DateTime? DeletedSince { get; init; }

    /// <summary>Leave out the churn of Windows and programs (system folders, app data, temporary files).</summary>
    public bool MyFilesOnly { get; init; }

    /// <summary>
    /// A check the app makes by itself: it never waits for, and gives way to, the user's own scans and recoveries.
    /// When one is running or starts meanwhile, the result is <see cref="DeletedFileScan.Busy"/>.
    /// </summary>
    public bool Background { get; init; }
}

public sealed record DeletedFileScan(
    string Drive,
    IReadOnlyList<DeletedFile> Files,
    int Total,
    bool Truncated,
    long RecordsScanned,
    string? Error = null)
{
    public bool Success => Error == null;

    /// <summary>A background check gave way to the user's own scan or recovery; nothing was read.</summary>
    public bool Busy { get; init; }

    /// <summary>With <see cref="DeletedFileScanOptions.DeletedSince"/>: how far back the drive's change journal
    /// reaches (local time), or null when it could not be read.</summary>
    public DateTime? JournalFrom { get; init; }

    /// <summary>A search by file signature: the bytes it searched (the free space, or a whole disk image).</summary>
    public long BytesSearched { get; init; }
}

public sealed record DeletedFileRecovery(
    bool Success,
    string? Path,
    long Bytes,
    DeletedFileVerdict Verdict,
    long ReusedClusters,
    long BlankClusters,
    string? Error)
{
    /// <summary>
    /// Plan B4: the drive was locked for the copy, so no other program could write to it. When false (the Windows
    /// drive, or a drive with files open), space freed and reused by another program during the copy cannot be ruled
    /// out, and the result says so.
    /// </summary>
    public bool DriveLocked { get; init; }
}

/// <summary>
/// Lists files deleted from a drive whose entries are still there (NTFS: the Master File Table; FAT32 and exFAT: the
/// folders), finds files whose entries are gone by their signature in free space, and copies them back to a folder on
/// a different drive. Reads the drive directly (needs Administrator rights) and never writes to it. A disk image file
/// of a FAT32 or exFAT volume can be given instead of a drive; it is only read.
/// </summary>
public interface IDeletedFileService
{
    /// <summary>Ready NTFS, FAT32 and exFAT drives that can be scanned, e.g. <c>C:\</c>.</summary>
    IReadOnlyList<string> ScannableDrives();

    Task<DeletedFileScan> ScanAsync(string drive, DeletedFileScanOptions options, IProgress<long>? recordsRead = null, CancellationToken ct = default);

    /// <summary>
    /// Copies the deleted file into <paramref name="destinationFolder"/>, which must be on another drive (writing to the same
    /// drive could overwrite the very space being recovered). An existing file is never replaced.
    /// </summary>
    Task<DeletedFileRecovery> RecoverAsync(string drive, DeletedFile file, string destinationFolder, CancellationToken ct = default);

    /// <summary>
    /// Plan D6: searches the free space of the drive (or the whole of a disk image without a known file system) for
    /// JPEG, PNG, PDF, ZIP/DOCX and MP4 files by their signature, for files whose entries are gone. Runs at background
    /// priority; <paramref name="bytesRead"/> reports the bytes searched so far. The files have
    /// <see cref="DeletedFile.FoundBySignature"/> set and are recovered with <see cref="RecoverAsync"/>.
    /// </summary>
    Task<DeletedFileScan> FindBySignatureAsync(string drive, int limit, IProgress<long>? bytesRead = null, CancellationToken ct = default);

    /// <summary>True when the folder is on the given drive (mount points included).</summary>
    bool IsOnDrive(string folder, string drive);
}
