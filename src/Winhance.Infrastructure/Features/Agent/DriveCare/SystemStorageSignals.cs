using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>Disks and the System event log, read without administrator rights: disks are opened with no access at all.</summary>
public sealed partial class SystemStorageSignals : IStorageSignalSource
{
    /// <summary>At most this many entries are read (newest first), so a flood costs little.</summary>
    private const int EventCap = 500;

    private static readonly DevPropKey LastArrival = new(new Guid("83da6326-97a6-4088-9453-a1923f573b29"), 102);

    public IReadOnlyList<AttachedDisk> Disks()
    {
        var output = new List<AttachedDisk>();
        foreach (var path in SystemUsbLinkSource.Interfaces(SystemUsbLinkSource.DiskInterface))
        {
            using var handle = SystemVolumeObservationSource.Open(path);
            if (handle.IsInvalid
                || SystemVolumeObservationSource.Ask(handle, 0x002D1080, null, 12) is not { Length: >= 12 } number // IOCTL_STORAGE_GET_DEVICE_NUMBER
                || BitConverter.ToInt32(number, 4) is not (>= 0 and var disk)
                || DosNames.Target($"PhysicalDrive{disk}") is not { } device)
            {
                continue;
            }

            var address = SystemVolumeObservationSource.Ask(handle, 0x00041018, null, 8); // IOCTL_SCSI_GET_ADDRESS
            var port = address is { Length: >= 5 } ? DosNames.Target($"Scsi{address[4]}:") : null;
            output.Add(new AttachedDisk(disk, device, Since(Arrived(path), DateTime.UtcNow, TimeSpan.FromMilliseconds(Environment.TickCount64)), port));
        }

        return output;
    }

    public IReadOnlyList<StorageEvent>? Events(DateTime sinceUtc)
    {
        var query = "*[System[TimeCreated[@SystemTime>='" + sinceUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture) + "'] and ("
            + "(Provider[@Name='disk'] and (EventID=7 or EventID=11 or EventID=51 or EventID=52 or EventID=153 or EventID=154 or EventID=157))"
            + " or (Provider[@Name='Ntfs' or @Name='Microsoft-Windows-Ntfs'] and (EventID=50 or EventID=55 or EventID=140))"
            + " or (Provider[@Name='storahci' or @Name='stornvme' or @Name='UASPStor'] and EventID=129))]]";
        try
        {
            var output = new List<StorageEvent>();
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, query) { ReverseDirection = true });
            while (output.Count < EventCap)
            {
                using var record = reader.ReadEvent();
                if (record == null)
                {
                    break;
                }

                if (record.TimeCreated is { } time && SignalOf(record.Id) is { } signal)
                {
                    var (device, volume) = Place(record.Properties.Select(p => p.Value as string).OfType<string>());
                    output.Add(new StorageEvent(time.ToUniversalTime(), signal, device, volume));
                }
            }

            return output;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    public string? DeviceOf(string root) => DosNames.Target(root.TrimEnd('\\'));

    /// <summary>When a disk came. Windows stamps that once; when the PC's clock was ahead then and was set right since, the
    /// stamp is in the future, and every error until that time would look older than the disk. Then, and when Windows does not
    /// say, it counts from the start of Windows: device names are not given twice in between.</summary>
    internal static DateTime Since(DateTime? stamped, DateTime now, TimeSpan running) => stamped is { } at && at <= now ? at : now - running;

    /// <summary>The event ids mean one thing each in the providers asked for.</summary>
    internal static StorageSignal? SignalOf(int id) => id switch
    {
        7 or 11 or 154 or 50 or 55 or 140 => StorageSignal.Error,
        51 or 153 => StorageSignal.Retry,
        129 => StorageSignal.Reset,
        52 => StorageSignal.Predicted,
        157 => StorageSignal.Removed,
        _ => null,
    };

    /// <summary>The disk and the volume an entry names; a letter only counts when no better name is there.</summary>
    internal static (string? Device, string? Volume) Place(IEnumerable<string> values)
    {
        string? device = null, volume = null, letter = null;
        foreach (var value in values.Select(v => v.Trim().TrimEnd('\\')))
        {
            if (DevicePattern().IsMatch(value))
            {
                device ??= value;
            }
            else if (VolumePattern().IsMatch(value))
            {
                volume ??= value;
            }
            else if (value.Length == 2 && value[1] == ':' && char.IsAsciiLetter(value[0]))
            {
                letter ??= value.ToUpperInvariant();
            }
        }

        return (device, volume ?? letter);
    }

    private static DateTime? Arrived(string path)
    {
        var time = new byte[8];
        var size = (uint)time.Length;
        var key = LastArrival;
        return SystemUsbLinkSource.Node(path) is { } node && CM_Get_DevNode_Property(node, in key, out _, time, ref size, 0) == 0
            && BitConverter.ToInt64(time) is > 0 and var ticks
            ? DateTime.FromFileTimeUtc(ticks)
            : null;
    }

    [GeneratedRegex(@"^\\Device\\(Harddisk\d+\\DR\d+|RaidPort\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DevicePattern();

    [GeneratedRegex(@"^(\\Device\\HarddiskVolume\d+|\\\\\?\\Volume\{[0-9a-f-]+\})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex VolumePattern();

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct DevPropKey(Guid group, uint id)
    {
        public readonly Guid Group = group;
        public readonly uint Id = id;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern uint CM_Get_DevNode_Property(uint node, in DevPropKey key, out uint type, [Out] byte[] buffer, ref uint size, uint flags);
}
