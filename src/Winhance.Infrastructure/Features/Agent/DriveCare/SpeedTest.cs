using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>Windows' own counters of a disk; times are in 100 ns.</summary>
public sealed record DiskCounters(long BytesRead, long BytesWritten, long IdleTime, long QueryTime);

/// <summary>Reads a disk's counters (the system, or a fake in tests).</summary>
public interface IDiskCounters
{
    /// <summary>Null when Windows does not count for the disk.</summary>
    DiskCounters? Read(int diskNumber);
}

/// <param name="CacheBypassed">Whether Windows' own file cache was left out.</param>
public sealed record ReadSample(long Bytes, double Seconds, bool CacheBypassed);

/// <summary>Reads files already on a drive to see how fast it is (the system, or a fake in tests).</summary>
public interface IReadSampler
{
    /// <summary>Null when the drive has no file large enough.</summary>
    ReadSample? Read(string root, long budgetBytes, IProgress<long>? progress, CancellationToken cancellationToken);
}

/// <summary>Measures a drive: Windows' counters first, then, only when asked, a small read (see <see cref="ISpeedTest"/>).</summary>
public sealed class SpeedTest : ISpeedTest
{
    public const long SmallestBudget = 8L << 20;
    public const long LargestBudget = 256L << 20;

    private readonly IVolumeIdentityService _volumes;
    private readonly IVolumeObservationSource _drives;
    private readonly IVolumeHealth _health;
    private readonly IVolumeLeases _leases;
    private readonly IUsbLinkService _usb;
    private readonly IDiskCounters _counters;
    private readonly IReadSampler _sampler;
    private readonly IStorageSignalSource _signals;
    private readonly string _file;
    private readonly Func<DateTime> _clock;

    public SpeedTest(IVolumeIdentityService volumes, IVolumeObservationSource drives, IVolumeHealth health, IVolumeLeases leases, IUsbLinkService usb, IDiskCounters counters, IReadSampler sampler, IStorageSignalSource signals, string? folder = null, Func<DateTime>? clock = null)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _drives = drives ?? throw new ArgumentNullException(nameof(drives));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _leases = leases ?? throw new ArgumentNullException(nameof(leases));
        _usb = usb ?? throw new ArgumentNullException(nameof(usb));
        _counters = counters ?? throw new ArgumentNullException(nameof(counters));
        _sampler = sampler ?? throw new ArgumentNullException(nameof(sampler));
        _signals = signals ?? throw new ArgumentNullException(nameof(signals));
        _file = Path.Combine(folder ?? AgentFiles.Folder("drivecare"), "speeds.json");
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <inheritdoc/>
    public async Task<DiskLoad?> WatchAsync(string volumeId, TimeSpan span, CancellationToken cancellationToken)
    {
        if (DiskOf(volumeId) is not { } disk || _counters.Read(disk) is not { } before)
        {
            return null;
        }

        await Task.Delay(span, cancellationToken).ConfigureAwait(false);
        return _counters.Read(disk) is { } after ? Between(before, after) : null;
    }

    /// <inheritdoc/>
    public async Task<SpeedResult> MeasureAsync(string volumeId, long budgetBytes, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var volume = Find(volumeId);
        if (_health.Of(volumeId) is { State: not VolumeIoState.Healthy } health)
        {
            throw new InvalidOperationException($"{volume.DisplayName} is not tested: a speed test is only for a drive without any sign of trouble. {health.Reason}");
        }

        using var hold = _leases.Take(volumeId, VolumeLeaseKind.Read, "Speed test");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, hold.Lost);
        var disk = DiskOf(volumeId);
        var before = disk is { } n ? _counters.Read(n) : null;
        ReadSample? sample;
        try
        {
            sample = await Task.Run(() => _sampler.Read(volume.Root!, Math.Clamp(budgetBytes, SmallestBudget, LargestBudget), progress, stop.Token), stop.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested && hold.Verdict() != "ok")
        {
            hold.ThrowIfLost(); // the drive went or had errors: say that, not what the read ran into
            throw;
        }

        hold.ThrowIfLost();
        if (sample is not { Seconds: > 0 })
        {
            throw new InvalidOperationException($"{volume.DisplayName} has no file large enough to measure with. Nothing is written to make one.");
        }

        var during = before != null && _counters.Read(disk!.Value) is { } after ? Between(before, after) : null;
        var other = during == null ? 0 : Math.Max(0, (during.ReadMBps + during.WriteMBps) * during.Seconds - sample.Bytes / 1e6) / Math.Max(during.Seconds, 0.001);
        var link = _usb.Diagnose(volumeId);
        var notes = new List<string>
        {
            sample.CacheBypassed
                ? "Windows' file cache was left out. The drive's own cache may still have helped."
                : "Windows' file cache could not be left out, so the drive may be slower than this.",
        };
        if (during == null)
        {
            notes.Add("Windows does not count for this disk, so other programs using it would not show.");
        }
        else if (other >= 1)
        {
            notes.Add($"Other programs used the disk at the same time ({other:0} MB/s), so it can do more than this.");
        }

        if (link?.SharedWith.Count > 0)
        {
            notes.Add($"It shares a hub with {string.Join(", ", link.SharedWith)}.");
        }

        var result = new SpeedResult(volumeId, hold.Lease.Generation, _clock(), Math.Round(sample.Bytes / 1e6 / sample.Seconds, 1), sample.Bytes, Math.Round(sample.Seconds, 2), Math.Round(other, 1))
        {
            Link = link?.Negotiated ?? UsbSpeedClass.Unknown,
            Notes = notes,
        };
        AgentFiles.Write(_file, Saved().Where(r => r.VolumeId != volumeId).Append(result).TakeLast(VolumeIdentityService.MaxVolumes).ToList());
        return result;
    }

    /// <inheritdoc/>
    public SpeedResult? Last(string volumeId)
    {
        // Judged by when the disk was connected, which the app and the MCP server see alike; each counts attachments itself.
        return Saved().LastOrDefault(r => r.VolumeId == volumeId) is { } last && DiskOf(volumeId) is { } disk
            && _signals.Disks().FirstOrDefault(d => d.Number == disk) is { } attached && last.TakenUtc >= attached.ArrivedUtc
                ? last
                : null;
    }

    private static DiskLoad? Between(DiskCounters before, DiskCounters after)
    {
        var time = (after.QueryTime - before.QueryTime) / 1e7;
        return time <= 0 || after.BytesRead < before.BytesRead || after.BytesWritten < before.BytesWritten
            ? null // the disk was unplugged and its counters started again
            : new DiskLoad(
                Math.Round((after.BytesRead - before.BytesRead) / 1e6 / time, 1),
                Math.Round((after.BytesWritten - before.BytesWritten) / 1e6 / time, 1),
                Math.Round(Math.Clamp(100 - ((after.IdleTime - before.IdleTime) / 1e5 / time), 0, 100), 0),
                Math.Round(time, 2));
    }

    private KnownVolume Find(string volumeId) =>
        _volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId) is { IsOnline: true } volume ? volume : throw new DriveNotFoundException("The drive is not connected.");

    private int? DiskOf(string volumeId)
    {
        var root = _volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId)?.Root;
        return root == null ? null : _drives.Observe().FirstOrDefault(m => string.Equals(m.Root, root, StringComparison.OrdinalIgnoreCase))?.DiskNumber;
    }

    private List<SpeedResult> Saved() => AgentFiles.Read<List<SpeedResult>>(_file) ?? new List<SpeedResult>();
}

/// <summary>IOCTL_DISK_PERFORMANCE: answered without any access to the disk.</summary>
public sealed class SystemDiskCounters : IDiskCounters
{
    public DiskCounters? Read(int diskNumber)
    {
        using var handle = SystemVolumeObservationSource.Open($@"\\.\PhysicalDrive{diskNumber}");
        return !handle.IsInvalid && SystemVolumeObservationSource.Ask(handle, 0x00070020, null, 88) is { Length: >= 64 } p
            ? new DiskCounters(BitConverter.ToInt64(p, 0), BitConverter.ToInt64(p, 8), BitConverter.ToInt64(p, 32), BitConverter.ToInt64(p, 56))
            : null;
    }
}

/// <summary>
/// Reads the first large plain files it meets, one after the other and without Windows' cache, and throws the bytes away.
/// Links, sparse, compressed and online-only files are passed by: their speed is not the drive's, or they would be downloaded.
/// </summary>
public sealed class SystemReadSampler : IReadSampler
{
    private const int Block = 1 << 20;
    private const long SmallestFile = 8L << 20;
    private const int MostEntries = 20_000;
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private static readonly TimeSpan MostTime = TimeSpan.FromSeconds(15);

    private const FileAttributes PassBy = FileAttributes.ReparsePoint | FileAttributes.SparseFile | FileAttributes.Compressed | FileAttributes.Offline
        | (FileAttributes)0x00040000 | (FileAttributes)0x00400000; // recalled from the cloud when opened or read

    public ReadSample? Read(string root, long budgetBytes, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        var walk = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = PassBy, MaxRecursionDepth = 8 };
        var memory = GC.AllocateUninitializedArray<byte>(Block + 4096, pinned: true);
        var start = (int)((4096 - (System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(memory, 0).ToInt64() % 4096)) % 4096);
        var time = new Stopwatch();
        long done = 0;
        var direct = true;
        foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", walk).Take(MostEntries))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (done >= budgetBytes || time.Elapsed >= MostTime)
            {
                break;
            }

            if (file.Length < SmallestFile)
            {
                continue;
            }

            try
            {
                using var handle = Open(file.FullName, ref direct);
                for (long at = 0; at + Block <= file.Length && done < budgetBytes && time.Elapsed < MostTime; at += Block)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    time.Start();
                    var read = RandomAccess.Read(handle, memory.AsSpan(start, Block), at);
                    time.Stop();
                    done += read;
                    progress?.Report(done);
                    if (read < Block)
                    {
                        break; // it became shorter
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is IOException && (ex.HResult & 0xFFFF) is 32 or 33))
            {
                time.Stop(); // in use by another program: the next one will do
            }
        }

        return done < SmallestFile ? null : new ReadSample(done, time.Elapsed.TotalSeconds, direct);
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle Open(string file, ref bool direct)
    {
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        try
        {
            return File.OpenHandle(file, FileMode.Open, FileAccess.Read, share, NoBuffering | FileOptions.SequentialScan);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is 1 or 50 or 87)
        {
            direct = false; // this file system cannot leave the cache out
            return File.OpenHandle(file, FileMode.Open, FileAccess.Read, share, FileOptions.SequentialScan);
        }
    }
}
