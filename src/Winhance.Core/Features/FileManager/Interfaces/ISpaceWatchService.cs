using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>Where a drive's free space is heading.</summary>
public enum SpaceTrendState
{
    /// <summary>Not enough history yet for a forecast (it needs about a day).</summary>
    Learning,

    /// <summary>Free space holds (or changes too slowly to matter within a year).</summary>
    Steady,

    /// <summary>The drive is filling; <see cref="DriveTrend.DaysToFull"/> says when it runs out.</summary>
    Filling,

    /// <summary>Free space is growing.</summary>
    Freeing,
}

/// <summary>One fixed drive: its space now and where it is heading.</summary>
/// <param name="Root">The drive, for example <c>C:\</c>.</param>
/// <param name="BytesPerDay">How fast the used space grows (negative: it shrinks), per calendar day, single big
/// copies and deletes left out.</param>
/// <param name="DaysToFull">Days until free space falls to <see cref="Floor"/> at that rate; null unless filling.</param>
/// <param name="Floor">"Full": 1 GB or 2 % of the drive, whichever is larger.</param>
/// <param name="History">How much history the forecast rests on.</param>
public sealed record DriveTrend(
    string Root,
    long Total,
    long Free,
    double BytesPerDay,
    double? DaysToFull,
    SpaceTrendState State,
    long Floor,
    TimeSpan History);

/// <summary>A file that grew (or appeared) in the period looked at.</summary>
/// <param name="Grown">Bytes added in the period (the whole size for a new file).</param>
/// <param name="Size">The file's size now.</param>
/// <param name="IsNew">The file appeared in the period.</param>
public sealed record GrownFile(string Path, long Grown, long Size, bool IsNew)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>A folder that grew fast and the files that made it grow, largest first.</summary>
public sealed record FolderGrowth(string Folder, long Grown, IReadOnlyList<GrownFile> Files);

/// <summary>What the space watch found at its last check.</summary>
/// <param name="ActivityAvailable">The Activity log (live NTFS index) could be read; without it there is no
/// "grew fast" list.</param>
/// <param name="Checked">When the last check ran (UTC), null before the first.</param>
public sealed record SpaceWatchReport(
    IReadOnlyList<DriveTrend> Drives,
    IReadOnlyList<FolderGrowth> GrewFast,
    bool ActivityAvailable,
    DateTime? Checked)
{
    public static SpaceWatchReport Empty { get; } = new(Array.Empty<DriveTrend>(), Array.Empty<FolderGrowth>(), false, null);
}

/// <summary>
/// Space watch (2.1, plan Z5, H11, H7): samples the free space of every fixed drive while the app runs, forecasts
/// when a drive will be full, and finds folders that grew fast from the Activity log. Silent; at most one notice a
/// day per drive and per folder.
/// </summary>
public interface ISpaceWatchService
{
    /// <summary>The result of the last check (<see cref="SpaceWatchReport.Empty"/> before the first).</summary>
    SpaceWatchReport Current { get; }

    /// <summary>Raised after each check, on a worker thread.</summary>
    event EventHandler? Changed;

    /// <summary>Samples the drives, reads the Activity log, updates <see cref="Current"/> and posts notices that are due.</summary>
    Task<SpaceWatchReport> CheckNowAsync(CancellationToken cancellationToken = default);
}
