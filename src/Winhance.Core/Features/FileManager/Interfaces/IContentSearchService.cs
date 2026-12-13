using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>Kinds of file whose contents are indexed.</summary>
public enum ContentKind
{
    Text,
    Html,
    Rtf,
    Office,
    Pdf,

    /// <summary>Pictures: the text in them (OCR) and their details (camera, date taken, title).</summary>
    Image,

    /// <summary>Mail saved as .eml or Outlook .msg.</summary>
    Mail,

    /// <summary>Zip archives: the names of the files inside.</summary>
    Archive,

    /// <summary>Music and videos: their tags (title, artist, album).</summary>
    Media,
}

/// <summary>A file whose contents match.</summary>
/// <param name="Snippet">Text around the first match, on one line.</param>
/// <param name="Note">How the file was read ("read with OCR") or why it has no text.</param>
public sealed record ContentHit(string Path, string Name, long Size, DateTime Modified, ContentKind Kind, double Score, string Snippet, string? Note)
{
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    /// <summary>The PDF page the snippet is on (1 is the first), when known.</summary>
    public int? Page { get; init; }
}

/// <summary>One place a file matched: the text around it and its PDF page (2.0, plan C6).</summary>
public sealed record ContentPlace(string Text, int? Page);

/// <summary>Why a file matched: the places its words appear (in reading order) and how many matches there are.</summary>
public sealed record ContentPreview(IReadOnlyList<ContentPlace> Places, int Matches);

/// <summary>What to look for. Words must all appear (in the file or its name); "quoted words" must appear in that
/// order; a word of 3+ letters also finds longer words that start with it.</summary>
public sealed record ContentSearchQuery(string Text)
{
    /// <summary>Only these kinds; null or empty for all.</summary>
    public IReadOnlyList<ContentKind>? Kinds { get; init; }

    /// <summary>Only files below this folder.</summary>
    public string? Folder { get; init; }

    public int Limit { get; init; } = 100;

    /// <summary>
    /// For search-as-you-type: a newer request with this flag replaces this one if it is still waiting for the
    /// search before it (it then ends with <see cref="OperationCanceledException"/>). Other requests wait their turn.
    /// </summary>
    public bool ReplacesPending { get; init; }
}

public sealed record ContentSearchResult(IReadOnlyList<ContentHit> Hits, int Total, IReadOnlyList<string> Words, bool HasIndex, string? Error)
{
    /// <summary>The search engine (nexus_core.dll) is missing or out of date; <see cref="Error"/> says which.</summary>
    public bool EngineUnavailable { get; init; }

    public static ContentSearchResult Failed(string error, bool hasIndex = true) =>
        new(Array.Empty<ContentHit>(), 0, Array.Empty<string>(), hasIndex, error);
}

/// <summary>What the content index holds.</summary>
public sealed record ContentIndexStatus(
    bool Exists,
    IReadOnlyList<string> Folders,
    int Files,
    DateTime? Built,
    bool Ocr,
    int ReadWithOcr,
    int Unreadable,
    long Bytes,
    bool? OcrAvailable,
    IReadOnlyList<string> OcrLanguages,
    string? Error)
{
    /// <summary>Gets the OCR language used when none is picked: the user's first Windows language that has OCR
    /// (asked with <c>checkOcr</c>; null when OCR cannot run).</summary>
    public string? OcrDefaultLanguage { get; init; }

    /// <summary>Gets the OCR engine that reads pictures and scans (asked with <c>checkOcr</c>).</summary>
    public string? OcrEngine { get; init; }

    /// <summary>Gets why Windows' newer AI text recognition is not used (plan D1; null when it is, or not asked).</summary>
    public string? OcrEngineNote { get; init; }

    public static ContentIndexStatus None(string? error = null) =>
        new(false, Array.Empty<string>(), 0, null, true, 0, 0, 0, null, Array.Empty<string>(), error);
}

/// <param name="Phase">0 = finding files, 1 = reading them, 2 = saving.</param>
public sealed record ContentBuildProgress(int Phase, long Total, long Done);

public sealed record ContentBuildResult(
    bool Ok,
    bool Cancelled,
    long Files,
    long Read,
    long Reused,
    long Removed,
    long Failed,
    long OnlineOnly,
    long OcrRead,
    double Seconds,
    IReadOnlyList<string> Problems,
    string? Error)
{
    /// <summary>Gets the files left out because they are larger than what is read for their kind (32 MB of text,
    /// 200 MB for Office files and PDFs, 60 MB for pictures).</summary>
    public long TooLarge { get; init; }

    /// <summary>Gets how many of <see cref="Failed"/> are pictures and scans not read because Windows has no OCR
    /// language for the user; they are read at a later build once one is added.</summary>
    public long NoOcrLanguage { get; init; }

    /// <summary>Gets the unchanged files of an index made by an earlier version that were given their word positions
    /// (read again, or for PDFs and pictures taken from their stored text), so exact phrases are checked in the index.
    /// Those read again are counted in <see cref="Read"/> too.</summary>
    public long Upgraded { get; init; }
}

/// <summary>What the content index self-check found (plan B8, Z4).</summary>
/// <param name="State">fine, missing, damaged, unreadable (another version, no access), building, or unchecked.</param>
/// <param name="Folders">For a damaged index: the folders it was built from, when they can still be read.</param>
/// <param name="Ocr">For a damaged index: whether it was built with OCR.</param>
/// <param name="TempBytesRemoved">Size of a half-written file from a save that never finished, now removed.</param>
/// <param name="MovedTo">Where a damaged index was moved (<c>content-index.bin.damaged</c>).</param>
/// <param name="Error">What was wrong with the file, or why the check could not run.</param>
public sealed record ContentIndexCheck(
    string State,
    IReadOnlyList<string> Folders,
    bool Ocr,
    long TempBytesRemoved,
    string? MovedTo,
    string? Error)
{
    public static ContentIndexCheck Unchecked { get; } = new("unchecked", Array.Empty<string>(), true, 0, null, null);

    /// <summary>Gets, for a fine index made by an earlier version, what its next update adds (word positions for
    /// exact phrases); null when it is current.</summary>
    public string? Upgrade { get; init; }

    public bool IsDamaged => State == "damaged";
}

/// <summary>
/// Search inside files: a word index of folders the user chooses (documents, notes, code, Office files, PDFs and,
/// with Windows' on-device OCR, pictures and scans). Read-only: files are only read, online-only cloud files are
/// never downloaded, and nothing leaves the computer.
/// </summary>
public interface IContentSearchService
{
    /// <summary>Where the index is saved (%LOCALAPPDATA%\Winhance-FS\content-index.bin by default).</summary>
    string IndexFilePath { get; }

    bool IsBuilding { get; }

    /// <summary>
    /// Gets the OCR language picked for pictures and scans (a tag from <see cref="ContentIndexStatus.OcrLanguages"/>
    /// such as "de-DE"), or null for Windows' default (the user's languages). Every build uses it.
    /// </summary>
    string? OcrLanguage => null;

    /// <summary>Gets the folders of the last successful build, kept beside the index (plan D14: settings export and
    /// import carry them, so a new PC knows what to index before it has an index).</summary>
    IReadOnlyList<string> SavedFolders => Array.Empty<string>();

    /// <summary>
    /// Picks the OCR language for later builds (null for Windows' default) and saves it beside the index. Pictures and
    /// scans read in another language are read again at the next build; a language no longer installed falls back
    /// to Windows' default.
    /// </summary>
    void SetOcrLanguage(string? language)
    {
    }

    /// <param name="checkOcr">Also ask Windows whether OCR can run and in which languages (slower).</param>
    Task<ContentIndexStatus> GetStatusAsync(bool checkOcr = false, CancellationToken ct = default);

    /// <summary>Builds or updates the index of <paramref name="folders"/>; unchanged files are not read again.</summary>
    Task<ContentBuildResult> BuildAsync(IReadOnlyList<string> folders, bool ocr, IProgress<ContentBuildProgress>? progress = null, CancellationToken ct = default);

    Task<ContentSearchResult> SearchAsync(ContentSearchQuery query, CancellationToken ct = default);

    /// <summary>
    /// The self-check: removes a file left by a save that never finished and reads the index. With
    /// <paramref name="setAside"/>, a damaged index is moved to <c>.damaged</c> (the app does this; readers such
    /// as the MCP server only look).
    /// </summary>
    Task<ContentIndexCheck> CheckIndexAsync(bool setAside, CancellationToken ct = default) =>
        Task.FromResult(ContentIndexCheck.Unchecked);

    /// <summary>
    /// Why <paramref name="path"/> matched <paramref name="query"/>: up to <paramref name="max"/> places where its
    /// words appear, each with its PDF page. Null when the file is not in the index or cannot be read now.
    /// </summary>
    Task<ContentPreview?> PreviewAsync(string path, string query, int max = 5, CancellationToken ct = default) =>
        Task.FromResult<ContentPreview?>(null);
}
