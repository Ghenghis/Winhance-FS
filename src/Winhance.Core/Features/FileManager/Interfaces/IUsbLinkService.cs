using System.Collections.Generic;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>The USB speed classes a link can run at. "Plus" does not tell 10 from 20 Gbps.</summary>
public enum UsbSpeedClass
{
    Unknown,
    LowSpeed,
    FullSpeed,
    HighSpeed,
    SuperSpeed,
    SuperSpeedPlus,
}

/// <summary>One hub between the PC and a disk.</summary>
/// <param name="Id">Opaque id of the hub.</param>
/// <param name="Port">The port the next device is on; 0 when unknown.</param>
/// <param name="IsRoot">Whether it is the PC's own hub (a socket on the PC).</param>
public sealed record UsbHubStep(string Id, string Name, int Port, bool IsRoot);

/// <summary>What Windows reports about a disk's USB connection, as read.</summary>
/// <param name="IsUsb">False when the disk is not on USB.</param>
public sealed record UsbLinkReading(bool IsUsb)
{
    public string Controller { get; init; } = string.Empty;

    /// <summary>Gets the hubs from the PC to the disk.</summary>
    public IReadOnlyList<UsbHubStep> Hubs { get; init; } = new List<UsbHubStep>();

    /// <summary>Gets the older speed field: 0 low, 1 full, 2 high, 3 super; null when it could not be read.</summary>
    public int? Speed { get; init; }

    /// <summary>Gets the newer flags: 1 runs at SuperSpeed or more, 2 can, 4 runs at SuperSpeedPlus or more, 8 can;
    /// null when they could not be read.</summary>
    public int? Flags { get; init; }
}

/// <summary>Reads a disk's USB connection (the system, or a fake in tests). Read-only.</summary>
public interface IUsbLinkSource
{
    UsbLinkReading Read(int diskNumber);
}

/// <summary>A disk's USB connection, explained.</summary>
/// <param name="Bottleneck">"none", "slower_path" (the enclosure can do more than the link runs at), "enclosure" (it runs
/// at the enclosure's own limit), "not_usb" or "unknown".</param>
/// <param name="Recommendation">One thing to try, or why there is nothing to do.</param>
/// <param name="SharedWith">Names of other connected drives behind one of the same external hubs.</param>
public sealed record UsbDiagnosis(
    string Controller,
    IReadOnlyList<UsbHubStep> Hubs,
    UsbSpeedClass Negotiated,
    UsbSpeedClass Advertised,
    string Bottleneck,
    string Recommendation,
    IReadOnlyList<string> SharedWith);

/// <summary>Explains why an external drive may be slow (agent contract WF-08), from what Windows already knows: nothing is
/// written, reset or speed-tested.</summary>
public interface IUsbLinkService
{
    /// <summary>The connection of a known volume; null when it is not connected or its disk is not known.</summary>
    UsbDiagnosis? Diagnose(string volumeId);
}
