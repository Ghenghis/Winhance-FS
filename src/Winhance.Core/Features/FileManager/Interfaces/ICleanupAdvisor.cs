using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// Finds things that are usually safe to remove: old installers in Downloads, old temporary files, caches that
/// programs rebuild, crash dumps, and large files nobody has touched for a long time. It only suggests; removing is
/// up to the caller (the app sends the chosen items to the Recycle Bin, with Undo).
/// </summary>
public interface ICleanupAdvisor
{
    /// <summary>Looks for suggestions. Folders that cannot be read are skipped.</summary>
    Task<CleanupReport> FindAsync(CleanupOptions? options = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>What a suggestion is.</summary>
public enum CleanupKind
{
    /// <summary>An installer or disk image in Downloads that was not changed for a while.</summary>
    OldInstaller,

    /// <summary>An item in a temporary folder that nothing has written to for a while.</summary>
    TempFile,

    /// <summary>A cache folder that its program rebuilds when needed (it may download things again).</summary>
    Cache,

    /// <summary>Crash dumps and error reports.</summary>
    CrashDump,

    /// <summary>A large file not modified for a long time (from the search index).</summary>
    LargeUntouched,
}

/// <summary>Where and how to look; empty folders lists mean the usual places.</summary>
/// <param name="InstallerAgeDays">Installers older than this many days are suggested.</param>
/// <param name="TempAgeDays">Temporary items older than this many days are suggested.</param>
/// <param name="LargeFileBytes">Files at least this big count as large.</param>
/// <param name="LargeFileAgeDays">Large files not modified for this many days are suggested.</param>
/// <param name="DownloadsFolder">The Downloads folder (default: the user's).</param>
/// <param name="TempFolders">Temporary folders (default: the user's and Windows').</param>
/// <param name="CacheFolders">Cache and crash-dump folders (default: well-known ones).</param>
public sealed record CleanupOptions(
    int InstallerAgeDays = 30,
    int TempAgeDays = 7,
    long LargeFileBytes = 1L << 30,
    int LargeFileAgeDays = 365,
    string? DownloadsFolder = null,
    IReadOnlyList<string>? TempFolders = null,
    IReadOnlyList<CleanupLocation>? CacheFolders = null);

/// <summary>A cache or crash-dump folder to suggest as a whole.</summary>
/// <param name="Path">The folder.</param>
/// <param name="Label">What it is ("npm cache").</param>
/// <param name="Kind"><see cref="CleanupKind.Cache"/> or <see cref="CleanupKind.CrashDump"/>.</param>
public sealed record CleanupLocation(string Path, string Label, CleanupKind Kind);

/// <summary>One thing that could go to the Recycle Bin.</summary>
/// <param name="Kind">What it is.</param>
/// <param name="Path">The file or folder.</param>
/// <param name="IsDirectory">A folder (removed as a whole).</param>
/// <param name="Size">Bytes it takes (for folders: everything inside).</param>
/// <param name="LastWriteUtc">When anything in it was last written.</param>
/// <param name="Reason">Why it is suggested, for the preview.</param>
/// <param name="Recommended">Selected by default: only things that are clearly disposable.</param>
public sealed record CleanupCandidate(
    CleanupKind Kind,
    string Path,
    bool IsDirectory,
    long Size,
    DateTime LastWriteUtc,
    string Reason,
    bool Recommended);

/// <summary>The suggestions, and the places that could not be checked (and why).</summary>
public sealed record CleanupReport(IReadOnlyList<CleanupCandidate> Suggestions, IReadOnlyList<string> Skipped)
{
    /// <summary>Gets the total size of the suggestions.</summary>
    public long TotalSize
    {
        get
        {
            long total = 0;
            foreach (var s in Suggestions)
            {
                total += s.Size;
            }

            return total;
        }
    }
}
