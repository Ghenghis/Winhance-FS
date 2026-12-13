using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Physical view (plan H12, read-only): where a file's pieces lie on its volume, from
/// <c>FSCTL_GET_RETRIEVAL_POINTERS</c>, and whether the drive is an SSD (no seek time, so pieces do not slow it). The
/// file is opened for its attributes only, shared with everyone; nothing is moved or written. No Administrator rights
/// are needed.
/// </summary>
public sealed class FileExtentReader : IFileExtentReader
{
    private const uint FileReadAttributes = 0x80;
    private const uint ShareAll = 0x1 | 0x2 | 0x4;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint FsctlGetRetrievalPointers = 0x00090073;
    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int ErrorMoreData = 234;
    private const int ErrorHandleEof = 38;

    /// <summary>Runs read per call (32 KB of output); a file in more pieces is read in several calls.</summary>
    private const int RunsPerCall = 2048;

    public Task<FileExtentMap> ReadAsync(string path, CancellationToken cancellationToken = default) =>
        Task.Run(() => Read(path, cancellationToken), cancellationToken);

    /// <summary>Reads the map at once (see <see cref="ReadAsync"/>).</summary>
    public static FileExtentMap Read(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);
        var full = Path.GetFullPath(path);
        var info = new FileInfo(full);
        if (!info.Exists)
        {
            throw new FileNotFoundException("The file is not there.", full);
        }

        var root = Path.GetPathRoot(full) ?? throw new IOException("The file is not on a drive.");
        var drive = new DriveInfo(root);
        var clusterSize = ClusterSize(root);
        var volumeClusters = clusterSize > 0 ? drive.TotalSize / clusterSize : 0;
        var fileSystem = drive.DriveFormat;
        var ssd = IsSsd(root);

        using var handle = CreateFile(LongPath(full), FileReadAttributes, ShareAll, IntPtr.Zero, OpenExisting, BackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            throw Failure(Marshal.GetLastWin32Error(), full);
        }

        var extents = new List<FileExtent>();
        var outSize = 16 + (RunsPerCall * 16);
        var output = Marshal.AllocHGlobal(outSize);
        try
        {
            long next = 0;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var ok = DeviceIoControl(handle, FsctlGetRetrievalPointers, ref next, sizeof(long), output, outSize, out _, IntPtr.Zero);
                var error = ok ? 0 : Marshal.GetLastWin32Error();
                if (!ok && error == ErrorHandleEof)
                {
                    break; // no clusters: empty, or kept inside the file table
                }

                if (!ok && error != ErrorMoreData)
                {
                    throw Failure(error, full);
                }

                var count = Marshal.ReadInt32(output);
                var vcn = Marshal.ReadInt64(output, 8);
                for (var i = 0; i < count; i++)
                {
                    var nextVcn = Marshal.ReadInt64(output, 16 + (i * 16));
                    var lcn = Marshal.ReadInt64(output, 24 + (i * 16));
                    extents.Add(new FileExtent(vcn, lcn, nextVcn - vcn));
                    vcn = nextVcn;
                }

                if (ok || count == 0)
                {
                    break;
                }

                next = vcn;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(output);
        }

        var pieces = Pieces(extents);
        string? note = null;
        if (extents.Count == 0)
        {
            note = info.Length == 0
                ? "The file is empty: it takes no clusters."
                : "The file is small enough to be kept inside the drive's file table: it has no pieces of its own.";
        }

        return new FileExtentMap(full, info.Length, clusterSize, volumeClusters, fileSystem, ssd, extents, pieces, note);
    }

    /// <summary>How many separate places the runs lie in: a run that starts where the one before it ends is the same
    /// piece; holes (<c>Lcn = -1</c>) are not counted.</summary>
    public static int Pieces(IReadOnlyList<FileExtent> extents)
    {
        ArgumentNullException.ThrowIfNull(extents);
        var pieces = 0;
        long end = -1;
        foreach (var e in extents)
        {
            if (e.Lcn < 0 || e.Clusters <= 0)
            {
                continue;
            }

            if (e.Lcn != end)
            {
                pieces++;
            }

            end = e.Lcn + e.Clusters;
        }

        return pieces;
    }

    private static long ClusterSize(string root)
    {
        return GetDiskFreeSpace(root, out var sectorsPerCluster, out var bytesPerSector, out _, out _)
            ? (long)sectorsPerCluster * bytesPerSector
            : 4096;
    }

    /// <summary>True on a drive without seek time (an SSD), false on a hard disk, null when Windows does not say.</summary>
    public static bool? IsSsd(string root)
    {
        var letter = root.TrimEnd('\\');
        if (letter.Length != 2 || letter[1] != ':')
        {
            return null;
        }

        using var volume = CreateFile(@"\\.\" + letter, 0, ShareAll, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (volume.IsInvalid)
        {
            return null;
        }

        // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceSeekPenaltyProperty (7), QueryType = PropertyStandardQuery }.
        var query = new int[3] { 7, 0, 0 };
        var result = new byte[12];
        return DeviceIoControl(volume, IoctlStorageQueryProperty, query, 12, result, result.Length, out var returned, IntPtr.Zero) && returned >= 9
            ? result[8] == 0
            : null;
    }

    private static string LongPath(string full) =>
        full.Length >= 248 && !full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\" + full : full;

    private static Exception Failure(int error, string path)
    {
        var message = new Win32Exception(error).Message;
        return error == 5 ? new UnauthorizedAccessException($"{path}: {message}") : new IOException($"{path}: {message}", error);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, ref long input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, int[] input, int inputSize, byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpace(string root, out uint sectorsPerCluster, out uint bytesPerSector, out uint freeClusters, out uint totalClusters);
}
