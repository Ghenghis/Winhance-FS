using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>How sure Winhance is that a volume is the one it knows (agent contract WF-01).</summary>
public enum VolumeMatch
{
    /// <summary>A unique partition identity and file system serial, and the partition is where it was.</summary>
    Unique,

    /// <summary>The volume reports no usable partition identity or serial. It is shown, never cleared for writes.</summary>
    Weak,

    /// <summary>Two volumes report the same identity (a clone), or the identity is right and the partition is not.</summary>
    Ambiguous,

    /// <summary>Known only from an older drive catalog (volume serial alone), so never confirmed.</summary>
    Unconfirmed,
}

/// <summary>
/// What Windows reports about one mounted volume now. The enclosure's own details are observations: they never decide
/// which volume it is, since one USB enclosure can hold many disks and many enclosures report the same serial.
/// </summary>
/// <param name="Root">Where it is mounted, e.g. <c>D:\</c>.</param>
public sealed record VolumeObservation(string Root)
{
    /// <summary>Gets the partition's identity: a GPT partition GUID, or an MBR disk signature and offset; null when there is none.</summary>
    public string? PartitionId { get; init; }

    /// <summary>Gets the partition's length in bytes; 0 when unknown.</summary>
    public long PartitionLength { get; init; }

    /// <summary>Gets the file system serial, e.g. <c>1A2B-3C4D</c>; it changes when the volume is formatted.</summary>
    public string? Serial { get; init; }

    /// <summary>Gets the name Windows gave this mount (<c>\\?\Volume{...}\</c>).</summary>
    public string? VolumeName { get; init; }

    public string Label { get; init; } = string.Empty;

    public string FileSystem { get; init; } = string.Empty;

    public long TotalBytes { get; init; }

    public long FreeBytes { get; init; }

    /// <summary>Gets the disk's number now (it changes when disks are plugged in); null when unknown.</summary>
    public int? DiskNumber { get; init; }

    /// <summary>Gets the maker and model the enclosure or disk reports.</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>Gets the serial the enclosure or disk reports. Shown on this PC only, never given to assistants.</summary>
    public string? ReportedSerial { get; init; }

    /// <summary>Gets a value indicating whether it is on a USB, FireWire, SD or MMC bus.</summary>
    public bool IsExternal { get; init; }

    /// <summary>Gets a mark of this attachment: the same for every program until the volume is unplugged or the PC restarts;
    /// null when Windows gives none.</summary>
    public string? Mount { get; init; }
}

/// <summary>Reads the mounted volumes (the system, or a fake in tests).</summary>
public interface IVolumeObservationSource
{
    /// <summary>A cheap value that changes when a volume may have come, gone or been swapped.</summary>
    string Fingerprint();

    IReadOnlyList<VolumeObservation> Observe();
}

/// <summary>What a drive is to this PC.</summary>
public enum VolumeRole
{
    /// <summary>Windows runs from it.</summary>
    Windows,

    /// <summary>A drive built into the PC.</summary>
    Internal,

    /// <summary>A drive that comes and goes: USB, FireWire, a card.</summary>
    External,
}

/// <summary>One volume Winhance has seen: connected now, or remembered.</summary>
/// <param name="Id">Opaque id, the same on every connection and under every letter.</param>
/// <param name="Generation">Counts attachments: it goes up when the volume comes back or changes letter, so anything
/// read under an older number is out of date.</param>
public sealed record KnownVolume(string Id, int Generation, VolumeMatch Match)
{
    /// <summary>Gets where it is mounted now; null when it is not connected.</summary>
    public string? Root { get; init; }

    /// <summary>Gets where it was mounted last.</summary>
    public string LastRoot { get; init; } = string.Empty;

    /// <summary>Gets every letter it has had, e.g. <c>D:;F:</c>, so an old path is recognised after it moved.</summary>
    public string PastRoots { get; init; } = string.Empty;

    /// <summary>Gets the user's name for it; empty when none was given.</summary>
    public string Nickname { get; init; } = string.Empty;

    public string Label { get; init; } = string.Empty;

    public string FileSystem { get; init; } = string.Empty;

    public string Model { get; init; } = string.Empty;

    public string? Serial { get; init; }

    public long TotalBytes { get; init; }

    public long PartitionLength { get; init; }

    public DateTime LastSeenUtc { get; init; }

    public bool IsExternal { get; init; }

    /// <summary>Gets a value indicating whether a second volume with this identity was ever seen connected with it.
    /// It stays set until the user forgets one of the two, since either copy may come back alone.</summary>
    public bool HasClone { get; init; }

    /// <summary>Gets when the user last forgot a drive with this identity: a copy seen before that does not count any more,
    /// also not for another program that saw it.</summary>
    public DateTime? CopyForgottenUtc { get; init; }

    /// <summary>Gets the attachment <see cref="Generation"/> counted last, so that the app and the MCP server, and the app
    /// before and after a restart, give one attachment one number.</summary>
    public string? Mount { get; init; }

    /// <summary>Gets why it is not <see cref="VolumeMatch.Unique"/>; null when it is.</summary>
    public string? Problem { get; init; }

    public bool IsOnline => Root != null;

    public VolumeRole Role =>
        Root != null && string.Equals(Root, System.IO.Path.GetPathRoot(Environment.SystemDirectory), StringComparison.OrdinalIgnoreCase) ? VolumeRole.Windows
        : IsExternal ? VolumeRole.External
        : VolumeRole.Internal;

    /// <summary>Gets the last four digits of its file system serial, which tell drives of one make apart; null when it has none.</summary>
    public string? LastFour => Serial is { Length: >= 4 } serial ? serial[^4..] : null;

    /// <summary>Gets the nickname, else the label, else the model, else "Drive".</summary>
    public string DisplayName =>
        Nickname.Length > 0 ? Nickname : Label.Length > 0 ? Label : Model.Length > 0 ? Model : "Drive";
}

/// <summary>A project folder the user pinned: where it is on its own volume, whatever letter that has.</summary>
/// <param name="RelativePath">The folder on the volume, without a letter, e.g. <c>Work\Game</c>.</param>
public sealed record KnownProject(string Id, string Name, string VolumeId, string RelativePath)
{
    /// <summary>Gets what kind of project it is: "Unity", "Godot", "Unreal", "Git" or "Folder".</summary>
    public string Engine { get; init; } = "Folder";

    /// <summary>Gets what the folder was recognised by (repository address, project file...), as one hash.</summary>
    public string Marker { get; init; } = string.Empty;

    public DateTime LastVerifiedUtc { get; init; }
}

/// <summary>Whether a pinned project can be worked on now.</summary>
public enum ProjectState
{
    /// <summary>Its volume is connected and certain, and the folder is still that project.</summary>
    Ready,

    /// <summary>Its volume is not connected.</summary>
    Offline,

    /// <summary>Its volume cannot be told from another one.</summary>
    Ambiguous,

    /// <summary>The volume is here but the folder is gone.</summary>
    Missing,

    /// <summary>The folder is there but holds another project.</summary>
    Changed,
}

/// <summary>Where a pinned project is now.</summary>
/// <param name="Path">The folder's full path; only given when <see cref="ProjectState.Ready"/>.</param>
/// <param name="Problem">What is wrong, in a sentence; null when ready.</param>
public sealed record ProjectLocation(KnownProject Project, KnownVolume? Volume, ProjectState State, string? Path, string? Problem);

/// <summary>Everything known about the volumes at one moment.</summary>
/// <param name="Generation">Goes up whenever a volume comes, goes or moves.</param>
public sealed record VolumeSnapshot(int Generation, DateTime VerifiedUtc, IReadOnlyList<KnownVolume> Volumes, IReadOnlyList<KnownProject> Projects);

/// <summary>Stops a change from landing on a different drive than the one it was meant for.</summary>
public interface IVolumeGuard
{
    /// <summary>The id of the volume holding <paramref name="path"/> now; null for a network path or an unknown volume.</summary>
    string? VolumeIdOf(string path);

    /// <summary>Why nothing may be changed at <paramref name="path"/>; null when the drive there raises no question.</summary>
    string? WhyNotWritable(string path);
}

/// <summary>
/// Knows volumes by what they are, not by their letter (agent contract WF-01 to WF-03): a swapped disk under the same
/// letter is another volume, and the same disk under another letter is the same one. Never changes a letter or a disk.
/// </summary>
public interface IVolumeIdentityService : IVolumeGuard
{
    /// <summary>Raised when a volume came, went or moved, or a project or name changed. May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>The volumes and projects now. Looks at the drives again only when they may have changed.</summary>
    VolumeSnapshot Current();

    /// <summary>Where a pinned project is now; null when no project has that id.</summary>
    ProjectLocation? Locate(string projectId);

    /// <summary>Remembers a project folder. Throws <see cref="InvalidOperationException"/> when its volume is not certain.</summary>
    KnownProject Pin(string folder, string? name = null);

    /// <summary>Forgets a project (nothing on the drive changes).</summary>
    bool Unpin(string projectId);

    /// <summary>Names a volume; an empty name removes it.</summary>
    bool Rename(string volumeId, string nickname);

    /// <summary>Forgets a volume and the projects on it (nothing on the drive changes). Of two drives with one identity the
    /// other one is then certain again, until both are seen together once more.</summary>
    bool Forget(string volumeId);
}
