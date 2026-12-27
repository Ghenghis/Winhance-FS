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
/// belongs to a drive only when no other disk is on that controller port. What was logged against a drive stays with it
/// when it is unplugged and comes back (health.json): a failing USB disk drops off by itself all the time.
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

    /// <summary>At most this much is kept of one drive.</summary>
    private const int MostSigns = 100;
    private const int MostConnections = 20;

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
    private Dictionary<string, Kept>? _unsaved;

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
            var look = Refresh(now);
            if (volume?.Root is not { } root)
            {
                return Unknown(LeftWithoutEject(volumeId, look) is { } when
                    ? $"It is not connected. It was unplugged {when} without being ejected, so what was being written then may be incomplete."
                    : "It is not connected.");
            }

            if (DiskAt(look, root) is not { } disk)
            {
                return Unknown("Windows does not say which disk this drive is on.");
            }

            if (look.Events == null)
            {
                return Unknown("The System event log cannot be read.");
            }

            var kept = KeptOf(All(), volumeId);
            var earlier = volume.Match == VolumeMatch.Unique ? kept.Connections.Where(c => !c.IsOf(disk)).SelectMany(c => c.Signs) : Array.Empty<StorageEvent>();
            return Judge(look.Events.Where(e => IsAbout(e, root, disk, look, now)), earlier, kept.ClearedUtc, _verdict?.Concern(disk.Number, disk.ArrivedUtc));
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
                var all = All();
                all[volumeId] = new Kept(_clock(), Array.Empty<Connection>());
                Save(all);
                _look = null;
            }
        }

        return Of(volumeId);
    }

    private VolumeHealth Judge(IEnumerable<StorageEvent> current, IEnumerable<StorageEvent> earlier, DateTime cleared, string? concern)
    {
        var now = _clock();
        bool Counts(StorageEvent e) => e.TimeUtc > cleared && now - e.TimeUtc <= Window;
        var before = earlier.Where(Counts).ToList();
        var when = before.Count == 0 ? "since it was connected (last 24 hours)" : "in the last 24 hours, some of it before it was last plugged in";
        var about = current.Where(Counts).Concat(before).OrderByDescending(e => e.TimeUtc).ToList();
        var errors = about.Count(e => e.Signal == StorageSignal.Error);
        var retries = about.Count(e => e.Signal is StorageSignal.Retry or StorageSignal.Reset);
        if (errors >= ManyErrors || retries >= ManyRetries)
        {
            return new VolumeHealth(VolumeIoState.Stop, retries, errors,
                $"Windows logged {(errors == 0 ? string.Empty : Count(errors, "error"))}{(errors > 0 && retries > 0 ? " and " : string.Empty)}{(retries == 0 ? string.Empty : Count(retries, "retry", "retries"))} on this disk {when}. Copy what matters to another drive, then try another cable or port and check it again.");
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
            : retries > 0 ? $"Windows had to try again {Count(retries, "time")} on this disk {when}. A loose cable or a busy hub does this too."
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
    private Look Refresh(VolumeSnapshot now)
    {
        if (_look is { } known && known.Generation == now.Generation && (_clock() - known.At).Duration() < Fresh) // a clock that was set back does not keep an old look for hours
        {
            return known;
        }

        var mounts = _drives.Observe();
        var devices = mounts.Select(m => (m.Root, Device: _signals.DeviceOf(m.Root))).Where(m => m.Device != null)
            .GroupBy(m => m.Root, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Device!, StringComparer.OrdinalIgnoreCase);
        _look = new Look(now.Generation, _clock(), mounts, devices, _signals.Disks(), _signals.Events(_clock() - Window));
        Remember(_look, now);
        return _look;
    }

    /// <summary>Keeps what was logged against every connected drive, so that it still counts after the drive went and came back.</summary>
    private void Remember(Look look, VolumeSnapshot now)
    {
        var all = All();
        var changed = false;
        foreach (var volume in now.Volumes)
        {
            if (volume.Root is not { } root || DiskAt(look, root) is not { } disk)
            {
                continue;
            }

            // Without a certain identity another drive could be the one that comes back.
            if (look.Events != null && volume.Match == VolumeMatch.Unique)
            {
                if (_last.TryGetValue(volume.Id, out var before) && !IsSameConnection(before.Device, before.ArrivedUtc, disk))
                {
                    changed |= Keep(all, volume.Id, before, BeforeItLeft(look.Events, before, disk), orMore: true);
                }

                changed |= Keep(all, volume.Id, disk, look.Events.Where(e => IsAbout(e, root, disk, look, now)), orMore: false);
            }

            _last[volume.Id] = disk;
        }

        if (changed)
        {
            Save(all);
        }
    }

    /// <summary>What was logged against a disk since anyone last looked, until it went. What Windows could not write any more
    /// because it was pulled out comes after that, and is no sign of a failing disk.</summary>
    private static IEnumerable<StorageEvent> BeforeItLeft(IReadOnlyList<StorageEvent> events, AttachedDisk disk, AttachedDisk next)
    {
        var own = events.Where(e => Same(e.Device, disk.Device) && e.TimeUtc >= disk.ArrivedUtc && e.TimeUtc < next.ArrivedUtc).ToList();
        return own.Skip(own.FindIndex(e => e.Signal == StorageSignal.Removed) + 1); // newest first
    }

    /// <param name="orMore">Whether what is already kept of that connection stays when it is more.</param>
    /// <returns>Whether anything changed.</returns>
    private static bool Keep(Dictionary<string, Kept> all, string volumeId, AttachedDisk disk, IEnumerable<StorageEvent> logged, bool orMore)
    {
        var kept = KeptOf(all, volumeId);
        var signs = logged.Where(e => e.Signal != StorageSignal.Removed && e.TimeUtc > kept.ClearedUtc).Take(MostSigns).Select(e => new StorageEvent(e.TimeUtc, e.Signal, null, null)).ToList();
        var known = kept.Connections.FirstOrDefault(c => c.IsOf(disk))?.Signs ?? Array.Empty<StorageEvent>();
        if (known.SequenceEqual(signs) || (orMore && known.Count >= signs.Count))
        {
            return false;
        }

        var others = kept.Connections.Where(c => !c.IsOf(disk));
        all[volumeId] = kept with { Connections = (signs.Count == 0 ? others : others.Append(new Connection(disk.Device, disk.ArrivedUtc, signs))).TakeLast(MostConnections).ToList() };
        return true;
    }

    /// <summary>Windows gives the names anew when it starts, so the time counts too. When it does not say when a disk came,
    /// that time is worked out and differs a little each time.</summary>
    private static bool IsSameConnection(string device, DateTime arrivedUtc, AttachedDisk disk) =>
        Same(device, disk.Device) && (arrivedUtc - disk.ArrivedUtc).Duration() < TimeSpan.FromMinutes(1);

    private static AttachedDisk? DiskAt(Look look, string root) =>
        look.Mounts.FirstOrDefault(m => SameRoot(m.Root, root))?.DiskNumber is { } number ? look.Disks.FirstOrDefault(d => d.Number == number) : null;

    private Dictionary<string, Kept> All() => _unsaved ?? AgentFiles.Read<Dictionary<string, Kept>>(_file) ?? new Dictionary<string, Kept>(StringComparer.Ordinal);

    private static Kept KeptOf(Dictionary<string, Kept> all, string volumeId) => all.GetValueOrDefault(volumeId) ?? new Kept(DateTime.MinValue, Array.Empty<Connection>());

    /// <summary>Saves what still counts. While the file cannot be written, it is kept in memory.</summary>
    private void Save(Dictionary<string, Kept> all)
    {
        var from = _clock() - Window;
        var counts = all.Select(k => (k.Key, Kept: k.Value with { Connections = k.Value.Connections.Where(c => c.Signs.Any(e => e.TimeUtc >= from)).ToList() }))
            .Where(k => k.Kept.Connections.Count > 0 || k.Kept.ClearedUtc >= from)
            .ToDictionary(k => k.Key, k => k.Kept, StringComparer.Ordinal);
        try
        {
            AgentFiles.Write(_file, counts);
            _unsaved = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unsaved = counts;
        }
    }

    private static VolumeHealth Unknown(string why) => new(VolumeIoState.Unknown, 0, 0, why);

    private static string Count(int n, string one, string? many = null) => n == 1 ? $"1 {one}" : $"{n} {many ?? one + "s"}";

    private static string Ago(TimeSpan time) =>
        time.TotalMinutes < 1 ? "just now" : time.TotalHours < 1 ? $"{Count((int)time.TotalMinutes, "minute")} ago" : $"{Count((int)time.TotalHours, "hour")} ago";

    private static bool Same(string? a, string? b) => a != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameRoot(string? a, string? b) => a != null && b != null && Same(a.TrimEnd('\\'), b.TrimEnd('\\'));

    /// <summary>What is kept of a drive between its connections.</summary>
    /// <param name="ClearedUtc">When the user last checked it again: what was logged until then is set aside.</param>
    private sealed record Kept(DateTime ClearedUtc, IReadOnlyList<Connection> Connections);

    /// <summary>One time a drive was connected and what was logged against it meanwhile.</summary>
    private sealed record Connection(string Device, DateTime ArrivedUtc, IReadOnlyList<StorageEvent> Signs)
    {
        public bool IsOf(AttachedDisk disk) => IsSameConnection(Device, ArrivedUtc, disk);
    }

    private sealed record Look(int Generation, DateTime At, IReadOnlyList<VolumeObservation> Mounts, IReadOnlyDictionary<string, string> Devices, IReadOnlyList<AttachedDisk> Disks, IReadOnlyList<StorageEvent>? Events);
}
