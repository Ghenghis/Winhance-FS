using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Tests.Agent.DriveCare;

/// <summary>
/// A made-up PC: drives, their disks, the event log, letters, mounts and an ejector. Nothing here asks or changes Windows.
/// The PC's own drive letter stands for a made-up internal drive, so that real files in a temporary folder can be used.
/// </summary>
internal sealed class FakePc : IVolumeObservationSource, IStorageSignalSource, IUsbLinkSource, IVolumeFacts, IVolumeMounter, IDeviceEjector, IDiskCounters, IReadSampler, IDisposable
{
    private readonly List<VolumeObservation> _drives = new();
    private int _version;
    private int _connections = 1;

    public FakePc()
    {
        Directory.CreateDirectory(Root);
        Home = Path.GetPathRoot(Root)!;
        Volumes = new VolumeIdentityService(this, new VolumeIdentityStore(Path.Combine(Root, "library")), clock: () => Now);
        Health = NewHealth();
        Leases = new VolumeLeases(Volumes, Health, Path.Combine(Root, "leases"), TimeSpan.FromMilliseconds(40));
        Aliases = new PathAliases(Volumes, Data);
        Ports = new PortGuide(Volumes, this, this, remember: true, Data, TimeSpan.FromMilliseconds(15));
        Speeds = NewSpeeds(Volumes);
        Guards = new BackupGuards(Volumes, Health, Path.Combine(Root, "guards"), () => Now);
        Settings = new DriveCareSettings(Data, () => Now);
        Plans = new RepairPlanStore(Path.Combine(Root, "plans"));
        Users = new DriveUsers(Volumes, this, Leases, this, Aliases);
        Eject = new EjectOperation(Volumes, this, Users, this, this, Plans);
        Letter = new RestoreLetterOperation(Volumes, this, Health, Users, this, this, Settings, Plans);
        Mount = new FolderMountOperation(Volumes, this, Health, this, this, Settings, Plans);
        Guard = new GuardBackupOperation(Guards, Plans) { WhyNotChecker = file => file.StartsWith(Root, StringComparison.Ordinal) && Path.GetFileName(file) == GuardBackupOperation.CheckerName ? null : "It is another program." };
    }

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "winhance-drivecare-" + Guid.NewGuid().ToString("N"));

    public string Home { get; }

    public string Data => Path.Combine(Root, "drivecare");

    public DateTime Now { get; set; } = DateTime.UtcNow;

    public VolumeIdentityService Volumes { get; }

    public VolumeHealthService Health { get; }

    public VolumeLeases Leases { get; }

    public PathAliases Aliases { get; }

    public PortGuide Ports { get; }

    public SpeedTest Speeds { get; }

    public BackupGuards Guards { get; }

    public DriveCareSettings Settings { get; }

    public RepairPlanStore Plans { get; }

    public DriveUsers Users { get; }

    public EjectOperation Eject { get; }

    public RestoreLetterOperation Letter { get; }

    public FolderMountOperation Mount { get; }

    public GuardBackupOperation Guard { get; }

    // What the made-up Windows says.
    public List<StorageEvent> Log { get; } = new();

    public bool LogReadable { get; set; } = true;

    public Dictionary<int, AttachedDisk> Attached { get; } = new();

    public Dictionary<int, UsbLinkReading> Links { get; } = new();

    public List<LetterUse> OtherLetters { get; } = new();

    public List<DriveUser> Programs { get; } = new();

    public Dictionary<string, string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Protected { get; set; }

    public string? Veto { get; set; }

    public string? MountFailure { get; set; }

    /// <summary>What Windows says each time it is asked whether a file on the drive is open.</summary>
    public Func<string?> OpenFile { get; set; } = () => null;

    public List<string> Changes { get; } = new();

    public DiskCounters? Counters { get; set; }

    public Func<string, CancellationToken, ReadSample?> Sample { get; set; } = (_, _) => new ReadSample(64 << 20, 0.5, true);

    public int Samples { get; private set; }

    public SpeedTest NewSpeeds(VolumeIdentityService volumes) => new(volumes, this, Health, Leases, new UsbLinkService(volumes, this, this), this, this, this, Data, () => Now);

    public VolumeHealthService NewHealth(IDiskVerdict? verdict = null) => new(Volumes, this, this, verdict, Data, () => Now);

    /// <summary>Connects a drive: a letter, a name that is also its identity, and the disk number Windows gives it.</summary>
    public string Connect(string at, string name, int disk, bool external = true, string? volumeName = null)
    {
        SwapQuietly(at, name, disk, external, volumeName);
        return Volumes.Current().Volumes.Single(v => v.Root == at).Id;
    }

    /// <summary>The same without anyone looking yet.</summary>
    public void SwapQuietly(string at, string name, int disk, bool external = true, string? volumeName = null)
    {
        var id = name.PadRight(8, 'x').ToLowerInvariant();
        _drives.RemoveAll(d => d.Root == at);
        _drives.Add(new VolumeObservation(at)
        {
            PartitionId = "gpt:" + id,
            PartitionLength = 1_000_000,
            Serial = Math.Abs(string.GetHashCode(id, StringComparison.Ordinal) % 8999 + 1000) + "-1A2B",
            Label = name,
            VolumeName = volumeName ?? $@"\\?\Volume{{{id}}}\",
            Model = "Generic USB Bridge",
            ReportedSerial = "0000000000000000",
            FileSystem = "NTFS",
            TotalBytes = 999_999,
            IsExternal = external,
            DiskNumber = disk,
        });
        if (!Attached.ContainsKey(disk) || _drives.Count(d => d.DiskNumber == disk) == 1)
        {
            Attached[disk] = new AttachedDisk(disk, $@"\Device\Harddisk{disk}\DR{++_connections}", Now, $@"\Device\RaidPort{disk}");
        }

        _version++;
    }

    public void Disconnect(string at)
    {
        _drives.RemoveAll(d => d.Root == at);
        _version++;
    }

    public void Say(StorageSignal signal, int disk, int times = 1) =>
        Log.InsertRange(0, Enumerable.Range(0, times).Select(_ => new StorageEvent(Now, signal, Attached[disk].Device, null)));

    /// <summary>A disk on a port of the PC, or on a hub plugged into the PC.</summary>
    public void OnUsb(int disk, int port, bool hub = false, int speed = 3, int flags = 3)
    {
        var root = new UsbHubStep("hub-root", "USB Root Hub (USB 3.0)", hub ? 9 : port, true);
        Links[disk] = new UsbLinkReading(true) { Controller = "xHCI", Speed = speed, Flags = flags, Hubs = hub ? new[] { root, new UsbHubStep("hub-desk", "Desk hub", port, false) } : new[] { root } };
    }

    string IVolumeObservationSource.Fingerprint() => _version.ToString(System.Globalization.CultureInfo.InvariantCulture);

    IReadOnlyList<VolumeObservation> IVolumeObservationSource.Observe() => _drives.ToList();

    IReadOnlyList<AttachedDisk> IStorageSignalSource.Disks() => Attached.Values.Where(d => _drives.Any(v => v.DiskNumber == d.Number)).ToList();

    IReadOnlyList<StorageEvent>? IStorageSignalSource.Events(DateTime sinceUtc) => LogReadable ? Log.Where(e => e.TimeUtc >= sinceUtc).ToList() : null;

    string? IStorageSignalSource.DeviceOf(string root) => $@"\Device\HarddiskVolume{(int)root[0]}";

    UsbLinkReading IUsbLinkSource.Read(int diskNumber) => Links.GetValueOrDefault(diskNumber) ?? new UsbLinkReading(false);

    IReadOnlyList<LetterUse> IVolumeFacts.Letters() => _drives.Select(d => new LetterUse(d.Root[0], LetterUseKind.Drive, null)).Concat(OtherLetters).ToList();

    IReadOnlyList<string> IVolumeFacts.MountsOf(string volumeName) =>
        _drives.Where(d => d.VolumeName == volumeName).Select(d => d.Root).Concat(Folders.Where(f => f.Value == volumeName).Select(f => f.Key)).ToList();

    string? IVolumeFacts.WhyProtected(string root) => root == Protected ? "Windows runs from it" : null;

    IReadOnlyList<DriveUser> IVolumeFacts.UsersOf(string root) => Programs.ToList();

    string? IVolumeMounter.Problem => null;

    string? IVolumeMounter.WhyOpen(string root) => _drives.Any(d => d.Root == root) ? OpenFile() : "There is no such drive.";

    string? IVolumeMounter.VolumeAt(string mountPoint) =>
        _drives.FirstOrDefault(d => d.Root.Equals(mountPoint, StringComparison.OrdinalIgnoreCase))?.VolumeName ?? Folders.GetValueOrDefault(mountPoint);

    string? IVolumeMounter.Mount(string mountPoint, string volumeName)
    {
        Changes.Add("mount " + mountPoint);
        if (MountFailure is { } failure && mountPoint != LastUnmounted)
        {
            return failure;
        }

        if (mountPoint.Length > 3)
        {
            Folders[mountPoint] = volumeName;
        }
        else
        {
            _drives.Add(Away! with { Root = mountPoint });
            _version++;
        }

        return null;
    }

    string? IVolumeMounter.Unmount(string mountPoint)
    {
        Changes.Add("unmount " + mountPoint);
        LastUnmounted = mountPoint;
        if (!Folders.Remove(mountPoint))
        {
            Away = _drives.Single(d => d.Root.Equals(mountPoint, StringComparison.OrdinalIgnoreCase));
            _drives.Remove(Away);
            _version++;
        }

        return null;
    }

    private VolumeObservation? Away { get; set; }

    private string? LastUnmounted { get; set; }

    EjectTarget? IDeviceEjector.TargetOf(int diskNumber) => _drives.Any(d => d.DiskNumber == diskNumber && d.IsExternal) ? new EjectTarget("USB Enclosure", new[] { diskNumber }) : null;

    string? IDeviceEjector.Eject(int diskNumber)
    {
        Changes.Add("eject " + diskNumber);
        if (Veto == null)
        {
            _drives.RemoveAll(d => d.DiskNumber == diskNumber);
            _version++;
        }

        return Veto;
    }

    DiskCounters? IDiskCounters.Read(int diskNumber) => Counters;

    ReadSample? IReadSampler.Read(string root, long budgetBytes, IProgress<long>? progress, CancellationToken cancellationToken)
    {
        Samples++;
        return Sample(root, cancellationToken);
    }

    public void Dispose()
    {
        Leases.Dispose();
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // a file is still being closed; the folder is in the temporary folder
        }
    }
}
