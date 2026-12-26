using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// The local volumes Windows has mounted now, with the identities they report (agent contract WF-01). Disks are opened
/// with no access rights at all, so nothing can be read from or written to them, and no administrator is needed.
/// </summary>
public sealed class SystemVolumeObservationSource : IVolumeObservationSource
{
    private readonly SystemRemovableVolumeSource _letters = new();

    /// <summary>Counts the PC's starts, so that a mark of an attachment never outlives one.</summary>
    private static readonly string? Boot = Microsoft.Win32.Registry.GetValue(
        @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters", "BootId", null) is int id ? id.ToString("x") : null;

    /// <summary>The attachments too: a disk unplugged and plugged in again between two looks has another one.</summary>
    public string Fingerprint() => _letters.Fingerprint() + string.Join('|', Array.ConvertAll(Directory.GetLogicalDrives(), Mount));

    public IReadOnlyList<VolumeObservation> Observe()
    {
        var output = new List<VolumeObservation>();
        SetThreadErrorMode(0x0001 | 0x8000, out var old); // no "insert a disk" box
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType is DriveType.Fixed or DriveType.Removable && SystemRemovableVolumeSource.Volume(drive.Name) is { } v)
                {
                    output.Add(Read(drive.Name, v.Serial, v.Label, v.FileSystem));
                }
            }
        }
        finally
        {
            SetThreadErrorMode(old, out _);
        }

        return output;
    }

    private static VolumeObservation Read(string root, string serial, string label, string fileSystem)
    {
        long total = 0, free = 0;
        try
        {
            var info = new DriveInfo(root);
            (total, free) = (info.TotalSize, info.TotalFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        var seen = new VolumeObservation(root)
        {
            Serial = serial,
            Label = label,
            FileSystem = fileSystem,
            TotalBytes = total,
            FreeBytes = free,
            VolumeName = SystemRemovableVolumeSource.VolumeName(root),
            Mount = Mount(root),
        };

        using var volume = Open($@"\\.\{root[0]}:");
        if (volume.IsInvalid)
        {
            return seen;
        }

        var number = Ask(volume, 0x002D1080, null, 12); // IOCTL_STORAGE_GET_DEVICE_NUMBER
        int? disk = number is { Length: >= 12 } ? BitConverter.ToInt32(number, 4) : null;
        if (disk < 0)
        {
            disk = null;
        }

        var (id, length) = Partition(volume, disk);
        var (model, reported, external) = Descriptor(volume);
        return seen with { DiskNumber = disk, PartitionId = id, PartitionLength = length, Model = model, ReportedSerial = reported, IsExternal = external };
    }

    /// <summary>Windows gives a volume a new device (<c>\Device\HarddiskVolume12</c>) each time it is attached.</summary>
    private static string? Mount(string root)
    {
        var device = new StringBuilder(260);
        return Boot != null && QueryDosDevice(root.TrimEnd('\\'), device, device.Capacity) != 0 ? $"{Boot}:{device}" : null;
    }

    private static (string? Id, long Length) Partition(SafeFileHandle volume, int? disk)
    {
        if (Ask(volume, 0x00070048, null, 256) is not { Length: >= 64 } p) // IOCTL_DISK_GET_PARTITION_INFO_EX
        {
            return (null, 0);
        }

        var length = BitConverter.ToInt64(p, 16);
        switch (BitConverter.ToInt32(p, 0))
        {
            case 1: // GPT
                var guid = new Guid(p.AsSpan(48, 16));
                return (guid == Guid.Empty ? null : "gpt:" + guid.ToString("N"), length);
            case 0 when disk is { } n: // MBR: the disk's signature and where the partition starts
                using (var handle = Open($@"\\.\PhysicalDrive{n}"))
                {
                    var layout = handle.IsInvalid ? null : Ask(handle, 0x00070050, null, 32 * 1024); // IOCTL_DISK_GET_DRIVE_LAYOUT_EX
                    var signature = layout is { Length: >= 12 } ? BitConverter.ToUInt32(layout, 8) : 0;
                    return (signature == 0 ? null : $"mbr:{signature:x8}:{BitConverter.ToInt64(p, 8):x}", length);
                }

            default:
                return (null, length);
        }
    }

    private static (string Model, string? Serial, bool External) Descriptor(SafeFileHandle volume)
    {
        // IOCTL_STORAGE_QUERY_PROPERTY: StorageDeviceProperty, PropertyStandardQuery.
        if (Ask(volume, 0x002D1400, new byte[12], 4096) is not { Length: >= 32 } d)
        {
            return (string.Empty, null, false);
        }

        string Text(int field)
        {
            var at = BitConverter.ToInt32(d, field);
            if (at <= 0 || at >= d.Length)
            {
                return string.Empty;
            }

            var end = Array.IndexOf(d, (byte)0, at);
            return Encoding.ASCII.GetString(d, at, (end < 0 ? d.Length : end) - at).Trim();
        }

        var serial = Text(24);
        var bus = BitConverter.ToInt32(d, 28);
        return ($"{Text(12)} {Text(16)}".Trim(), serial.Length == 0 ? null : serial, bus is 4 or 7 or 0xC or 0xD);
    }

    /// <summary>Opens a device to ask about it: no read or write access is requested.</summary>
    internal static SafeFileHandle Open(string name) =>
        CreateFile(name, 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);

    /// <summary>One device query; the bytes returned, or null when it is not answered.</summary>
    internal static byte[]? Ask(SafeFileHandle device, uint code, byte[]? input, int size)
    {
        var output = new byte[size];
        return DeviceIoControl(device, code, input, input?.Length ?? 0, output, output.Length, out var returned, IntPtr.Zero)
            ? output[..returned]
            : null;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadErrorMode(uint newMode, out uint oldMode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryDosDeviceW", SetLastError = true)]
    private static extern uint QueryDosDevice(string name, StringBuilder device, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[]? input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
