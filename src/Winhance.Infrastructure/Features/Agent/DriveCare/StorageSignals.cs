using System;
using System.Collections.Generic;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>What an entry of the System event log says about a disk.</summary>
public enum StorageSignal
{
    /// <summary>A read or write failed, or the file system lost data.</summary>
    Error,

    /// <summary>A read or write was tried again, or a page could not be read at once.</summary>
    Retry,

    /// <summary>The controller reset the disk.</summary>
    Reset,

    /// <summary>The disk itself expects to fail.</summary>
    Predicted,

    /// <summary>The disk was unplugged without being ejected.</summary>
    Removed,
}

/// <param name="Device">The disk or controller port it names, e.g. <c>\Device\Harddisk1\DR2</c> or <c>\Device\RaidPort3</c>.</param>
/// <param name="Volume">The volume it names: <c>\Device\HarddiskVolume7</c>, <c>\\?\Volume{...}</c>, or only a letter.</param>
public sealed record StorageEvent(DateTime TimeUtc, StorageSignal Signal, string? Device, string? Volume);

/// <param name="Device">Its name in Windows since it was connected (<c>\Device\Harddisk1\DR2</c>): the DR number is given
/// anew each time a disk is connected.</param>
/// <param name="ArrivedUtc">When it was connected.</param>
/// <param name="Port">The controller port it is on, e.g. <c>\Device\RaidPort3</c>.</param>
public sealed record AttachedDisk(int Number, string Device, DateTime ArrivedUtc, string? Port);

/// <summary>What Windows knows about its disks and what it logged about them (the system, or a fake in tests). Read-only.</summary>
public interface IStorageSignalSource
{
    IReadOnlyList<AttachedDisk> Disks();

    /// <summary>Newest first; null when the log cannot be read.</summary>
    IReadOnlyList<StorageEvent>? Events(DateTime sinceUtc);

    /// <summary>The device name of the volume at a root, e.g. <c>\Device\HarddiskVolume7</c>.</summary>
    string? DeviceOf(string root);
}
