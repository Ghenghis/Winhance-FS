using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// The removable and external volumes Windows has now (plan Z7): drives Windows calls removable (USB sticks, SD
/// cards) and fixed drives on a USB, FireWire, SD or MMC bus (external disks). Never the system drive, network,
/// optical or virtual drives. Silent: no "insert a disk" box for an empty card reader.
/// </summary>
public sealed class SystemRemovableVolumeSource : IRemovableVolumeSource
{
    private const uint DriveRemovable = 2;
    private const uint DriveFixed = 3;

    // Bus type of each fixed volume, by letter and serial (a volume's bus never changes).
    private readonly ConcurrentDictionary<string, bool> _external = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Which letters exist, plus the serial of what is in each removable-type drive (a card swapped in the
    /// same reader keeps its letter) and the volume name of each fixed drive (an external disk swapped for another
    /// at the same letter). Fixed drives are not read: their volume name comes from Windows' mount list, so a
    /// sleeping disk stays asleep.</summary>
    public string Fingerprint()
    {
        var mask = GetLogicalDrives();
        var text = new StringBuilder(mask.ToString("X8"));
        using var quiet = new QuietErrors();
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
            {
                continue;
            }

            var root = $"{(char)('A' + i)}:\\";
            var type = GetDriveType(root);
            if (type == DriveRemovable)
            {
                text.Append('|').Append(root[0]).Append(Volume(root)?.Serial ?? "-");
            }
            else if (type == DriveFixed)
            {
                text.Append('|').Append(root[0]).Append(VolumeName(root) ?? "-");
            }
        }

        return text.ToString();
    }

    /// <summary>The volume's name (<c>\\?\Volume{GUID}\</c>) from the mount manager; the disk itself is not read.</summary>
    internal static string? VolumeName(string root)
    {
        var name = new StringBuilder(64);
        return GetVolumeNameForVolumeMountPoint(root, name, name.Capacity) ? name.ToString() : null;
    }

    public IReadOnlyList<RemovableVolume> GetVolumes()
    {
        var system = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        var mask = GetLogicalDrives();
        var output = new List<RemovableVolume>();
        using var quiet = new QuietErrors();
        for (var i = 0; i < 26; i++)
        {
            if ((mask & (1u << i)) == 0)
            {
                continue;
            }

            var root = $"{(char)('A' + i)}:\\";
            if (string.Equals(root, system, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var type = GetDriveType(root);
            if (type is not (DriveRemovable or DriveFixed))
            {
                continue;
            }

            if (Volume(root) is not { } v)
            {
                continue; // no media
            }

            if (type == DriveFixed && !_external.GetOrAdd($"{root}|{v.Serial}", _ => IsExternalBus(root)))
            {
                continue;
            }

            GetDiskFreeSpaceEx(root, out _, out var total, out var free);
            output.Add(new RemovableVolume(root, v.Serial, v.Label, v.FileSystem, (long)total, (long)free));
        }

        return output;
    }

    /// <summary>Serial (<c>1A2B-3C4D</c>, as <c>vol</c> shows it), label and file system, or null without media.</summary>
    internal static (string Serial, string Label, string FileSystem)? Volume(string root)
    {
        var label = new StringBuilder(261);
        var fs = new StringBuilder(64);
        if (!GetVolumeInformation(root, label, label.Capacity, out var serial, out _, out _, fs, fs.Capacity))
        {
            return null;
        }

        return (FormatSerial(serial), label.ToString(), fs.ToString());
    }

    internal static string FormatSerial(uint serial) => $"{serial >> 16:X4}-{serial & 0xFFFF:X4}";

    /// <summary>The volume's disk is on a USB, FireWire, SD or MMC bus (IOCTL_STORAGE_QUERY_PROPERTY; no rights needed).</summary>
    private static bool IsExternalBus(string root)
    {
        using var handle = CreateFile($"\\\\.\\{root[0]}:", 0, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return false;
        }

        var query = new byte[12]; // STORAGE_PROPERTY_QUERY: StorageDeviceProperty (0), PropertyStandardQuery (0)
        var output = new byte[1024];
        if (!DeviceIoControl(handle, 0x002D1400, query, query.Length, output, output.Length, out var returned, IntPtr.Zero) || returned < 32)
        {
            return false;
        }

        var bus = BitConverter.ToInt32(output, 28); // STORAGE_DEVICE_DESCRIPTOR.BusType
        var removableMedia = output[10] != 0;
        return removableMedia || bus is 4 /* 1394 */ or 7 /* USB */ or 0xC /* SD */ or 0xD /* MMC */;
    }

    /// <summary>No "There is no disk in the drive" box while drives are looked at.</summary>
    private readonly struct QuietErrors : IDisposable
    {
        private readonly uint _old;

        public QuietErrors() => SetThreadErrorMode(0x0001 | 0x8000, out _old); // SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX

        public void Dispose() => SetThreadErrorMode(_old, out _);
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetLogicalDrives();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDriveTypeW")]
    private static extern uint GetDriveType(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumeInformationW", SetLastError = true)]
    private static extern bool GetVolumeInformation(string root, StringBuilder label, int labelSize, out uint serial, out uint maxComponent, out uint flags, StringBuilder fileSystem, int fileSystemSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetVolumeNameForVolumeMountPointW", SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetDiskFreeSpaceExW", SetLastError = true)]
    private static extern bool GetDiskFreeSpaceEx(string root, out ulong freeToCaller, out ulong total, out ulong free);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadErrorMode(uint newMode, out uint oldMode);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "CreateFileW", SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);
}
