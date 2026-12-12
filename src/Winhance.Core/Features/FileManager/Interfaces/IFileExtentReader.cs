using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>One run of a file's clusters on the volume.</summary>
/// <param name="Vcn">Where the run starts in the file, in clusters.</param>
/// <param name="Lcn">Where it lies on the volume, in clusters; -1 for a hole (sparse or compressed space).</param>
/// <param name="Clusters">How long the run is.</param>
public sealed record FileExtent(long Vcn, long Lcn, long Clusters);

/// <summary>Where a file's pieces lie on its volume (plan H12, read-only).</summary>
/// <param name="ClusterSize">Bytes per cluster.</param>
/// <param name="VolumeClusters">How many clusters the volume has.</param>
/// <param name="Extents">The runs as Windows lists them.</param>
/// <param name="Pieces">How many separate places the file lies in (runs that follow each other on the volume are one
/// piece; holes are not counted). 0 for a file kept inside the file table (too small for clusters) or empty.</param>
/// <param name="IsSsd">True on a drive without seek time (SSD), false on a hard disk, null when unknown.</param>
/// <param name="Note">Why there are no pieces, or null.</param>
public sealed record FileExtentMap(
    string Path,
    long FileSize,
    long ClusterSize,
    long VolumeClusters,
    string FileSystem,
    bool? IsSsd,
    IReadOnlyList<FileExtent> Extents,
    int Pieces,
    string? Note);

/// <summary>Reads where a file's pieces lie on the volume (<c>FSCTL_GET_RETRIEVAL_POINTERS</c>); changes nothing.</summary>
public interface IFileExtentReader
{
    /// <summary>Reads the map of <paramref name="path"/>. Throws <see cref="System.IO.IOException"/> (or
    /// <see cref="System.UnauthorizedAccessException"/>) when the file cannot be opened or read.</summary>
    Task<FileExtentMap> ReadAsync(string path, CancellationToken cancellationToken = default);
}
