using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>A problem Windows does not point out (plan H10).</summary>
public enum ProblemKind
{
    /// <summary>A path of 260 characters or more: many programs cannot open, copy or back it up.</summary>
    LongPath,

    /// <summary>Names in one folder that differ only by case (case-sensitive folders): most programs see one.</summary>
    CaseClash,

    /// <summary>A folder tree without a single file in it.</summary>
    EmptyFolders,

    /// <summary>A shortcut (.lnk) whose target is gone.</summary>
    BrokenShortcut,

    /// <summary>A file modified more than a day in the future (a wrong clock).</summary>
    FutureDate,

    /// <summary>A file with nothing in it (markers kept empty on purpose are left out).</summary>
    ZeroByte,

    /// <summary>A folder with very many files directly inside (100,000 by default).</summary>
    CrowdedFolder,
}

/// <summary>One problem found.</summary>
/// <param name="Path">The file or folder (for a case clash: the folder holding the names).</param>
/// <param name="Count">Long paths: entries at or under the path; empty trees: folders in the tree; crowded folders:
/// files directly inside; case clashes: names that clash.</param>
/// <param name="Size">Bytes; for long paths the path's length in characters.</param>
/// <param name="ModifiedUtc">Future dates: the modified time.</param>
/// <param name="Names">Case clashes: the names that differ only by case.</param>
/// <param name="Target">Broken shortcuts: where the shortcut points.</param>
public sealed record FoundProblem(
    ProblemKind Kind,
    string Path,
    long Count = 0,
    long Size = 0,
    DateTime? ModifiedUtc = null,
    IReadOnlyList<string>? Names = null,
    string? Target = null)
{
    /// <summary>Gets whether the safe fix (to the Recycle Bin, with undo) applies to this kind.</summary>
    public bool CanRecycle => Kind is ProblemKind.EmptyFolders or ProblemKind.BrokenShortcut or ProblemKind.ZeroByte;
}

/// <summary>The problems of one kind; <paramref name="Total"/> is how many there are (the list may be capped).</summary>
public sealed record ProblemGroup(ProblemKind Kind, long Total, IReadOnlyList<FoundProblem> Items);

/// <summary>What the problem finders found.</summary>
/// <param name="Scope">The folder looked at; null for the whole search index.</param>
/// <param name="FromIndex">Read from the search index (no disk scan); otherwise the folder was walked.</param>
/// <param name="Complete">False when some sizes or dates were not in the index.</param>
/// <param name="Note">Why nothing could be looked at, or null.</param>
public sealed record ProblemScan(
    string? Scope,
    IReadOnlyList<ProblemGroup> Groups,
    bool FromIndex,
    bool Complete,
    long Milliseconds,
    string? Note)
{
    public static ProblemScan Nothing(string note) => new(null, Array.Empty<ProblemGroup>(), false, true, 0, note);
}

/// <summary>
/// Problem finders (plan H10): paths too long, names that differ only by case, empty folder trees, broken shortcuts,
/// future dates, zero-byte files and folders with very many files. Read from the live name index where the place is
/// indexed, otherwise by walking the folder. Nothing is changed here; fixes go to the Recycle Bin through the app,
/// after <see cref="StillThere"/> checks the disk again.
/// </summary>
public interface IProblemFinderService
{
    /// <summary>Looks under <paramref name="folder"/>, or the whole search index when null.</summary>
    Task<ProblemScan> FindAsync(string? folder, CancellationToken cancellationToken = default);

    /// <summary>Checks on disk, just before a fix, that the problem is still there and the fix is still safe: the
    /// folder tree still holds no file, the shortcut's target is still missing, the file is still empty.</summary>
    bool StillThere(FoundProblem problem);
}
