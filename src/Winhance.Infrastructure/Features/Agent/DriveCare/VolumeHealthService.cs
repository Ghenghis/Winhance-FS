using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>
/// Drive health from the System event log (see <see cref="IVolumeHealth"/>). An entry belongs to a drive when it names
/// the disk as Windows calls it since it was connected, or its volume, and is not older than that connection; a reset
/// belongs to a drive only when no other disk is on that controller port.
/// </summary>
public sealed class VolumeHealthService : IVolumeHealth
{
    /// <summary>How far back signs count.</summary>
    internal static readonly TimeSpan Window = TimeSpan.FromHours(24);

    /// <summary>How long a drive is left alone after a single error.</summary>
    internal static readonly TimeSpan Pause = TimeSpan.FromMinutes(10);

    /// <summary>From these many on, a drive "keeps having" errors or retries.</summary>
    internal const int ManyErrors = 2;
    internal const int ManyRetries = 5;

    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    private readonly IVolumeIdentityService _volumes;
    private readonly IVolumeObservationSource _drives;
    private readonly IStorageSignalSource _signals;
    private readonly IDiskVerdict? _verdict;
    private readonly string _file;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly Dictionary<string, AttachedDisk> _last = new(StringComparer.Ordinal);
    private Look? _look;

    public VolumeHealthService(IVolumeIdentityService volumes, IVolumeObservationSource drives, IStorageSignalSource signals, IDiskVerdict? verdict = null, string? folder = null, Func<DateTime>? clock = null)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _drives = drives ?? throw new ArgumentNullException(nameof(drives));
        _signals = signals ?? throw new ArgumentNullException(nameof(signals));
        _verdict = verdict;
        _file = Path.Combine(folder ?? AgentFiles.Folder("drivecare"), "health.json");
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    /// <inheritdoc/>
    public VolumeHealth Of(string volumeId)
    {
        var now = _volumes.Current();
        var volume = now.Volumes.FirstOrDefault(v => v.Id == volumeId);
        lock (_gate)
        {
            var look = Refresh(now.Generation);
            if (volume?.Root is not { } root)
            {
                return Unknown(LeftWithoutEject(volumeId, look) is { } when
                    ? $"It is not connected. It was unplugged {when} without being ejected, so what was being written then may be incomplete."
                    : "It is not connected.");
            }

            if (look.Mounts.FirstOrDefault(m => SameRoot(m.Root, root))?.DiskNumber is not { } number || look.Disks.FirstOrDefault(d => d.Number == number) is not { } disk)
            {
                return Unknown("Windows does not say which disk this drive is on.");
            }

            _last[volumeId] = disk;
            return look.Events == null
                ? Unknown("The System event log cannot be read.")
                : Judge(volumeId, look.Events.Where(e => IsAbout(e, root, disk, look, now)).ToList(), _verdict?.Concern(number, disk.ArrivedUtc));
        }
    }

    /// <inheritdoc/>
    public VolumeHealth CheckAgain(string volumeId)
    {
        if (_volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId)?.Root is { } root)
        {
            try
            {
                _ = Directory.EnumerateFileSystemEntries(root).FirstOrDefault();
                _ = new DriveInfo(root).TotalFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new VolumeHealth(VolumeIoState.Stop, 0, 0, $"The drive does not answer: {ex.Message}");
            }

            lock (_gate)
            {
                var cleared = Cleared();
                foreach (var old in cleared.Where(c => _clock() - c.Value > Window).Select(c => c.Key).ToList())
                {
                    cleared.Remove(old);
                }

                cleared[volumeId] = _clock();
                AgentFiles.Write(_file, cleared);
                _look = null;
            }
        }

        return Of(volumeId);
    }

    private VolumeHealth Judge(string volumeId, IReadOnlyList<StorageEvent> about, string? concern)
    {
        var now = _clock();
        var from = Cleared().TryGetValue(volumeId, out var cleared) ? cleared : DateTime.MinValue;
        about = about.Where(e => e.TimeUtc > from).ToList();
        var errors = about.Count(e => e.Signal == StorageSignal.Error);
        var retries = about.Count(e => e.Signal is StorageSignal.Retry or StorageSignal.Reset);
        if (errors >= ManyErrors || retries >= ManyRetries)
        {
            return new VolumeHealth(VolumeIoState.Stop, retries, errors,
                $"Windows logged {(errors == 0 ? string.Empty : Count(errors, "error"))}{(errors > 0 && retries > 0 ? " and " : string.Empty)}{(retries == 0 ? string.Empty : Count(retries, "retry", "retries"))} on this disk since it was connected (last 24 hours). Copy what matters to another drive, then try another cable or port and check it again.");
        }

        var error = about.FirstOrDefault(e => e.Signal == StorageSignal.Error);
        if (error != null && now - error.TimeUtc < Pause)
        {
            return new VolumeHealth(VolumeIoState.Stop, retries, errors,
                $"Windows logged an error on this disk {Ago(now - error.TimeUtc)}. One error does not mean the disk is failing; it is left alone for a few minutes.")
            {
                PausedUntilUtc = error.TimeUtc + Pause,
            };
        }

        var sign = about.Any(e => e.Signal == StorageSignal.Predicted) ? "The disk told Windows that it expects to fail. Copy what matters to another drive."
            : error != null ? $"Windows logged one error on this disk {Ago(now - error.TimeUtc)}. That alone does not mean it is failing."
            : retries > 0 ? $"Windows had to try again {Count(retries, "time")} on this disk since it was connected (last 24 hours). A loose cable or a busy hub does this too."
            : concern;
        return sign == null
            ? new VolumeHealth(VolumeIoState.Healthy, 0, 0, "Windows logged nothing against this disk since it was connected (last 24 hours).")
            : new VolumeHealth(VolumeIoState.Watch, retries, errors, sign);
    }

    /// <summary>Whether an entry is about this drive as it is connected now.</summary>
    private static bool IsAbout(StorageEvent e, string root, AttachedDisk disk, Look look, VolumeSnapshot now)
    {
        if (e.TimeUtc < disk.ArrivedUtc)
        {
            return false; // this disk was not here yet
        }

        if (e.Device != null && Same(e.Device, disk.Device))
        {
            return true;
        }

        if (e.Device != null && Same(e.Device, disk.Port) && look.Disks.Count(d => Same(d.Port, disk.Port)) == 1)
        {
            return true;
        }

        if (e.Volume is not { } named)
        {
            return false;
        }

        if (named.Length != 2)
        {
            return Same(named, look.Devices.GetValueOrDefault(root))
                || Same(named, look.Mounts.FirstOrDefault(m => SameRoot(m.Root, root))?.VolumeName?.TrimEnd('\\'));
        }

        // Only a letter: it counts when no other drive had that letter since this disk was connected.
        return SameRoot(named, root) && !now.Volumes.Any(v => !SameRoot(v.Root, root) && v.LastSeenUtc >= disk.ArrivedUtc && v.PastRoots.Split(';').Any(r => SameRoot(r, root)));
    }

    /// <summary>When the drive was last pulled out while in use; null when nothing says so.</summary>
    private string? LeftWithoutEject(string volumeId, Look look) =>
        _last.TryGetValue(volumeId, out var disk) && look.Events?.FirstOrDefault(e => e.Signal == StorageSignal.Removed && Same(e.Device, disk.Device) && e.TimeUtc >= disk.ArrivedUtc) is { } pulled
            ? Ago(_clock() - pulled.TimeUtc)
            : null;

    /// <summary>Reads the disks and the log again when a drive came or went, or a few seconds have passed.</summary>
    private Look Refresh(int generation)
    {
        if (_look is { } known && known.Generation == generation && _clock() - known.At < Fresh)
        {
            return known;
        }

        var mounts = _drives.Observe();
        var devices = mounts.Select(m => (m.Root, Device: _signals.DeviceOf(m.Root))).Where(m => m.Device != null)
            .GroupBy(m => m.Root, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Device!, StringComparer.OrdinalIgnoreCase);
        return _look = new Look(generation, _clock(), mounts, devices, _signals.Disks(), _signals.Events(_clock() - Window));
    }

    private Dictionary<string, DateTime> Cleared() => AgentFiles.Read<Dictionary<string, DateTime>>(_file) ?? new Dictionary<string, DateTime>(StringComparer.Ordinal);

    private static VolumeHealth Unknown(string why) => new(VolumeIoState.Unknown, 0, 0, why);

    private static string Count(int n, string one, string? many = null) => n == 1 ? $"1 {one}" : $"{n} {many ?? one + "s"}";

    private static string Ago(TimeSpan time) =>
        time.TotalMinutes < 1 ? "just now" : time.TotalHours < 1 ? $"{Count((int)time.TotalMinutes, "minute")} ago" : $"{Count((int)time.TotalHours, "hour")} ago";

    private static bool Same(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameRoot(string? a, string? b) => a != null && b != null && Same(a.TrimEnd('\\'), b.TrimEnd('\\'));

    private sealed record Look(int Generation, DateTime At, IReadOnlyList<VolumeObservation> Mounts, IReadOnlyDictionary<string, string> Devices, IReadOnlyList<AttachedDisk> Disks, IReadOnlyList<StorageEvent>? Events);
}
