using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>A file deleted in the last days, found by the automatic check, on the drive it was deleted from.</summary>
public sealed record RecentlyDeletedFile(string Drive, DeletedFile File)
{
    /// <summary>When its drive was last read with the file on it, for a file kept from an earlier check while its drive
    /// could not be read; null when it was found by the check the list is from.</summary>
    public DateTime? Seen { get; init; }
}

/// <summary>The last result of the automatic check of recently deleted files.</summary>
/// <param name="Checked">When the drives were last read (local time); null before the first check.</param>
/// <param name="Files">Newest deletion first; files whose deletion time is unknown come last.</param>
public sealed record RecentlyDeletedList(DateTime? Checked, IReadOnlyList<RecentlyDeletedFile> Files)
{
    public static RecentlyDeletedList Empty { get; } = new(null, Array.Empty<RecentlyDeletedFile>());

    /// <summary>Drives that could not be read at the last check, each with the reason.</summary>
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Z8 Deleted-file safety net: files deleted in the last <see cref="Days"/> days (Shift+Delete, programs' deletes,
/// removable drives: what the Recycle Bin misses) are listed with their chance of recovery. The list is refreshed in
/// the background, hidden and silent, and kept between starts, so it is there at once.
/// </summary>
public interface IDeletedFileWatch
{
    /// <summary>How many days back the list goes.</summary>
    public const int Days = 7;

    /// <summary>Gets or sets whether the automatic check runs (on by default). Saved with the list.</summary>
    bool AutoCheck { get; set; }

    /// <summary>Gets the last result, without files older than <see cref="Days"/> days.</summary>
    RecentlyDeletedList Current { get; }

    /// <summary>Raised when <see cref="Current"/> or <see cref="AutoCheck"/> changes. May come from any thread.</summary>
    event EventHandler? Changed;
}
