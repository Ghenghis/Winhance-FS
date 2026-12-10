using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>Where Downloads tidy is (plan Z9, D9).</summary>
public enum DownloadsTidyState
{
    /// <summary>Does nothing (the default).</summary>
    Off,

    /// <summary>The one-day dry run: notes what it would move and moves nothing.</summary>
    Trial,

    /// <summary>The dry run is over; nothing moves until the user accepts the report (or cancels).</summary>
    TrialReady,

    /// <summary>Accepted: new downloads are sorted into folders by kind.</summary>
    On,
}

/// <summary>A file the dry run would have moved.</summary>
/// <param name="SourcePath">Where the file is (in Downloads).</param>
/// <param name="DestinationPath">Where it would go (numbered when the name is taken).</param>
/// <param name="Folder">The kind folder ("Documents").</param>
/// <param name="Size">Bytes.</param>
/// <param name="SeenUtc">When it was noted.</param>
public sealed record DownloadsTidyPlanned(string SourcePath, string DestinationPath, string Folder, long Size, DateTime SeenUtc)
{
    /// <summary>The file's last-write time when it was noted (null in reports saved before 2.1.0 was released).</summary>
    public DateTime? LastWriteUtc { get; init; }
}

/// <summary>A file Downloads tidy moved; <see cref="UndoneUtc"/> is set once it was moved back.</summary>
/// <param name="Id">Identifies the move for undo.</param>
/// <param name="SourcePath">Where the file was.</param>
/// <param name="DestinationPath">Where it was moved.</param>
/// <param name="Folder">The kind folder ("Documents").</param>
/// <param name="Size">Bytes.</param>
/// <param name="MovedUtc">When it was moved.</param>
public sealed record DownloadsTidyMove(string Id, string SourcePath, string DestinationPath, string Folder, long Size, DateTime MovedUtc)
{
    /// <summary>When the move was undone, or null.</summary>
    public DateTime? UndoneUtc { get; init; }
}

/// <summary>What an undo did: files moved back and, per file that stayed, why.</summary>
public sealed record DownloadsTidyUndoResult(int Restored, IReadOnlyList<string> Problems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>
/// Downloads tidy (plan Z9, D9): new downloads are sorted into folders by kind (Pictures, Documents, ...) inside
/// Downloads, with undo. Off until the user has seen a one-day dry run and accepted it. Only files that arrived after
/// it was turned on and have finished downloading are touched; never subfolders, never a file that was there
/// before. A clash gets a numbered name, never an overwrite. Every move is logged and can be undone.
/// </summary>
public interface IDownloadsTidyService
{
    /// <summary>Raised when the state, the dry-run report or the move log changes. May come from any thread.</summary>
    event EventHandler? Changed;

    DownloadsTidyState State { get; }

    /// <summary>The Downloads folder that is watched.</summary>
    string Folder { get; }

    /// <summary>When the dry run ends (or ended), or null when there was none.</summary>
    DateTime? TrialEndsUtc { get; }

    /// <summary>What the dry run would have moved, oldest first.</summary>
    IReadOnlyList<DownloadsTidyPlanned> TrialReport { get; }

    /// <summary>The move log, newest first.</summary>
    IReadOnlyList<DownloadsTidyMove> Moves { get; }

    /// <summary>Turns it on in dry-run mode for a day. Files already in Downloads are left alone for good.</summary>
    Task StartTrialAsync(CancellationToken cancellationToken = default);

    /// <summary>Accepts the dry-run report (only once the dry run is over): the files in it that are still in
    /// Downloads are sorted now, and new downloads from then on.</summary>
    Task<bool> AcceptAsync(CancellationToken cancellationToken = default);

    /// <summary>Turns it off (cancels a dry run). The move log and its undo stay. Throws <see cref="System.IO.IOException"/>
    /// when "off" could not be saved: it is off for now and the save is tried again.</summary>
    Task TurnOffAsync(CancellationToken cancellationToken = default);

    /// <summary>Moves one file back to where it was (never over a file of that name).</summary>
    Task<DownloadsTidyUndoResult> UndoAsync(string moveId, CancellationToken cancellationToken = default);

    /// <summary>Moves every file in the log back, newest first.</summary>
    Task<DownloadsTidyUndoResult> UndoAllAsync(CancellationToken cancellationToken = default);
}
