using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// Instant file-name search over whole drives and folders, powered by the Rust engine (nexus_core.dll).
/// NTFS drives are read straight from the Master File Table (a few seconds for millions of files, needs
/// Administrator rights); folders and other drives are scanned. The index is saved to disk and reloaded at
/// start-up, so searching works immediately.
/// </summary>
public interface INexusIndexerService
{
    /// <summary>Gets a value indicating whether the native engine was loaded.</summary>
    bool IsAvailable { get; }

    /// <summary>Gets why the engine is unavailable, or null.</summary>
    string? UnavailableReason { get; }

    /// <summary>Gets the engine version, or null when unavailable.</summary>
    string? EngineVersion { get; }

    /// <summary>Gets a value indicating whether an index is loaded and can be searched.</summary>
    bool HasIndex { get; }

    /// <summary>Gets a value indicating whether an index is being built.</summary>
    bool IsBuilding { get; }

    /// <summary>Gets the loaded index, or null.</summary>
    NexusIndexInfo? Current { get; }

    /// <summary>Gets where the index is saved.</summary>
    string IndexFilePath { get; }

    /// <summary>Raised when an index is built or loaded.</summary>
    event EventHandler? IndexChanged;

    /// <summary>Raised when live updates start or stop, or a drive's live state changes.</summary>
    event EventHandler? LiveStatusChanged;

    /// <summary>
    /// Starts keeping the loaded index up to date from the drives' NTFS change journals (whole drives read from
    /// the drive table as Administrator); other roots are reported with the reason. Changes are saved to
    /// <see cref="IndexFilePath"/> about once a minute and when live updates stop.
    /// </summary>
    Task<NexusLiveStatus> StartLiveUpdatesAsync(CancellationToken cancellationToken = default);

    /// <summary>Stops live updates, saving pending changes.</summary>
    void StopLiveUpdates();

    /// <summary>Gets how live updates are doing.</summary>
    NexusLiveStatus GetLiveStatus();

    /// <summary>
    /// What changed recently on the live drives, newest first: files created, deleted, renamed, moved or
    /// modified, as seen by live updates (including changes made while the app was closed, replayed from the
    /// change journal at start). Kept next to <see cref="IndexFilePath"/> for up to 30 days, subject to a limit of
    /// 50,000 events: on a busy drive the oldest events are dropped sooner, so an older change inside the requested
    /// period can be missing.
    /// </summary>
    Task<NexusActivityReport> GetActivityAsync(NexusActivityQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// What the last self-check of the saved index found and did, when it found the file damaged (2.0, plan B8):
    /// for example that the index is being built again in the background. Null when nothing was wrong.
    /// </summary>
    string? RepairNote => null;

    /// <summary>Loads the saved index, if one exists. Returns null when there is none or it cannot be read.</summary>
    Task<NexusIndexInfo?> LoadSavedIndexAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Builds a new index of the given drives (<c>C:\</c>) or folders and saves it. The previous index stays
    /// searchable until the new one is complete. <paramref name="progress"/> receives the number of items found
    /// so far. Throws <see cref="OperationCanceledException"/> when cancelled.
    /// </summary>
    Task<NexusIndexInfo> BuildIndexAsync(IReadOnlyList<string> roots, IProgress<long>? progress = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Searches file and folder names. All words must appear in the name; <c>"quoted text"</c> is one term;
    /// <c>*</c> and <c>?</c> match the whole name; a term with <c>\</c> matches the full path; <c>!word</c>
    /// excludes; <c>ext:pdf;docx</c>, <c>file:</c> and <c>folder:</c> filter; <c>size:&gt;1gb</c>,
    /// <c>size:10mb..2gb</c>, <c>dm:today</c>, <c>dm:7d</c>, <c>dm:2024-03</c>, <c>dm:&gt;30d</c> (older than) and
    /// <c>regex:^IMG_\d+</c> filter by size, modified date and pattern. Folders report the total size of
    /// everything inside. Sorted by <see cref="NexusSort.Size"/> or <see cref="NexusSort.Modified"/>, an empty
    /// query matches everything. Throws <see cref="InvalidOperationException"/> when part of the query is not
    /// understood (for example a bad regular expression).
    /// </summary>
    Task<NexusSearchResult> SearchAsync(string query, int limit = 200, CancellationToken cancellationToken = default, NexusSort sort = NexusSort.Relevance);

    /// <summary>
    /// Which of <paramref name="items"/> the file-name query <paramref name="query"/> matches (the same rules as
    /// <see cref="SearchAsync"/>), without an index: the positions of those that match. Saved-search alerts check new
    /// files with it (plan D13). Throws <see cref="InvalidOperationException"/> when the query is not understood or the
    /// engine is not available.
    /// </summary>
    Task<IReadOnlyList<int>> MatchAsync(string query, IReadOnlyList<NexusMatchItem> items, CancellationToken cancellationToken = default);

    /// <summary>
    /// Folder sizes from the index, without scanning the disk. With <paramref name="largest"/> false: what is
    /// directly inside <paramref name="folder"/> (files and subfolders, largest first), or the indexed drives
    /// and folders when <paramref name="folder"/> is null. With <paramref name="largest"/> true: the largest
    /// folders anywhere below it. Throws <see cref="InvalidOperationException"/> when there is no index or the
    /// folder is not in it.
    /// </summary>
    Task<NexusFolderReport> GetFolderSizesAsync(string? folder, bool largest = false, int limit = 100, CancellationToken cancellationToken = default);

    /// <summary>
    /// Files that share their size with at least one other file of <paramref name="minSize"/> bytes or more (0
    /// includes empty files), in any of <paramref name="folders"/> (or everything indexed when null or empty), from
    /// the index without reading the disk: the only files that can be duplicates. Groups that could waste the most
    /// space come first. Folders that are not in the index are listed in the report; throws
    /// <see cref="InvalidOperationException"/> when there is no index or none of the folders is in it.
    /// </summary>
    Task<NexusSizeGroupReport> GetSizeGroupsAsync(IReadOnlyList<string>? folders, long minSize, int limit = 500, int maxPaths = 200, CancellationToken cancellationToken = default);

    /// <summary>
    /// What kinds of file (documents, pictures, video, ...) and which file types take the space, from the index
    /// without scanning the disk: one scope per indexed drive or folder, or one scope for <paramref name="folder"/>.
    /// Throws <see cref="InvalidOperationException"/> when there is no index or the folder is not in it.
    /// </summary>
    Task<NexusKindReport> GetKindsAsync(string? folder = null, int maxTypes = 200, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="GetKindsAsync"/> with one scope per item directly inside <paramref name="folder"/> (each subfolder
    /// and file; the indexed drives when null), read in one pass: what the space map is coloured by.
    /// </summary>
    Task<NexusKindReport> GetChildKindsAsync(string? folder, CancellationToken cancellationToken = default);

    /// <summary>
    /// The kind ("documents", "video", ...) of every extension the engine knows, lower case without the dot, so
    /// single files are coloured the way Drive Atlas counts them. Extensions not listed are "other". Needs no
    /// index; empty when the engine is not available.
    /// </summary>
    IReadOnlyDictionary<string, string> GetKindTable();

    /// <summary>
    /// Plan H10: problems Windows does not point out, from the index in one pass (no disk scan): paths too long, names
    /// that differ only by case, empty folder trees, shortcuts (to check on disk), future dates, zero-byte files and
    /// folders with very many files. Under <paramref name="folder"/>, or the whole index when null. Throws
    /// <see cref="InvalidOperationException"/> when there is no index or the folder is not in it.
    /// </summary>
    Task<NexusProblemReport> GetProblemsAsync(string? folder, NexusProblemOptions options, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plan H9: the files of some kinds (<paramref name="kinds"/>: "pictures", "photos;video", ...; all files when
    /// empty) under <paramref name="folder"/> (or everything indexed), counted per year of their modified time, newest
    /// year first. From the index; no file is opened. Throws <see cref="InvalidOperationException"/> when there is no
    /// index, the folder is not in it or a kind is unknown.
    /// </summary>
    Task<NexusYearReport> GetYearsAsync(string? folder, string kinds, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plan H8: exports one indexed drive or folder as a catalog file (<c>.wfscatalog</c>): one compressed file that
    /// "Catalogued drives" in Search can import and the MCP server can search read-only, on this PC or another. The
    /// file is written in full or not at all. Throws <see cref="InvalidOperationException"/> when there is no index or
    /// the folder is not in it.
    /// </summary>
    Task<NexusCatalogExport> ExportCatalogAsync(string folder, string file, string? label = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plan H8: writes <c>path,size,modified,kind</c> for every file under <paramref name="folder"/> (or everything
    /// indexed) to <paramref name="file"/>, streamed (a line per file, never one row per file in memory), gzip
    /// compressed when <paramref name="gzip"/>. <paramref name="progress"/> gets entries gone through. Cancelling
    /// leaves no file. Throws <see cref="InvalidOperationException"/> when there is no index or the folder is not in it.
    /// </summary>
    Task<NexusCsvExport> ExportCsvAsync(string? folder, string file, bool gzip, IProgress<long>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>What the problem finders look for (plan H10).</summary>
/// <param name="NowUtc">Dates later than a day after this are "in the future".</param>
/// <param name="Limit">Most items per list.</param>
/// <param name="LongPath">Paths this long (characters) or longer are listed.</param>
/// <param name="Crowded">Folders with more files than this directly inside are listed.</param>
public sealed record NexusProblemOptions(DateTime NowUtc, int Limit = 500, int LongPath = 260, long Crowded = 100_000);

/// <summary>One finding of the engine's problem finders.</summary>
/// <param name="Size">Bytes; for long paths the path's length in characters.</param>
/// <param name="Count">Long paths: entries at or under the path; empty trees: folders in the tree; crowded folders:
/// files directly inside; case clashes: how many names clash.</param>
/// <param name="ModifiedUtc">Future dates: the modified time.</param>
/// <param name="Names">Case clashes: the names that differ only by case.</param>
public sealed record NexusProblemItem(string Path, long Size, long Count, DateTime? ModifiedUtc, IReadOnlyList<string> Names);

/// <summary>The findings of one kind: <c>longPaths</c>, <c>caseClashes</c>, <c>emptyFolders</c>, <c>shortcuts</c>,
/// <c>futureDates</c>, <c>zeroByte</c>, <c>crowded</c>. <paramref name="Total"/> is how many there are.</summary>
public sealed record NexusProblemList(string Kind, long Total, IReadOnlyList<NexusProblemItem> Items);

/// <param name="Complete">False when some sizes or dates are not in the index.</param>
public sealed record NexusProblemReport(string? Folder, IReadOnlyList<NexusProblemList> Lists, bool Complete, long Milliseconds);

/// <summary>Plan H9: files of some kinds per year of their modified time.</summary>
/// <param name="Undated">Files whose modified time the index does not have.</param>
public sealed record NexusYearReport(string? Folder, IReadOnlyList<string> Kinds, long Files, long Size, long Undated, IReadOnlyList<NexusYearTotal> Years, long Milliseconds);

/// <summary>One year of a <see cref="NexusYearReport"/>, with its largest file.</summary>
public sealed record NexusYearTotal(int Year, long Files, long Size, long Largest, string LargestPath);

/// <summary>Plan H8: an exported catalog file.</summary>
/// <param name="Entries">Files and folders in it.</param>
public sealed record NexusCatalogExport(DriveCatalog Catalog, string File, long Bytes, long Entries, long Milliseconds);

/// <summary>Plan H8: an exported CSV file.</summary>
public sealed record NexusCsvExport(string File, long Rows, long Bytes, long Milliseconds);

/// <summary>Size and number of files of one kind ("documents", "pictures", ...).</summary>
public sealed record NexusKindTotal(string Kind, long Size, long Files);

/// <summary>One file type. <paramref name="Extension"/> is lower case without the dot, empty for files without one.</summary>
/// <param name="NewestUtc">When the newest file of this type was changed; null when unknown.</param>
public sealed record NexusTypeTotal(string Extension, string Kind, long Size, long Files, long Largest, string LargestPath, DateTime? NewestUtc);

/// <summary>The kinds and types of one indexed drive or folder.</summary>
/// <param name="Kinds">Every kind in display order, including those with no files.</param>
/// <param name="Types">The types that take the most space (capped); <paramref name="TypeCount"/> is how many exist.</param>
public sealed record NexusKindScope(string Path, long Size, long Files, IReadOnlyList<NexusKindTotal> Kinds, IReadOnlyList<NexusTypeTotal> Types, long TypeCount)
{
    /// <summary>Gets the age, copies and safe-to-clean bytes (plan H3); only in <c>GetChildKindsAsync</c>.</summary>
    public NexusScopeFacts? Facts { get; init; }
}

/// <summary>Plan H3: what else colours a space map box. Counts only files whose size the index knows.</summary>
/// <param name="Ages">Bytes last changed within 30 days, within a year, within 3 years, and earlier.</param>
/// <param name="Copies">Bytes in files of 1 MB or more with another file of the same name and size in the index.</param>
/// <param name="Cleanable">Bytes in temporary files and caches.</param>
public sealed record NexusScopeFacts(IReadOnlyList<long> Ages, long Copies, long Cleanable);

/// <param name="Complete">False when some file sizes were not in the index (they count as 0).</param>
public sealed record NexusKindReport(IReadOnlyList<NexusKindScope> Scopes, bool Complete, long Milliseconds);

/// <summary>Files of one size (paths capped; <see cref="Count"/> is the real number).</summary>
public sealed record NexusSizeGroup(long Size, long Count, IReadOnlyList<string> Paths);

/// <summary>Same-size groups from the index.</summary>
/// <param name="Folder">The folder looked in, or null for everything indexed.</param>
/// <param name="Groups">The groups, most possible waste first.</param>
/// <param name="TotalGroups">Groups before the limit.</param>
/// <param name="TotalFiles">Files in those groups.</param>
/// <param name="Complete">False when some sizes in the scope were missing from the index.</param>
/// <param name="Milliseconds">Time taken.</param>
/// <param name="Missing">Requested folders that are not in the index (not searched).</param>
public sealed record NexusSizeGroupReport(string? Folder, IReadOnlyList<NexusSizeGroup> Groups, long TotalGroups, long TotalFiles, bool Complete, long Milliseconds, IReadOnlyList<string> Missing);

/// <summary>Folder sizes for one folder (or all indexed roots).</summary>
/// <param name="Folder">The folder reported on; null for all indexed roots.</param>
/// <param name="Complete">False when some file sizes were not in the index (they count as 0).</param>
public sealed record NexusFolderReport(
    string? Folder,
    long Size,
    long Files,
    bool Complete,
    long Milliseconds,
    IReadOnlyList<NexusFolderSize> Results);

/// <summary>One file or folder in a <see cref="NexusFolderReport"/>; <see cref="Files"/> is 0 for a file.</summary>
public sealed record NexusFolderSize(string Path, string Name, bool IsDirectory, long Size, long Files);

/// <summary>Order of search results.</summary>
public enum NexusSort
{
    /// <summary>Best name match first.</summary>
    Relevance,

    /// <summary>Largest first.</summary>
    Size,

    /// <summary>Most recently modified first.</summary>
    Modified,
}

/// <summary>A loaded index.</summary>
public sealed record NexusIndexInfo(
    long Entries,
    long Files,
    long Folders,
    DateTime BuiltUtc,
    long BuildMilliseconds,
    IReadOnlyList<NexusRootInfo> Roots)
{
    /// <summary>
    /// Gets why a freshly built index could not be saved, or null. When set, the index is searchable in this
    /// process only; the saved (shared) index file was not replaced.
    /// </summary>
    public string? SaveError { get; init; }
}

/// <summary>One indexed drive or folder.</summary>
/// <param name="Method">"mft" (read from the drive's file table) or "scan" (folder walk).</param>
/// <param name="Note">Why the faster method could not be used, if it could not.</param>
public sealed record NexusRootInfo(string Path, string Method, long Entries, string? Note);

/// <summary>Live index updates: whether they run, per root whether it is kept up to date (and why not).</summary>
/// <param name="Running">The background updater runs.</param>
/// <param name="Roots">Each indexed root.</param>
/// <param name="Changes">Changes applied since live updates started.</param>
/// <param name="LastChangeUtc">When the last change was applied.</param>
/// <param name="SavedUtc">When the updated index was last saved.</param>
/// <param name="Error">The last problem (for example saving), or null.</param>
public sealed record NexusLiveStatus(bool Running, IReadOnlyList<NexusLiveRoot> Roots, long Changes, DateTime? LastChangeUtc, DateTime? SavedUtc, string? Error)
{
    /// <summary>Gets a status for "not running".</summary>
    public static NexusLiveStatus Off { get; } = new(false, Array.Empty<NexusLiveRoot>(), 0, null, null, null);
}

/// <summary>One root's live state.</summary>
/// <param name="NeedsRebuild">The drive's change journal moved on (its changes since the index were discarded, or
/// it was recreated): only a new build turns live updates on again. The app then rebuilds by itself (2.0).</param>
public sealed record NexusLiveRoot(string Path, bool Live, string? Reason, bool NeedsRebuild = false);

/// <summary>What happened to a file or folder.</summary>
public enum NexusActivityKind
{
    Created,
    Deleted,
    Renamed,
    Moved,
    Modified,
}

/// <summary>One change seen by live updates.</summary>
/// <param name="Time">When it happened (local time).</param>
/// <param name="OldPath">The path before a rename or move.</param>
public sealed record NexusActivity(DateTime Time, NexusActivityKind Kind, string Path, string? OldPath, bool IsFolder, long Size)
{
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('\\'));
}

/// <summary>Which activity to return.</summary>
public sealed record NexusActivityQuery
{
    /// <summary>Only changes at or after this time; null for everything kept.</summary>
    public DateTime? Since { get; init; }

    /// <summary>Only these kinds; null or empty for all.</summary>
    public IReadOnlyList<NexusActivityKind>? Kinds { get; init; }

    /// <summary>Part of the path (or the old path), any case.</summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>Only changes inside this folder or drive (path or old path); empty for everywhere.</summary>
    public string Under { get; init; } = string.Empty;

    /// <summary>Hide Windows, program, app-data and temporary-file churn.</summary>
    public bool MyFilesOnly { get; init; } = true;

    public bool IncludeFolders { get; init; }

    public int Limit { get; init; } = 500;
}

/// <param name="Total">Matching changes before the limit.</param>
/// <param name="Oldest">The oldest change still kept, or null when none are.</param>
/// <param name="Live">Live updates are running in this process (otherwise the saved activity was read).</param>
public sealed record NexusActivityReport(IReadOnlyList<NexusActivity> Events, int Total, DateTime? Oldest, bool Live)
{
    public static NexusActivityReport Empty { get; } = new(Array.Empty<NexusActivity>(), 0, null, false);
}

/// <summary>A file or folder to check against a query with <see cref="INexusIndexerService.MatchAsync"/>.</summary>
/// <param name="Modified">When it last changed (local time), or null when unknown.</param>
public sealed record NexusMatchItem(string Path, bool IsFolder, long Size, DateTime? Modified);

/// <summary>Search results; <see cref="Total"/> counts every match, <see cref="Results"/> the best ones.</summary>
public sealed record NexusSearchResult(long Total, long Milliseconds, IReadOnlyList<NexusFileEntry> Results);

/// <summary>A file or folder found by the search engine.</summary>
public sealed class NexusFileEntry
{
    public string Path { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Folder { get; init; } = string.Empty;

    public bool IsDirectory { get; init; }

    public long Size { get; init; }

    public DateTime? Modified { get; init; }

    /// <summary>Gets a value indicating whether the item was deleted or moved after the index was built.</summary>
    public bool Missing { get; init; }

    /// <summary>Gets the engine's order key (lower first; the same scale for the main index and drive catalogs), or
    /// null from an older engine.</summary>
    public ulong? Rank { get; init; }

    /// <summary>Gets the drive catalog this hit came from (plan Z7), or null for the main index.</summary>
    public DriveCatalogSource? Catalog { get; init; }

    /// <summary>Gets a value indicating whether the item is on a catalogued drive that is not connected now.</summary>
    public bool NotConnected => Catalog is { Connected: false };

    public string? Extension
    {
        get
        {
            if (IsDirectory)
            {
                return null;
            }

            var dot = Name.LastIndexOf('.');
            return dot > 0 && dot < Name.Length - 1 ? Name[(dot + 1)..].ToLowerInvariant() : null;
        }
    }
}
