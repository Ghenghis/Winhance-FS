using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>How two files of the same name are compared (plan D9).</summary>
public enum FolderCompareBy
{
    /// <summary>Same size and same last-write time.</summary>
    SizeAndDate,

    /// <summary>Same content (read and compared; slower, ignores dates).</summary>
    Content,
}

/// <summary>Where a file is, compared between the two folders.</summary>
public enum FolderCompareState
{
    OnlyLeft,
    OnlyRight,
    Different,
    Same,
}

/// <summary>One file of a folder comparison (paths are relative to both folders).</summary>
public sealed record FolderCompareRow(
    string RelativePath,
    FolderCompareState State,
    long? LeftSize,
    long? RightSize,
    DateTime? LeftModified,
    DateTime? RightModified);

/// <summary>Two folders compared side by side (subfolders included; hidden files left out).</summary>
public sealed record FolderCompareReport(string Left, string Right, FolderCompareBy By, IReadOnlyList<FolderCompareRow> Rows)
{
    public int OnlyLeft => Rows.Count(r => r.State == FolderCompareState.OnlyLeft);

    public int OnlyRight => Rows.Count(r => r.State == FolderCompareState.OnlyRight);

    public int Different => Rows.Count(r => r.State == FolderCompareState.Different);

    public int Same => Rows.Count(r => r.State == FolderCompareState.Same);
}

/// <summary>What a one-way sync does to one file on the right.</summary>
public enum FolderSyncStepKind
{
    /// <summary>The file is only on the left: it is copied to the right.</summary>
    Copy,

    /// <summary>The file differs: the right one goes to the Recycle Bin and the left one is copied over.</summary>
    Replace,
}

/// <summary>One step of a sync preview.</summary>
public sealed record FolderSyncStep(string RelativePath, FolderSyncStepKind Kind, long Size);

/// <summary>What a one-way sync left → right would do. Files only on the right are left alone (never deleted).</summary>
public sealed record FolderSyncPlan(string Left, string Right, IReadOnlyList<FolderSyncStep> Steps)
{
    public long Bytes => Steps.Sum(s => s.Size);
}

/// <summary>One step a sync did, as needed for undo.</summary>
/// <param name="RelativePath">The file.</param>
/// <param name="Kind">Copied or replaced.</param>
/// <param name="Size">Bytes written.</param>
/// <param name="WrittenUtc">The right file's last-write time after the sync: undo removes it only while unchanged.</param>
/// <param name="RecycledAs">For a replace: the Recycle Bin record the old right file became, when known.</param>
public sealed record FolderSyncDone(string RelativePath, FolderSyncStepKind Kind, long Size, DateTime WrittenUtc, string? RecycledAs);

/// <summary>A sync that ran, kept for undo.</summary>
public sealed record FolderSyncRun(string Id, string Left, string Right, DateTime AtUtc, IReadOnlyList<FolderSyncDone> Done)
{
    /// <summary>Gets the folders the sync made on the right (removed again by undo while empty).</summary>
    public IReadOnlyList<string> CreatedFolders { get; init; } = Array.Empty<string>();

    /// <summary>Gets when it was undone, or null.</summary>
    public DateTime? UndoneUtc { get; init; }
}

/// <summary>What a sync did; <see cref="Problems"/> lists the files it left as they were, and why.</summary>
public sealed record FolderSyncOutcome(FolderSyncRun Run, IReadOnlyList<string> Problems);

/// <summary>What undoing a sync did.</summary>
public sealed record FolderSyncUndoResult(int Undone, IReadOnlyList<string> Problems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// Plan D9: two folders compared side by side (only left, only right, different, same; by size and date or by
/// content) and a one-way sync left → right with a preview first. The sync copies what is only on the left and
/// replaces what differs; a replaced file goes to the Recycle Bin first, files only on the right are never touched.
/// Each file is checked again just before it is written. A sync can be undone: copies go to the Recycle Bin and the
/// replaced files come back (each only while it is as the sync left it).
/// </summary>
public interface IFolderSyncService
{
    /// <summary>Raised when the list of syncs changes. May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>Gets the syncs that ran, newest first.</summary>
    IReadOnlyList<FolderSyncRun> Runs { get; }

    /// <summary>Compares the two folders. Throws <see cref="System.IO.DirectoryNotFoundException"/> when one is missing
    /// and <see cref="ArgumentException"/> when they are the same folder or one is inside the other.</summary>
    Task<FolderCompareReport> CompareAsync(string left, string right, FolderCompareBy by, CancellationToken cancellationToken = default);

    /// <summary>The preview of a one-way sync left → right from a comparison.</summary>
    FolderSyncPlan PlanLeftToRight(FolderCompareReport report);

    /// <summary>Runs a previewed sync.</summary>
    Task<FolderSyncOutcome> SyncAsync(FolderSyncPlan plan, CancellationToken cancellationToken = default);

    /// <summary>Undoes a sync, last file first.</summary>
    Task<FolderSyncUndoResult> UndoAsync(string runId, CancellationToken cancellationToken = default);
}
