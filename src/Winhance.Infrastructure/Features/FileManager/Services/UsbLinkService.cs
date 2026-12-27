using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Explains a drive's USB connection (see <see cref="IUsbLinkService"/>).</summary>
public sealed class UsbLinkService : IUsbLinkService
{
    private readonly IVolumeIdentityService _volumes;
    private readonly IVolumeObservationSource _drives;
    private readonly IUsbLinkSource _links;

    public UsbLinkService(IVolumeIdentityService volumes, IVolumeObservationSource drives, IUsbLinkSource links)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _drives = drives ?? throw new ArgumentNullException(nameof(drives));
        _links = links ?? throw new ArgumentNullException(nameof(links));
    }

    /// <inheritdoc/>
    public UsbDiagnosis? Diagnose(string volumeId)
    {
        var known = _volumes.Current().Volumes;
        var volume = known.FirstOrDefault(v => v.Id == volumeId);
        var mounts = _drives.Observe();
        if (volume?.Root is not { } root || Disk(root) is not { } disk)
        {
            return null;
        }

        var reading = _links.Read(disk);
        var shared = new List<string>();
        var own = reading.Hubs.Where(h => !h.IsRoot).Select(h => h.Id).ToList();
        if (own.Count > 0)
        {
            foreach (var other in known.Where(v => v.Root != null && v.IsExternal && v.Id != volumeId))
            {
                if (Disk(other.Root!) is { } n && n != disk && _links.Read(n).Hubs.Any(h => own.Contains(h.Id, StringComparer.Ordinal)))
                {
                    shared.Add(other.DisplayName);
                }
            }
        }

        return Explain(reading, shared);

        int? Disk(string at) => mounts.FirstOrDefault(m => string.Equals(m.Root, at, StringComparison.OrdinalIgnoreCase))?.DiskNumber;
    }

    /// <summary>The speed the link runs at now. The newer flags win: the older field says "high speed" for many
    /// SuperSpeed links, so without the flags a high-speed answer stays unknown.</summary>
    internal static UsbSpeedClass Negotiated(int? speed, int? flags)
    {
        if (flags is { } f && (f & 4) != 0)
        {
            return UsbSpeedClass.SuperSpeedPlus;
        }

        if ((flags is { } g && (g & 1) != 0) || speed == 3)
        {
            return UsbSpeedClass.SuperSpeed;
        }

        return speed switch
        {
            0 => UsbSpeedClass.LowSpeed,
            1 => UsbSpeedClass.FullSpeed,
            2 when flags != null => UsbSpeedClass.HighSpeed,
            _ => UsbSpeedClass.Unknown,
        };
    }

    /// <summary>The fastest class the enclosure says it can do.</summary>
    internal static UsbSpeedClass Advertised(int? speed, int? flags) => flags switch
    {
        null => UsbSpeedClass.Unknown,
        { } f when (f & 8) != 0 => UsbSpeedClass.SuperSpeedPlus,
        { } f when (f & 2) != 0 => UsbSpeedClass.SuperSpeed,
        _ => Negotiated(speed, flags),
    };

    internal static UsbDiagnosis Explain(UsbLinkReading reading, IReadOnlyList<string> sharedWith)
    {
        if (!reading.IsUsb)
        {
            return new UsbDiagnosis(string.Empty, reading.Hubs, UsbSpeedClass.Unknown, UsbSpeedClass.Unknown, "not_usb", "This drive is not on USB.", sharedWith);
        }

        var now = Negotiated(reading.Speed, reading.Flags);
        var can = Advertised(reading.Speed, reading.Flags);
        var hub = reading.Hubs.Any(h => !h.IsRoot);
        var (bottleneck, advice) = (now, can) switch
        {
            (UsbSpeedClass.Unknown, _) or (_, UsbSpeedClass.Unknown) => ("unknown", "Windows does not report this link's speed. Check that the USB driver is up to date."),
            _ when now < can && hub => ("slower_path", "It runs slower than the enclosure can. Connect it straight to a fast port on the PC, without the hub, with the cable it came with."),
            _ when now < can => ("slower_path", "It runs slower than the enclosure can. Try another port on the PC and a cable rated for its speed."),
            _ when now <= UsbSpeedClass.HighSpeed => ("enclosure", "It runs as fast as the enclosure can, which is USB 2.0 speed. A faster enclosure is the only improvement."),
            _ => ("none", "The link runs as fast as the enclosure can."),
        };
        if (sharedWith.Count > 0)
        {
            advice += $" It shares a hub with {string.Join(", ", sharedWith)}, so they share that hub's speed.";
        }

        return new UsbDiagnosis(reading.Controller, reading.Hubs, now, can, bottleneck, advice, sharedWith);
    }
}
