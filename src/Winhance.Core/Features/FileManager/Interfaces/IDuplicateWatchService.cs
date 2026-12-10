using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// A new download that is a byte-for-byte copy of files already on the PC (plan Z6).
/// </summary>
/// <param name="Path">The downloaded file.</param>
/// <param name="Size">Its size in bytes.</param>
/// <param name="ModifiedUtc">When it was last written, as checked.</param>
/// <param name="Copies">Files elsewhere with exactly the same bytes, still on disk.</param>
/// <param name="FoundUtc">When the copy was found.</param>
public sealed record DuplicateDownload(string Path, long Size, DateTime ModifiedUtc, IReadOnlyList<string> Copies, DateTime FoundUtc);

/// <summary>
/// Duplicate watch (plan Z6): watches the Downloads folder and lists new downloads that are byte-for-byte copies of
/// files already on the PC. Works in the background without a window or question; nothing is ever moved or deleted.
/// The list keeps the last 30 days; an entry goes when the download (or every copy of it) is gone, or when dismissed.
/// </summary>
public interface IDuplicateWatchService
{
    /// <summary>Raised when the list changes (a copy found, an entry dismissed or dropped). May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>Gets the folders being watched (the Downloads folder).</summary>
    IReadOnlyList<string> Folders { get; }

    /// <summary>
    /// The downloads found to be copies, newest first, without dismissed ones. Entries whose download or copies are
    /// gone are dropped first.
    /// </summary>
    IReadOnlyList<DuplicateDownload> GetFound();

    /// <summary>Hides an entry for good (the files are not touched).</summary>
    void Dismiss(string path);
}
