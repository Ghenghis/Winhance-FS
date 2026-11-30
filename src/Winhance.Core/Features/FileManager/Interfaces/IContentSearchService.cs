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
    Image,
}

/// <summary>A file whose contents match.</summary>
/// <param name="Snippet">Text around the first match, on one line.</param>
/// <param name="Note">How the file was read ("read with OCR") or why it has no text.</param>
public sealed record ContentHit(string Path, string Name, long Size, DateTime Modified, ContentKind Kind, double Score, string Snippet, string? Note)
{
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;
}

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
    string? Error);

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

    /// <param name="checkOcr">Also ask Windows whether OCR can run and in which languages (slower).</param>
    Task<ContentIndexStatus> GetStatusAsync(bool checkOcr = false, CancellationToken ct = default);

    /// <summary>Builds or updates the index of <paramref name="folders"/>; unchanged files are not read again.</summary>
    Task<ContentBuildResult> BuildAsync(IReadOnlyList<string> folders, bool ocr, IProgress<ContentBuildProgress>? progress = null, CancellationToken ct = default);

    Task<ContentSearchResult> SearchAsync(ContentSearchQuery query, CancellationToken ct = default);
}
