using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Core.Features.Agent;

/// <summary>How far a drive can be relied on for reading and writing now (agent contract WF-09).</summary>
public enum VolumeIoState
{
    /// <summary>It cannot be told: not connected, the disk behind it is not known, or the event log cannot be read.
    /// Never read as healthy.</summary>
    Unknown,

    /// <summary>Windows logged nothing against this disk since it was connected (at most the last 24 hours).</summary>
    Healthy,

    /// <summary>A sign or two. Work may go on; no speed test and no letter change.</summary>
    Watch,

    /// <summary>Leave it alone: it just had an error, or keeps having them.</summary>
    Stop,
}

/// <summary>What Windows logged against a drive in the last 24 hours, also before it was unplugged and came back.</summary>
/// <param name="RetryEvents">Retried reads and writes, paging errors and resets.</param>
/// <param name="ErrorEvents">Reads and writes that failed.</param>
/// <param name="Reason">One sentence for people. It never calls a disk failing because of one event.</param>
public sealed record VolumeHealth(VolumeIoState State, int RetryEvents, int ErrorEvents, string Reason)
{
    /// <summary>Gets when a pause after a single error ends by itself; null when there is none, or when only a fresh check ends it.</summary>
    public DateTime? PausedUntilUtc { get; init; }
}

/// <summary>
/// Whether a drive may be read and written now (agent contract WF-09). A sign counts only for the disk Windows logged it
/// for while the drive was connected: an error of another disk, or of the disk that had this letter or number before,
/// changes nothing. Coming back does not make a drive healthy: what was seen against it counts for 24 hours, or until the
/// user checks it again. Ask before starting long work, and hold an <see cref="IVolumeLeases"/> lease during it.
/// </summary>
public interface IVolumeHealth
{
    VolumeHealth Of(string volumeId);

    /// <summary>A fresh check the user asked for: when the drive answers, the signs logged until now are set aside.</summary>
    VolumeHealth CheckAgain(string volumeId);
}

/// <summary>What Winhance's own drive health check says about a disk. The app checks and saves it; the MCP server reads it.</summary>
public interface IDiskVerdict
{
    /// <summary>Why the disk should be watched; null when nothing is known against the disk connected since <paramref name="attachedUtc"/>.</summary>
    string? Concern(int diskNumber, DateTime attachedUtc);
}

public enum VolumeLeaseKind
{
    Read,
    Write,
    Build,
}

/// <summary>Someone working on a drive, in this program or another Winhance-FS one.</summary>
/// <param name="Generation">The attachment it was taken for.</param>
/// <param name="Holder">What works on it, as shown to the user.</param>
public sealed record VolumeLease(string Id, string VolumeId, int Generation, VolumeLeaseKind Kind, string Holder, DateTime SinceUtc, int ProcessId, DateTime ProcessStartUtc);

/// <summary>A lease while it is held; dispose it when the work ends.</summary>
public interface IVolumeHold : IDisposable
{
    VolumeLease Lease { get; }

    /// <summary>Gets a token cancelled within about a second when the drive goes, moves or must be left alone.</summary>
    CancellationToken Lost { get; }

    /// <summary>Looks now: "ok", "invalidate" (the drive went or came back as another attachment, so what was read no
    /// longer proves anything) or "pause_io" (it had errors).</summary>
    string Verdict();

    /// <summary>Call before using or publishing a result: throws <see cref="System.IO.DriveNotFoundException"/> or
    /// <see cref="System.IO.IOException"/> when the verdict is not "ok".</summary>
    void ThrowIfLost();
}

/// <summary>Who works on which drive (agent contract WF-09, WF-27): removal cancels them, and eject waits for them.</summary>
public interface IVolumeLeases
{
    /// <summary>Starts work on a drive. Throws <see cref="System.IO.DriveNotFoundException"/> when it is not connected and
    /// <see cref="System.IO.IOException"/> when it must be left alone.</summary>
    IVolumeHold Take(string volumeId, VolumeLeaseKind kind, string holder);

    /// <summary>The leases on a drive whose programs still run.</summary>
    IReadOnlyList<VolumeLease> Of(string volumeId);
}

/// <summary>A USB port a drive was seen on. Windows knows the hub and the port number, never where the socket is on the
/// case: only the name the user gave says that.</summary>
/// <param name="Hub">The hub's name in Windows.</param>
/// <param name="OnThePc">Whether it is a port of the PC itself, not of a hub plugged into it.</param>
public sealed record UsbPort(string Id, string Controller, string Hub, int Number, bool OnThePc)
{
    /// <summary>Gets the user's name for the socket; empty when it was never named.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Gets the fastest link seen on it. The port may be able to do more than any drive used there.</summary>
    public UsbSpeedClass Fastest { get; init; }

    public DateTime LastUsedUtc { get; init; }

    /// <summary>Gets the names of the drives on it now.</summary>
    public IReadOnlyList<string> Drives { get; init; } = Array.Empty<string>();

    /// <summary>Gets the ids of the drives on it now.</summary>
    public IReadOnlyList<string> VolumeIds { get; init; } = Array.Empty<string>();

    /// <summary>Gets how many other USB disks share its controller now.</summary>
    public int Load { get; init; }
}

/// <summary>Drives that share one hub, and so the hub's one link to the PC.</summary>
public sealed record SharedHub(string Hub, IReadOnlyList<string> Drives, string Note);

/// <param name="Ports">The ports seen so far, the best for a fast drive first.</param>
public sealed record PortGuideView(IReadOnlyList<UsbPort> Ports, IReadOnlyList<SharedHub> Shared);

/// <summary>Which USB socket is good for a fast drive (agent contract WF-25), from what was seen on them.</summary>
public interface IPortGuide
{
    /// <summary>The ports seen so far with what is on them now.</summary>
    PortGuideView Read();

    /// <summary>Waits for the user to plug a drive into a socket and gives that port the name. Throws
    /// <see cref="TimeoutException"/> when nothing was plugged in and <see cref="InvalidOperationException"/> when two
    /// ports changed at once.</summary>
    Task<UsbPort> LearnAsync(string name, TimeSpan wait, CancellationToken cancellationToken);

    bool Forget(string portId);
}

/// <summary>What a disk did in a short time, from Windows' own counters: nothing was read for it.</summary>
public sealed record DiskLoad(double ReadMBps, double WriteMBps, double BusyPercent, double Seconds);

/// <summary>A bounded read of files already on a drive. Megabytes per second is what was measured; the link's class is the
/// signalling rate it was negotiated at, which no drive reaches.</summary>
/// <param name="OtherMBps">What other programs read and wrote on the same disk meanwhile.</param>
public sealed record SpeedResult(string VolumeId, int Generation, DateTime TakenUtc, double ReadMBps, long BytesRead, double Seconds, double OtherMBps)
{
    public UsbSpeedClass Link { get; init; }

    /// <summary>Gets how the numbers should be read: caches, other programs, a shared hub.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>How fast a drive is (agent contract WF-26). Never writes, and never reads from a drive that shows any sign of trouble.</summary>
public interface ISpeedTest
{
    /// <summary>What the disk does now, without reading from it; null when Windows does not count for it.</summary>
    Task<DiskLoad?> WatchAsync(string volumeId, TimeSpan span, CancellationToken cancellationToken);

    /// <summary>Reads at most <paramref name="budgetBytes"/> of files already there. Throws
    /// <see cref="InvalidOperationException"/> when the drive is not healthy or has no file large enough.</summary>
    Task<SpeedResult> MeasureAsync(string volumeId, long budgetBytes, IProgress<long>? progress, CancellationToken cancellationToken);

    /// <summary>The last measurement of this attachment of the drive; one from before it was unplugged is not given.</summary>
    SpeedResult? Last(string volumeId);
}

/// <summary>A short name for a folder on a drive, whatever letter the drive has.</summary>
/// <param name="Name">Without the @, e.g. <c>games</c>.</param>
public sealed record PathAlias(string Name, string VolumeId, string RelativePath);

/// <param name="Path">The full path now; null when there is a problem.</param>
public sealed record AliasTarget(string? Path, string? Problem);

/// <summary>Names that stay right when a drive gets another letter (agent contract WF-34): <c>@games\Harbor</c> is looked up
/// when it is used, so no text has to be replaced anywhere.</summary>
public interface IPathAliases
{
    IReadOnlyList<PathAlias> All();

    /// <summary>Names a folder. Throws <see cref="InvalidOperationException"/> when its drive is not certain.</summary>
    PathAlias Set(string name, string folder);

    bool Remove(string name);

    /// <summary>Where <c>@name</c> or <c>@name\folder\file</c> is now.</summary>
    AliasTarget Resolve(string path);

    /// <summary>A place given with a short name as <c>volumeId:relative/path</c>, for everything that takes one; any other
    /// text, and a name nobody gave, comes back as it is.</summary>
    string RootRef(string place);
}

/// <summary>A path of a backup and the drive it belongs to.</summary>
/// <param name="Drive">The drive's name when the guard was made, for messages.</param>
public sealed record GuardedPath(string Path, string VolumeId, string Drive);

/// <summary>What a scheduled backup may read from and write to (agent contract WF-38).</summary>
public sealed record BackupGuard(string Id, string Name, IReadOnlyList<GuardedPath> Sources, IReadOnlyList<GuardedPath> Destinations, DateTime CreatedUtc)
{
    /// <summary>Gets the program its command file starts for the check.</summary>
    public string? Checker { get; init; }
}

/// <param name="Problems">What is wrong, one sentence each; empty when the backup may run.</param>
public sealed record BackupVerdict(bool Ok, IReadOnlyList<string> Problems);

/// <summary>Checks, right before a backup command, that its letters still mean the same drives. It writes nothing but its
/// own log and never touches a scheduled task.</summary>
public interface IBackupGuards
{
    IReadOnlyList<BackupGuard> All();

    /// <summary>A path as a guard keeps it. Throws <see cref="InvalidOperationException"/> when its drive is not certain.</summary>
    GuardedPath Describe(string path);

    /// <summary>Checks a guard now and logs the answer. An unknown guard never passes.</summary>
    BackupVerdict Check(string guardId);

    /// <summary>The last lines of the log, newest first.</summary>
    IReadOnlyList<string> Log(int lines);
}
