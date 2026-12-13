using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>A file of the search-by-meaning model: its name, size in bytes and pinned SHA-256 (lower-case hex).</summary>
public sealed record SemanticModelFile(string Name, long Size, string Sha256);

/// <summary>
/// The search-by-meaning model (plan D11): everything the user is told before it is downloaded, and the pinned
/// files that are checked after.
/// </summary>
/// <param name="Name">Its short name, also the folder it is kept in ("all-MiniLM-L6-v2").</param>
/// <param name="Publisher">Who made it ("sentence-transformers").</param>
/// <param name="Licence">Its licence ("Apache-2.0").</param>
/// <param name="Source">Its page ("https://huggingface.co/sentence-transformers/all-MiniLM-L6-v2").</param>
/// <param name="Revision">The pinned revision (a commit) its files are downloaded from.</param>
public sealed record SemanticModelInfo(string Name, string Publisher, string Licence, string Source, string Revision, IReadOnlyList<SemanticModelFile> Files)
{
    /// <summary>Gets the size of all its files in bytes.</summary>
    public long Size => Files.Sum(f => f.Size);

    /// <summary>Gets the address a file is downloaded from (the pinned revision, never "latest").</summary>
    public string FileUrl(SemanticModelFile file) => $"{Source.TrimEnd('/')}/resolve/{Revision}/{file.Name}";
}

/// <param name="Done">Bytes downloaded so far (all files).</param>
/// <param name="Total">Bytes of all files.</param>
/// <param name="File">The file being downloaded.</param>
public sealed record SemanticDownloadProgress(long Done, long Total, string File);

public sealed record SemanticDownloadResult(bool Ok, bool Cancelled, string? Error);

/// <summary>What search by meaning has now.</summary>
/// <param name="Files">Files that have vectors.</param>
/// <param name="IndexFiles">Files in the inside-files index (all of them get vectors when it is on).</param>
/// <param name="Bytes">Size of the vectors file.</param>
public sealed record SemanticStatus(bool ModelInstalled, bool Enabled, int Files, int IndexFiles, long Bytes, DateTime? Built, bool Updating, string? Error);

/// <summary>An update of the vectors.</summary>
/// <param name="Left">Files left for the next update (it was paused or stopped).</param>
public sealed record SemanticUpdateResult(bool Ok, bool Cancelled, long Files, long Embedded, long Reused, long Removed, long Left, double Seconds, string? Error);

/// <summary>
/// Search by meaning (plan D11): "rental contract" finds a file that says "tenancy agreement". Optional and off by
/// default. It needs a small model (all-MiniLM-L6-v2, Apache-2.0) that is downloaded only when the user clicks
/// and agrees, checked against pinned SHA-256 hashes, kept under %LOCALAPPDATA%\Winhance\models and removable. The
/// model runs on this PC: the files of the inside-files index get vectors in the background (pausable from the
/// status strip), and a query is matched against them. Nothing is ever downloaded at start or by itself.
/// </summary>
public interface ISemanticSearchService
{
    /// <summary>Gets the model, its source, size and licence.</summary>
    SemanticModelInfo Model { get; }

    /// <summary>Gets where the model's files are kept (%LOCALAPPDATA%\Winhance\models\all-MiniLM-L6-v2).</summary>
    string ModelFolder { get; }

    /// <summary>Gets whether the model's files are on this PC (sizes as pinned; hashes are checked when downloaded).</summary>
    bool IsModelInstalled { get; }

    /// <summary>Gets whether search by meaning is on (off by default; saved beside the inside-files index).</summary>
    bool IsEnabled { get; }

    /// <summary>Gets whether the vectors are being updated now.</summary>
    bool IsUpdating { get; }

    /// <summary>Raised when the model, the switch or an update changes. May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>Turns search by meaning on or off; on (with the model present) brings the vectors up to date.</summary>
    void SetEnabled(bool on);

    /// <summary>
    /// Downloads the model's files from its pinned revision, checks each against its size and SHA-256 and only then
    /// keeps it. Call it only after the user agreed. A file that does not match is deleted.
    /// </summary>
    Task<SemanticDownloadResult> DownloadModelAsync(IProgress<SemanticDownloadProgress>? progress = null, CancellationToken ct = default);

    /// <summary>Turns search by meaning off and deletes the model and the vectors.</summary>
    Task RemoveModelAsync();

    Task<SemanticStatus> GetStatusAsync(CancellationToken ct = default);

    /// <summary>Brings the vectors up to date with the inside-files index now (unchanged files keep theirs).</summary>
    Task<SemanticUpdateResult> UpdateAsync(IProgress<ContentBuildProgress>? progress = null, CancellationToken ct = default);

    /// <summary>
    /// Brings the vectors up to date in the background (shown in the status strip, pausable), when search by meaning
    /// is on and the model is present; otherwise does nothing. Called after the inside-files index changed.
    /// </summary>
    void RequestUpdate();

    /// <summary>Files whose meaning is close to <see cref="ContentSearchQuery.Text"/>, best first; the score is the
    /// cosine (0 to 1). Empty when search by meaning is off or the model is missing.</summary>
    Task<ContentSearchResult> SearchAsync(ContentSearchQuery query, CancellationToken ct = default);
}
