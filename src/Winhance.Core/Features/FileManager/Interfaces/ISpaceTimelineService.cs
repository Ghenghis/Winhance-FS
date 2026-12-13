using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>How the space of each kind of file changed in one week (plan H7).</summary>
/// <param name="StartUtc">The reading the week is measured from.</param>
/// <param name="EndUtc">The last reading of the week.</param>
/// <param name="Kinds">Change per kind ("video", "documents", ...): bytes and files, largest change first; kinds
/// that did not change are left out.</param>
public sealed record TimelineWeek(DateTime StartUtc, DateTime EndUtc, IReadOnlyList<NexusKindTotal> Kinds)
{
    /// <summary>Gets the change of all kinds together, in bytes.</summary>
    public long Total
    {
        get
        {
            long sum = 0;
            foreach (var k in Kinds)
            {
                sum += k.Size;
            }

            return sum;
        }
    }
}

/// <summary>A folder that grew in the period and the files that made it grow, largest first.</summary>
/// <param name="FilesFromActivity">The files come from the Activity log (exact growth); otherwise they are the
/// largest files changed in the period, from the index.</param>
public sealed record TimelineFolder(string Folder, long Grown, long SizeNow, IReadOnlyList<GrownFile> Files, bool FilesFromActivity);

/// <summary>Where space went (plan H7): per week and per kind, and the folders that grew.</summary>
/// <param name="FromUtc">The reading the period is measured from, null when there is no earlier reading.</param>
/// <param name="ToUtc">The latest reading.</param>
/// <param name="Snapshots">How many readings are kept.</param>
/// <param name="Note">Why there is little or nothing to show, or null.</param>
public sealed record SpaceTimeline(
    TimeSpan Period,
    DateTime? FromUtc,
    DateTime? ToUtc,
    IReadOnlyList<TimelineWeek> Weeks,
    IReadOnlyList<TimelineFolder> Folders,
    int Snapshots,
    string? Note);

/// <summary>
/// Space timeline (plan H7): keeps a small reading of the index per day (kinds per drive, the largest folders and the
/// user's own folders; thinned to one a week after two weeks, a year kept), and tells from them and the Activity log
/// where space went: "Downloads grew 40 GB this month", with the files.
/// </summary>
public interface ISpaceTimelineService
{
    /// <summary>Takes a reading from the loaded index when the last one is older than <paramref name="every"/>.
    /// Returns false when the index is not loaded or no reading was due.</summary>
    Task<bool> RecordAsync(TimeSpan every, CancellationToken cancellationToken = default);

    /// <summary>Where space went in the last <paramref name="period"/> (takes a reading first when the last is over
    /// an hour old and the index is loaded).</summary>
    Task<SpaceTimeline> ReadAsync(TimeSpan period, CancellationToken cancellationToken = default);
}
