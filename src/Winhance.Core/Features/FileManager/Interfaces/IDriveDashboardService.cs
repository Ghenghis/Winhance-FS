using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>One drive on the all-drives dashboard (plan H4).</summary>
/// <param name="Root">The drive, for example <c>D:\</c>.</param>
/// <param name="Label">The volume name, empty when it has none.</param>
/// <param name="Removable">A USB stick, SD card or other removable drive.</param>
/// <param name="Grown">Bytes the used space grew since <paramref name="SinceUtc"/> (negative: it shrank); null when
/// there is no earlier reading yet.</param>
/// <param name="SinceUtc">The reading the growth is measured from (about a week ago when there is one).</param>
public sealed record DriveUse(
    string Root,
    string Label,
    bool Removable,
    long Total,
    long Free,
    long? Grown,
    DateTime? SinceUtc)
{
    public long Used => Math.Max(0, Total - Free);

    /// <summary>Gets the share of the drive in use, 0 to 1.</summary>
    public double UsedShare => Total > 0 ? Math.Clamp((double)Used / Total, 0, 1) : 0;
}

/// <summary>
/// Every fixed and removable drive side by side, fullest first, with how much its used space grew since last week
/// (plan H4). Sizes come from Windows (no index needed); a small weekly history of used space per drive is kept so
/// the growth can be shown.
/// </summary>
public interface IDriveDashboardService
{
    /// <summary>Reads every ready fixed and removable drive, notes today's reading and returns them fullest first.</summary>
    Task<IReadOnlyList<DriveUse>> ReadAsync(CancellationToken cancellationToken = default);
}
