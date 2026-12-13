using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// One undo history (Ctrl+Z) for File Browser operations: copy, move, paste, rename, new folder and delete to the
/// Recycle Bin. Undo never destroys anything: copies it removes go to the Recycle Bin, items are only moved back
/// when their old place is free, and an item that changed since the operation is kept and reported.
/// </summary>
public interface IFileUndoService
{
    /// <summary>Raised when the history changes.</summary>
    event EventHandler? Changed;

    /// <summary>Gets a value indicating whether there is something to undo.</summary>
    bool CanUndo { get; }

    /// <summary>Gets what the next undo will reverse, for tooltips ("Undo: Copy 3 items to D:\Backup").</summary>
    string? NextDescription { get; }

    /// <summary>Adds an operation to the history (entries without steps are ignored).</summary>
    void Record(UndoEntry entry);

    /// <summary>Reverses the most recent operation. Returns null when there is nothing to undo.</summary>
    Task<UndoResult?> UndoAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Reverses one recorded operation wherever it is in the history (plan D8: undo of an approved assistant
    /// proposal) and removes it from the history. Returns null when it is no longer there (already undone, or older
    /// than the history keeps).
    /// </summary>
    Task<UndoResult?> UndoEntryAsync(UndoEntry entry, CancellationToken cancellationToken = default);
}

/// <summary>How one step of an operation is reversed.</summary>
public enum UndoStepKind
{
    /// <summary>
    /// <see cref="UndoStep.Path"/> was created (a copy or a new folder): send it to the Recycle Bin. A file is only
    /// removed while it still has the recorded size and time; with <see cref="UndoStep.OnlyIfEmpty"/> a folder is
    /// only removed while it is empty.
    /// </summary>
    RemoveCreated,

    /// <summary><see cref="UndoStep.OriginalPath"/> was moved or renamed to <see cref="UndoStep.Path"/>: move it back.</summary>
    MoveBack,

    /// <summary><see cref="UndoStep.OriginalPath"/> was sent to the Recycle Bin: restore it to where it was.</summary>
    RestoreRecycled,

    /// <summary><see cref="UndoStep.Path"/> was an (emptied) folder that an operation removed: create it again.</summary>
    RecreateFolder,
}

/// <summary>One reversible step.</summary>
/// <param name="Kind">How the step is reversed.</param>
/// <param name="Path">The item as it is after the operation (the copy, the new name); for a recycle, the original path.</param>
/// <param name="OriginalPath">
/// Where it was before (moves, renames and recycles). For copies: what was copied; a copy is only removed while it
/// still holds the same content as that original.
/// </param>
/// <param name="Size">For created files: the size when created.</param>
/// <param name="LastWriteUtc">For created files: the last write time when created.</param>
/// <param name="AtUtc">For recycles: when the item was sent to the Recycle Bin.</param>
/// <param name="OnlyIfEmpty">For created folders: only remove the folder while it is empty.</param>
/// <param name="Fingerprint">
/// For created files: evidence of the content as created (file ID, size, times and, where the drive has no change
/// time, a hash). The file is only removed while it still matches.
/// </param>
/// <param name="RecycledAs">For recycles: the Recycle Bin record (<c>$I</c> file) the item became, when known.</param>
/// <param name="Contents">
/// For a copied folder: exactly what the copy created inside <see cref="Path"/>. Undo removes only those items, and
/// only while unchanged; anything added or changed since is kept.
/// </param>
public sealed record UndoStep(
    UndoStepKind Kind,
    string Path,
    string? OriginalPath = null,
    long? Size = null,
    DateTime? LastWriteUtc = null,
    DateTime? AtUtc = null,
    bool OnlyIfEmpty = false,
    string? Fingerprint = null,
    string? RecycledAs = null,
    IReadOnlyList<CreatedItem>? Contents = null);

/// <summary>An item a folder copy created.</summary>
/// <param name="RelativePath">Its path below the copied folder ("" for the folder itself).</param>
/// <param name="IsDirectory">A folder (removed only when empty).</param>
/// <param name="Fingerprint">For files: see <see cref="UndoStep.Fingerprint"/>; for folders: the folder's own identity.</param>
public sealed record CreatedItem(string RelativePath, bool IsDirectory, string? Fingerprint);

/// <summary>A reversible operation: a description for the UI and its steps in the order they were done.</summary>
public sealed record UndoEntry(string Description, IReadOnlyList<UndoStep> Steps);

/// <summary>What an undo did.</summary>
/// <param name="Description">The operation that was undone.</param>
/// <param name="Undone">Steps reversed.</param>
/// <param name="Problems">Steps that could not be reversed, and why (the item was kept as it is).</param>
public sealed record UndoResult(string Description, int Undone, IReadOnlyList<string> Problems);
