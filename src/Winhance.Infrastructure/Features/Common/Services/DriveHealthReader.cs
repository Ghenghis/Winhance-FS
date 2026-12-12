using System;
using System.Collections.Generic;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Reads what health watch needs from Windows (plan Z16), read-only: storage health and SMART from WMI, failing-drive
/// signs from the System event log of the last 7 days, and the dirty bit of each fixed NTFS volume. Whatever cannot be
/// read (a VM, a USB bridge, RAID, no rights) is left null and noted in <see cref="DriveHealthInputs.Problems"/>; it
/// never throws for that.
/// </summary>
internal static partial class DriveHealthReader
{
    /// <summary>At most this many events are read (newest first), so a flood costs little.</summary>
    public const int EventCap = 500;

    private const string StorageScope = @"root\Microsoft\Windows\Storage";
    private const uint FsctlIsVolumeDirty = 0x00090078;
    private const uint VolumeIsDirty = 0x1;
    private const uint FileShareReadWrite = 0x1 | 0x2;
    private const uint OpenExisting = 3;
    private const uint GenericRead = 0x80000000;

    private static readonly TimeSpan WmiTimeout = TimeSpan.FromSeconds(30);

    /// <summary>The System log query: errors and warnings of the providers and ids that point at a failing drive.</summary>
    internal static readonly string EventQuery =
        "*[System[(Level=1 or Level=2 or Level=3) and TimeCreated[timediff(@SystemTime) <= "
        + ((long)DriveHealthRules.EventWindow.TotalMilliseconds).ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "] and ((Provider[@Name='disk'] and (EventID=7 or EventID=11 or EventID=51 or EventID=153))"
        + " or (Provider[@Name='Ntfs' or @Name='Microsoft-Windows-Ntfs'] and (EventID=55 or EventID=98 or EventID=137 or EventID=140))"
        + " or (Provider[@Name='volmgr'] and EventID=161)"
        + " or (Provider[@Name='storahci' or @Name='stornvme'] and EventID=129))]]";

    public static DriveHealthInputs Read(CancellationToken ct)
    {
        var problems = new List<string>();
        var letters = ReadLetters(problems);
        ct.ThrowIfCancellationRequested();
        var disks = ReadDisks(letters, problems, ct);
        ct.ThrowIfCancellationRequested();
        var volumes = ReadVolumes(letters, problems);
        ct.ThrowIfCancellationRequested();
        var events = ReadEvents(AliasesOf(volumes.Select(v => v.Letter)), problems, ct);
        return new DriveHealthInputs(disks, volumes, events) { Problems = problems };
    }

    /// <summary>Drive letters per disk number, from MSFT_Partition.</summary>
    private static Dictionary<int, List<string>> ReadLetters(List<string> problems)
    {
        var map = new Dictionary<int, List<string>>();
        try
        {
            foreach (var mo in Query(StorageScope, "SELECT DiskNumber, DriveLetter FROM MSFT_Partition"))
            {
                using (mo)
                {
                    var letter = mo["DriveLetter"] switch
                    {
                        char c => c,
                        ushort u => (char)u,
                        _ => '\0',
                    };
                    if (char.IsLetter(letter) && ToInt(mo["DiskNumber"]) is { } disk)
                    {
                        (map.TryGetValue(disk, out var list) ? list : map[disk] = new List<string>()).Add(char.ToUpperInvariant(letter) + ":");
                    }
                }
            }
        }
        catch (Exception ex) when (IsWmiProblem(ex))
        {
            problems.Add($"drive letters: {ex.Message}");
        }

        return map;
    }

    /// <summary>Every physical disk: MSFT_PhysicalDisk (with its reliability counters) and the SMART verdict from
    /// root\wmi; Win32_DiskDrive alone when the storage namespace cannot be read.</summary>
    private static List<DiskReading> ReadDisks(Dictionary<int, List<string>> letters, List<string> problems, CancellationToken ct)
    {
        var drives = ReadWin32Drives(problems);
        var predict = ReadPredictFailure(drives, problems);
        var disks = new List<DiskReading>();
        try
        {
            foreach (var mo in Query(StorageScope, "SELECT * FROM MSFT_PhysicalDisk"))
            {
                using (mo)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!int.TryParse(mo["DeviceId"] as string, out var number))
                    {
                        continue;
                    }

                    var name = (mo["FriendlyName"] as string)?.Trim();
                    var disk = new DiskReading(number, string.IsNullOrEmpty(name) ? $"Disk {number}" : name)
                    {
                        Serial = (mo["SerialNumber"] as string)?.Trim().TrimEnd('.'),
                        MediaType = ToInt(mo["MediaType"]),
                        BusType = ToInt(mo["BusType"]),
                        HealthStatus = ToInt(mo["HealthStatus"]),
                        OperationalStatus = mo["OperationalStatus"] is ushort[] codes ? codes.Select(c => (int)c).ToList() : Array.Empty<int>(),
                        Letters = letters.TryGetValue(number, out var l) ? l : Array.Empty<string>(),
                        PredictFailure = predict.TryGetValue(number, out var p) ? p : null,
                    };
                    disks.Add(WithCounters(mo, disk, problems));
                }
            }
        }
        catch (Exception ex) when (IsWmiProblem(ex))
        {
            problems.Add($"storage health: {ex.Message}");
        }

        foreach (var (number, (model, serial, _)) in drives)
        {
            if (disks.All(d => d.Number != number))
            {
                disks.Add(new DiskReading(number, model)
                {
                    Serial = serial,
                    Letters = letters.TryGetValue(number, out var l) ? l : Array.Empty<string>(),
                    PredictFailure = predict.TryGetValue(number, out var p) ? p : null,
                });
            }
        }

        return disks;
    }

    /// <summary>Temperature, wear and uncorrected errors from the disk's MSFT_StorageReliabilityCounter.</summary>
    private static DiskReading WithCounters(ManagementObject disk, DiskReading reading, List<string> problems)
    {
        try
        {
            using var related = disk.GetRelated("MSFT_StorageReliabilityCounter");
            foreach (var item in related)
            {
                using (item)
                {
                    return reading with
                    {
                        Temperature = ToInt(item["Temperature"]),
                        TemperatureMax = ToInt(item["TemperatureMax"]),
                        Wear = ToInt(item["Wear"]),
                        ReadErrorsUncorrected = ToLong(item["ReadErrorsUncorrected"]),
                        WriteErrorsUncorrected = ToLong(item["WriteErrorsUncorrected"]),
                        PowerOnHours = ToLong(item["PowerOnHours"]),
                    };
                }
            }
        }
        catch (Exception ex) when (IsWmiProblem(ex))
        {
            problems.Add($"reliability counters of disk {reading.Number}: {ex.Message}");
        }

        return reading;
    }

    /// <summary>Win32_DiskDrive by index: model, serial number and PnP id (to match the SMART instance names).</summary>
    private static Dictionary<int, (string Model, string? Serial, string? PnpId)> ReadWin32Drives(List<string> problems)
    {
        var drives = new Dictionary<int, (string, string?, string?)>();
        try
        {
            foreach (var mo in Query(@"root\cimv2", "SELECT Index, Model, SerialNumber, PNPDeviceID FROM Win32_DiskDrive"))
            {
                using (mo)
                {
                    if (ToInt(mo["Index"]) is { } index)
                    {
                        var model = (mo["Model"] as string)?.Trim();
                        drives[index] = (string.IsNullOrEmpty(model) ? $"Disk {index}" : model, (mo["SerialNumber"] as string)?.Trim(), mo["PNPDeviceID"] as string);
                    }
                }
            }
        }
        catch (Exception ex) when (IsWmiProblem(ex))
        {
            problems.Add($"disk drives: {ex.Message}");
        }

        return drives;
    }

    /// <summary>The drive's own SMART verdict per disk number; disks that do not report it (NVMe, USB, VMs) are
    /// missing.</summary>
    private static Dictionary<int, bool> ReadPredictFailure(Dictionary<int, (string Model, string? Serial, string? PnpId)> drives, List<string> problems)
    {
        var result = new Dictionary<int, bool>();
        try
        {
            foreach (var mo in Query(@"root\wmi", "SELECT InstanceName, PredictFailure FROM MSStorageDriverFailurePredictStatus"))
            {
                using (mo)
                {
                    if (mo["InstanceName"] is not string instance || mo["PredictFailure"] is not bool fails)
                    {
                        continue;
                    }

                    // "SCSI\Disk&Ven_...\5&2b9e...&0&000000_0" is the PnP id of the drive with "_0" added.
                    var cut = instance.LastIndexOf('_');
                    var pnp = cut > instance.LastIndexOf('\\') ? instance[..cut] : instance;
                    foreach (var (index, drive) in drives)
                    {
                        if (string.Equals(drive.PnpId, pnp, StringComparison.OrdinalIgnoreCase))
                        {
                            result[index] = fails;
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (IsWmiProblem(ex))
        {
            problems.Add($"SMART: {ex.Message.Trim()}");
        }

        return result;
    }

    /// <summary>Every fixed drive letter with its disk, and the dirty bit of NTFS volumes.</summary>
    private static List<VolumeReading> ReadVolumes(Dictionary<int, List<string>> letters, List<string> problems)
    {
        var diskOf = letters.SelectMany(kv => kv.Value.Select(l => (Letter: l, Disk: kv.Key)))
            .GroupBy(x => x.Letter, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Disk, StringComparer.OrdinalIgnoreCase);
        var volumes = new List<VolumeReading>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType != DriveType.Fixed)
                {
                    continue;
                }

                var letter = d.Name[..2].ToUpperInvariant();
                bool? dirty = null;
                if (d.IsReady && string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    dirty = IsDirty(letter, problems);
                }

                volumes.Add(new VolumeReading(letter, diskOf.TryGetValue(letter, out var disk) ? disk : null, dirty));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that went away or is locked (BitLocker): its dirty bit stays unknown.
            }
        }

        return volumes;
    }

    /// <summary>FSCTL_IS_VOLUME_DIRTY: asks the file system whether the volume is marked for a check. The volume is
    /// opened without read or write rights and shared, so nothing on it is touched.</summary>
    private static bool? IsDirty(string letter, List<string> problems)
    {
        foreach (var access in new[] { 0u, GenericRead })
        {
            using var handle = CreateFileW($@"\\.\{letter}", access, FileShareReadWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                continue;
            }

            if (DeviceIoControl(handle, FsctlIsVolumeDirty, IntPtr.Zero, 0, out var flags, sizeof(uint), out _, IntPtr.Zero))
            {
                return (flags & VolumeIsDirty) != 0;
            }
        }

        problems.Add($"dirty bit of {letter}: error {Marshal.GetLastWin32Error()}");
        return null;
    }

    /// <summary>The names events use for each letter: "C:", "\Device\HarddiskVolume3", "\\?\Volume{...}".</summary>
    private static Dictionary<string, string> AliasesOf(IEnumerable<string> letters)
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var letter in letters)
        {
            var target = new StringBuilder(1024);
            if (QueryDosDeviceW(letter, target, target.Capacity) > 0)
            {
                aliases.TryAdd(target.ToString(), letter);
            }

            var guid = new StringBuilder(64);
            if (GetVolumeNameForVolumeMountPointW(letter + "\\", guid, guid.Capacity))
            {
                aliases.TryAdd(guid.ToString().TrimEnd('\\'), letter);
            }
        }

        return aliases;
    }

    /// <summary>Errors and warnings of the last 7 days that point at a failing drive, newest first, at most
    /// <see cref="EventCap"/>; each with the disk or volume it names.</summary>
    private static List<HealthEvent> ReadEvents(Dictionary<string, string> aliases, List<string> problems, CancellationToken ct)
    {
        var events = new List<HealthEvent>();
        try
        {
            var query = new EventLogQuery("System", PathType.LogName, EventQuery) { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            while (events.Count < EventCap && !ct.IsCancellationRequested)
            {
                using var record = reader.ReadEvent();
                if (record == null)
                {
                    break;
                }

                var values = record.Properties.Select(p => p.Value?.ToString() ?? string.Empty).ToList();
                var (disk, letter) = Place(values, aliases);
                events.Add(new HealthEvent(
                    record.ProviderName ?? string.Empty,
                    record.Id,
                    (record.TimeCreated ?? DateTime.Now).ToUniversalTime(),
                    disk,
                    letter));
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or InvalidOperationException)
        {
            problems.Add($"event log: {ex.Message}");
        }

        return events;
    }

    /// <summary>The disk ("\Device\Harddisk1\DR1") or volume ("C:", a volume GUID, "\Device\HarddiskVolume3") an
    /// event's data names.</summary>
    internal static (int? Disk, string? Letter) Place(IReadOnlyList<string> values, IReadOnlyDictionary<string, string> aliases)
    {
        int? disk = null;
        string? letter = null;
        foreach (var value in values)
        {
            var m = HarddiskPattern().Match(value);
            if (disk == null && m.Success && int.TryParse(m.Groups[1].Value, out var n))
            {
                disk = n;
            }

            var v = value.Trim().TrimEnd('\\');
            if (letter == null)
            {
                if (v.Length == 2 && v[1] == ':' && char.IsLetter(v[0]))
                {
                    letter = char.ToUpperInvariant(v[0]) + ":";
                }
                else if (aliases.TryGetValue(v, out var known))
                {
                    letter = known;
                }
            }
        }

        return (disk, letter);
    }

    [GeneratedRegex(@"\\Device\\Harddisk(\d+)\\", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HarddiskPattern();

    private static IEnumerable<ManagementObject> Query(string scope, string query)
    {
        var options = new System.Management.EnumerationOptions { Timeout = WmiTimeout, ReturnImmediately = true, Rewindable = false };
        using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query), options);
        using var results = searcher.Get();
        foreach (var item in results)
        {
            yield return (ManagementObject)item;
        }
    }

    private static bool IsWmiProblem(Exception ex) =>
        ex is ManagementException or COMException or UnauthorizedAccessException or InvalidCastException or TimeoutException;

    private static int? ToInt(object? value) => value switch
    {
        null => null,
        byte b => b,
        sbyte sb => sb,
        short s => s,
        ushort us => us,
        int i => i,
        uint ui => ui <= int.MaxValue ? (int)ui : null,
        long l => l is >= int.MinValue and <= int.MaxValue ? (int)l : null,
        ulong ul => ul <= int.MaxValue ? (int)ul : null,
        _ => null,
    };

    private static long? ToLong(object? value) => value switch
    {
        null => null,
        ulong ul => ul <= long.MaxValue ? (long)ul : long.MaxValue,
        long l => l,
        uint ui => ui,
        _ => ToInt(value),
    };

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, IntPtr inBuffer, uint inSize, out uint outBuffer, uint outSize, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint QueryDosDeviceW(string deviceName, StringBuilder targetPath, int max);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeNameForVolumeMountPointW(string mountPoint, StringBuilder volumeName, int size);
}
