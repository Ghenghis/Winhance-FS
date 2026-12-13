using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// Offline drive catalogs (plan Z7, H5): a USB disk, SD card or external drive is catalogued by itself when it is
/// plugged in, and its files stay searchable after it is unplugged. Each drive has its own catalog file, keyed by
/// its volume serial number; the main search index is never changed. Background work is silent.
/// </summary>
public interface IDriveCatalogService
{
    /// <summary>Gets a value indicating whether the engine (nexus_core.dll) is there.</summary>
    bool IsAvailable { get; }

    /// <summary>Gets the folder holding the catalog files.</summary>
    string CatalogFolder { get; }

    /// <summary>Gets the catalogued drives as last read, most recently seen first.</summary>
    IReadOnlyList<DriveCatalog> Catalogs { get; }

    /// <summary>Raised when a catalog is built, refreshed or forgotten, or a catalogued drive comes or goes. May come
    /// from any thread.</summary>
    event EventHandler? CatalogsChanged;

    /// <summary>Reads the catalog list again (with which drives are connected now).</summary>
    Task<IReadOnlyList<DriveCatalog>> RefreshListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds the catalog hits for <paramref name="query"/> to <paramref name="main"/> (results of the main index for the
    /// same query and order), merged by rank and cut to <paramref name="limit"/>. Hits on drives that are not connected
    /// are marked <see cref="NexusFileEntry.NotConnected"/>; hits on connected drives carry their current path.
    /// Drives that are in the main index are left out.
    /// </summary>
    Task<NexusSearchResult> AddCatalogHitsAsync(NexusSearchResult main, string query, int limit, NexusSort sort, CancellationToken cancellationToken = default);

    /// <summary>Removes a drive's catalog (Winhance's own files; nothing on the drive changes).</summary>
    Task<bool> ForgetAsync(string serial, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plan H8: imports an exported catalog file (<c>.wfscatalog</c>, from this PC or another) into the catalog
    /// folder, so search finds its files with the catalogued drives. A catalog with the same serial is replaced; the
    /// file itself is only read. Throws <see cref="InvalidOperationException"/> when it is not a catalog or is damaged.
    /// </summary>
    Task<DriveCatalog> ImportAsync(string file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plan H8: searches an exported catalog file read-only (nothing is imported or written), with the name search's
    /// query rules. Hits are marked as on its drive, not connected. An empty query sorted by relevance only reads the
    /// catalog's description. Throws <see cref="InvalidOperationException"/> when it is not a catalog or is damaged.
    /// </summary>
    Task<(DriveCatalog Catalog, NexusSearchResult Result)> SearchExportedAsync(string file, string query, int limit, NexusSort sort, CancellationToken cancellationToken = default);
}

/// <summary>One catalogued drive.</summary>
/// <param name="Serial">Volume serial number, e.g. <c>1A2B-3C4D</c>.</param>
/// <param name="Root">Where the drive was when it was catalogued, e.g. <c>E:\</c>.</param>
/// <param name="Method">"mft" (drive table) or "scan" (folder walk).</param>
public sealed record DriveCatalog(
    string Serial,
    string Label,
    string Root,
    string FileSystem,
    long TotalBytes,
    long FreeBytes,
    long Files,
    long Folders,
    DateTime BuiltUtc,
    DateTime LastSeenUtc,
    string Method)
{
    /// <summary>Gets where the drive is connected now (e.g. <c>F:\</c>), or null when it is not connected.</summary>
    public string? ConnectedAt { get; init; }

    /// <summary>Gets a value indicating whether the drive is being catalogued now.</summary>
    public bool IsBuilding { get; init; }

    public bool IsConnected => ConnectedAt != null;
}

/// <summary>Where a search hit from a drive catalog comes from.</summary>
/// <param name="Connected">The drive is connected now (the hit's path is its current path).</param>
public sealed record DriveCatalogSource(string Serial, string Label, DateTime LastSeenUtc, bool Connected)
{
    /// <summary>Gets the root the catalog's paths start with (where the drive was when it was catalogued).</summary>
    public string CatalogRoot { get; init; } = string.Empty;
}

/// <summary>A removable or external volume that is connected now.</summary>
public sealed record RemovableVolume(string Root, string Serial, string Label, string FileSystem, long TotalBytes, long FreeBytes);

/// <summary>Which removable and external volumes are connected (the system, or a fake in tests).</summary>
public interface IRemovableVolumeSource
{
    /// <summary>A cheap value that changes when a volume may have come or gone (no disk is spun up for it).</summary>
    string Fingerprint();

    /// <summary>USB disks, SD cards and external drives connected now; never the system drive.</summary>
    IReadOnlyList<RemovableVolume> GetVolumes();
}
