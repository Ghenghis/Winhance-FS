using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>What Windows says about one physical disk; null where it would not say (VMs, USB bridges, RAID).</summary>
/// <param name="Number">The disk number (Disk Management).</param>
/// <param name="Name">The drive's model name.</param>
public sealed record DiskReading(int Number, string Name)
{
    public string? Serial { get; init; }

    /// <summary>MSFT_PhysicalDisk.MediaType: 3 HDD, 4 SSD, 5 SCM, 0 unspecified.</summary>
    public int? MediaType { get; init; }

    /// <summary>MSFT_PhysicalDisk.BusType: 7 USB, 8 RAID, 11 SATA, 14 Virtual, 15 File Backed Virtual,
    /// 16 Storage Spaces, 17 NVMe, ...</summary>
    public int? BusType { get; init; }

    /// <summary>Drive letters on the disk ("C:").</summary>
    public IReadOnlyList<string> Letters { get; init; } = Array.Empty<string>();

    /// <summary>MSFT_PhysicalDisk.HealthStatus: 0 Healthy, 1 Warning, 2 Unhealthy, 5 Unknown.</summary>
    public int? HealthStatus { get; init; }

    /// <summary>MSFT_PhysicalDisk.OperationalStatus codes (2 OK, 5 Predictive Failure, 0xD004 Failed Media, ...).</summary>
    public IReadOnlyList<int> OperationalStatus { get; init; } = Array.Empty<int>();

    /// <summary>MSStorageDriverFailurePredictStatus.PredictFailure: the drive's own SMART verdict.</summary>
    public bool? PredictFailure { get; init; }

    /// <summary>MSFT_StorageReliabilityCounter, Celsius.</summary>
    public int? Temperature { get; init; }

    /// <summary>The highest temperature the drive is made for, Celsius.</summary>
    public int? TemperatureMax { get; init; }

    /// <summary>Wear in percent; 100 is the drive's estimated wear limit.</summary>
    public int? Wear { get; init; }

    public long? ReadErrorsUncorrected { get; init; }

    public long? WriteErrorsUncorrected { get; init; }

    public long? PowerOnHours { get; init; }
}

/// <summary>A fixed volume: its letter ("C:"), its disk, and whether its file system is marked for repair.</summary>
public sealed record VolumeReading(string Letter, int? Disk, bool? Dirty);

/// <summary>One System event log entry that may be a sign of a failing drive.</summary>
/// <param name="Provider">"disk", "Ntfs", "Microsoft-Windows-Ntfs", "volmgr", "storahci", "stornvme".</param>
/// <param name="Id">The event id.</param>
/// <param name="Time">When it was logged (UTC).</param>
/// <param name="Disk">The disk it names (<c>\Device\Harddisk1\DR1</c>), or null.</param>
/// <param name="Letter">The volume it names ("D:"), or null.</param>
public sealed record HealthEvent(string Provider, int Id, DateTime Time, int? Disk, string? Letter);

/// <summary>Everything one check read.</summary>
public sealed record DriveHealthInputs(
    IReadOnlyList<DiskReading> Disks,
    IReadOnlyList<VolumeReading> Volumes,
    IReadOnlyList<HealthEvent> Events)
{
    public static DriveHealthInputs Empty { get; } =
        new(Array.Empty<DiskReading>(), Array.Empty<VolumeReading>(), Array.Empty<HealthEvent>());

    /// <summary>What could not be read, for the log ("SMART: not supported").</summary>
    public IReadOnlyList<string> Problems { get; init; } = Array.Empty<string>();
}

/// <summary>A folder worth backing up, with its size when it could be measured.</summary>
public sealed record BackupCandidate(string Name, string Path, long? Size);

/// <summary>
/// Health watch's rules (plan Z16), pure so they can be tested without WMI: which signs make a disk worth watching
/// and which mean it may fail, and what to back up first.
/// </summary>
public static class DriveHealthRules
{
    /// <summary>Events further back than this are not counted.</summary>
    public static readonly TimeSpan EventWindow = TimeSpan.FromDays(7);

    /// <summary>Retries, resets, controller and paging errors together from this many on make a warning; fewer only
    /// a watch.</summary>
    public const int ManyRetries = 10;

    /// <summary>The known folders, in the order to back them up.</summary>
    public static readonly IReadOnlyList<string> KnownFolderOrder =
        new[] { "Documents", "Desktop", "Pictures", "Videos", "Music", "Downloads" };

    /// <summary>Top-level folders that are Windows or programs, never suggested for a backup.</summary>
    public static readonly IReadOnlySet<string> SystemFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information",
        "Recovery", "$WinREAgent", "Config.Msi", "PerfLogs", "Boot", "$SysReset", "$Windows.~BT", "$Windows.~WS",
        "Windows.old", "OneDriveTemp", "MSOCache",
    };

    private const int OpPredictiveFailure = 5;

    /// <summary>OperationalStatus codes that mean the drive is failing.</summary>
    private static readonly Dictionary<int, string> FailingStatus = new()
    {
        [6] = "Error",
        [7] = "Non-recoverable error",
        [0xD004] = "Failed media",
        [0xD007] = "I/O error",
        [0xD018] = "Device hardware error",
        [0xD019] = "Not usable",
        [0xD025] = "Threshold exceeded",
    };

    /// <summary>OperationalStatus codes worth watching.</summary>
    private static readonly Dictionary<int, string> WatchStatus = new()
    {
        [3] = "Degraded",
        [13] = "Lost communication",
        [0xD01A] = "Transient error",
        [0xD026] = "Abnormal latency",
    };

    private enum EventKind
    {
        Other,
        BadBlock,
        ControllerError,
        PagingError,
        Retry,
        Reset,
        Corrupt,
        NeedsRepair,
        LogTrouble,
        DumpError,
    }

    private sealed record Sign(DriveHealthState Level, string Text, string Short, string Headline);

    /// <summary>Every disk's verdict: each event is counted on the disk it names (or the disk of the volume it
    /// names); events that name no disk present now go to one <see cref="DriveHealth.UnnamedDisk"/> entry, which is
    /// never more than a watch (nothing to back up can be named). Disks are in number order.</summary>
    public static DriveHealthReport Build(DriveHealthInputs inputs, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        var since = utcNow - EventWindow;
        var events = inputs.Events.Where(e => e.Time >= since && KindOf(e) != EventKind.Other).ToList();
        var diskOfLetter = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in inputs.Volumes.Where(v => v.Disk != null))
        {
            diskOfLetter[NormalLetter(v.Letter)] = v.Disk!.Value;
        }

        foreach (var d in inputs.Disks)
        {
            foreach (var l in d.Letters)
            {
                diskOfLetter.TryAdd(NormalLetter(l), d.Number);
            }
        }

        var present = inputs.Disks.Select(d => d.Number).ToHashSet();
        var byDisk = new Dictionary<int, List<HealthEvent>>();
        var unnamed = new List<HealthEvent>();
        foreach (var e in events)
        {
            int? disk = e.Disk ?? (e.Letter != null && diskOfLetter.TryGetValue(NormalLetter(e.Letter), out var n) ? n : null);
            if (disk is { } number && present.Contains(number))
            {
                (byDisk.TryGetValue(number, out var list) ? list : byDisk[number] = new List<HealthEvent>()).Add(e);
            }
            else if (disk == null)
            {
                // A disk that is no longer attached (a USB stick, a mounted image) is left out: its number may belong
                // to another disk now.
                unnamed.Add(e);
            }
        }

        var disks = inputs.Disks
            .OrderBy(d => d.Number)
            .Select(d => Classify(
                d,
                inputs.Volumes.Where(v => v.Disk == d.Number || (v.Disk == null && d.Letters.Contains(NormalLetter(v.Letter), StringComparer.OrdinalIgnoreCase))).ToList(),
                byDisk.TryGetValue(d.Number, out var list) ? list : Array.Empty<HealthEvent>()))
            .ToList();
        if (unnamed.Count > 0)
        {
            disks.Add(ClassifyUnnamed(unnamed));
        }

        return new DriveHealthReport(disks, utcNow);
    }

    /// <summary>One disk's verdict from what Windows reports about it, its volumes, and the events on it.</summary>
    public static DriveHealth Classify(DiskReading disk, IReadOnlyList<VolumeReading> volumes, IReadOnlyList<HealthEvent> events)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(volumes);
        ArgumentNullException.ThrowIfNull(events);
        var signs = new List<Sign>();
        AddDriveSigns(disk, signs);
        AddEventSigns(events, volumes, signs, thisDisk: true);
        foreach (var v in volumes.Where(v => v.Dirty == true).OrderBy(v => v.Letter, StringComparer.OrdinalIgnoreCase))
        {
            var letter = NormalLetter(v.Letter);
            signs.Add(new Sign(
                DriveHealthState.Warning,
                $"the file system on {letter} needs repair; Windows will check it at the next start",
                $"{letter} needs repair",
                $"needs a file system repair on {letter}"));
        }

        var letters = disk.Letters.Select(NormalLetter).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(l => l, StringComparer.OrdinalIgnoreCase).ToList();
        var known = disk.HealthStatus is 0 or 1 or 2 || disk.PredictFailure != null;
        return Verdict(disk.Number, disk.Name, letters, signs, known, UnknownReason(disk.BusType)) with
        {
            Serial = string.IsNullOrWhiteSpace(disk.Serial) ? null : disk.Serial.Trim(),
            Temperature = disk.Temperature is > 0 ? disk.Temperature : null,
        };
    }

    /// <summary>Signs Windows logged without naming a disk: at most a watch.</summary>
    private static DriveHealth ClassifyUnnamed(IReadOnlyList<HealthEvent> events)
    {
        var signs = new List<Sign>();
        AddEventSigns(events, Array.Empty<VolumeReading>(), signs, thisDisk: false);
        signs = signs.Select(s => s.Level == DriveHealthState.Warning ? s with { Level = DriveHealthState.Watch } : s).ToList();
        return Verdict(DriveHealth.UnnamedDisk, "A disk Windows did not name", Array.Empty<string>(), signs, known: false, "Windows did not name the disk");
    }

    private static DriveHealth Verdict(int number, string name, IReadOnlyList<string> letters, List<Sign> signs, bool known, string unknownReason)
    {
        var ordered = signs.OrderByDescending(s => s.Level).ToList();
        var state = ordered.Count > 0 ? ordered[0].Level : known ? DriveHealthState.Healthy : DriveHealthState.Unknown;
        if (state == DriveHealthState.Unknown)
        {
            return new DriveHealth(number, name, letters, state, new[] { $"its health cannot be read: {unknownReason}" })
            {
                Short = unknownReason,
            };
        }

        return new DriveHealth(number, name, letters, state, ordered.Select(s => s.Text).ToList())
        {
            Short = ordered.Count > 0 ? ordered[0].Short : null,
            Headline = ordered.Count > 0 ? ordered[0].Headline : null,
        };
    }

    /// <summary>What hides the drive's health ("USB bridge hides SMART").</summary>
    internal static string UnknownReason(int? busType) => busType switch
    {
        7 => "USB bridge hides SMART",
        8 => "RAID controller hides SMART",
        14 or 15 => "virtual disk has no SMART",
        16 => "Storage Spaces hides SMART",
        _ => "Windows does not report it",
    };

    private static void AddDriveSigns(DiskReading disk, List<Sign> signs)
    {
        var predicts = disk.PredictFailure == true || disk.OperationalStatus.Contains(OpPredictiveFailure);
        if (predicts)
        {
            signs.Add(new Sign(DriveHealthState.Warning, "the drive itself predicts it will fail (SMART)", "SMART predicts failure", "predicts it will fail"));
        }

        if (disk.HealthStatus == 2)
        {
            signs.Add(new Sign(DriveHealthState.Warning, "Windows rates the drive as unhealthy", "unhealthy", "is rated unhealthy by Windows"));
        }
        else if (disk.HealthStatus == 1 && !predicts)
        {
            signs.Add(new Sign(DriveHealthState.Warning, "Windows gives the drive a health warning", "health warning", "has a health warning from Windows"));
        }

        foreach (var code in disk.OperationalStatus.Distinct())
        {
            if (FailingStatus.TryGetValue(code, out var failing))
            {
                signs.Add(new Sign(DriveHealthState.Warning, $"Windows reports the drive's state as \"{failing}\"", failing.ToLowerInvariant(), $"is reported as \"{failing}\" by Windows"));
            }
            else if (WatchStatus.TryGetValue(code, out var watch))
            {
                signs.Add(new Sign(DriveHealthState.Watch, $"Windows reports the drive's state as \"{watch}\"", watch.ToLowerInvariant(), $"is reported as \"{watch}\" by Windows"));
            }
        }

        var uncorrected = (disk.ReadErrorsUncorrected ?? 0) + (disk.WriteErrorsUncorrected ?? 0);
        if (uncorrected > 0)
        {
            signs.Add(new Sign(
                DriveHealthState.Warning,
                $"the drive reported {Count(uncorrected, "read or write error")} it could not correct",
                $"{Count(uncorrected, "uncorrected error")}",
                "could not correct some of its errors"));
        }

        if (disk.Wear is { } wear and >= 90)
        {
            signs.Add(wear >= 100
                ? new Sign(DriveHealthState.Warning, $"the drive has reached its wear limit ({wear} % worn)", "worn out", "is worn out")
                : new Sign(DriveHealthState.Watch, $"the drive is {wear} % worn", $"{wear} % worn", "is nearly worn out"));
        }

        if (disk.Temperature is { } t and > 0 && t >= HotAt(disk))
        {
            signs.Add(new Sign(DriveHealthState.Watch, $"the drive is hot ({t} °C)", $"hot, {t} °C", "is running hot"));
        }
    }

    /// <summary>Hot: at the drive's own limit, or 55 °C for a hard disk and 75 °C for others, whichever is lower.</summary>
    private static int HotAt(DiskReading disk)
    {
        var usual = disk.MediaType == 3 ? 55 : 75;
        return disk.TemperatureMax is { } max and > 0 ? Math.Min(max, usual) : usual;
    }

    private static void AddEventSigns(IReadOnlyList<HealthEvent> events, IReadOnlyList<VolumeReading> volumes, List<Sign> signs, bool thisDisk)
    {
        var where = thisDisk ? "on this disk" : "on a disk it did not name";
        int Of(EventKind kind) => events.Count(e => KindOf(e) == kind);

        var badBlocks = Of(EventKind.BadBlock);
        if (badBlocks > 0)
        {
            signs.Add(new Sign(
                DriveHealthState.Warning,
                $"Windows logged {Count(badBlocks, "bad block")} {where} in the last 7 days",
                Count(badBlocks, "bad block"),
                $"has {Count(badBlocks, "bad block")}"));
        }

        var retries = Of(EventKind.Retry);
        var resets = Of(EventKind.Reset);
        var controller = Of(EventKind.ControllerError);
        var paging = Of(EventKind.PagingError);
        var level = retries + resets + controller + paging >= ManyRetries ? DriveHealthState.Warning : DriveHealthState.Watch;
        var headline = level == DriveHealthState.Warning ? "needed many retries and resets" : "needed a few retries";
        var subject = thisDisk ? "the disk" : "a disk";
        if (retries > 0)
        {
            signs.Add(new Sign(level, $"Windows had to retry reading or writing {Times(retries)} {where} in the last 7 days", Count(retries, "retry", "retries"), headline));
        }

        if (resets > 0)
        {
            signs.Add(new Sign(level, $"the disk controller reset {subject} {Times(resets)} in the last 7 days", Count(resets, "reset"), headline));
        }

        if (controller > 0)
        {
            signs.Add(new Sign(level, $"Windows logged {Count(controller, "controller error")} {where} in the last 7 days", Count(controller, "controller error"), headline));
        }

        if (paging > 0)
        {
            signs.Add(new Sign(level, $"Windows hit {Count(paging, "error")} paging memory {where} in the last 7 days", Count(paging, "paging error"), headline));
        }

        var dirty = volumes.Where(v => v.Dirty == true).Select(v => NormalLetter(v.Letter)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var group in events.Where(e => KindOf(e) is EventKind.Corrupt or EventKind.NeedsRepair or EventKind.LogTrouble)
                     .GroupBy(e => (Kind: KindOf(e), Letter: e.Letter == null ? null : NormalLetter(e.Letter)))
                     .OrderBy(g => g.Key.Letter, StringComparer.OrdinalIgnoreCase))
        {
            var on = group.Key.Letter ?? (thisDisk ? "this disk" : "a disk Windows did not name");
            var n = group.Count();
            switch (group.Key.Kind)
            {
                case EventKind.Corrupt:
                    signs.Add(new Sign(
                        DriveHealthState.Warning,
                        $"the file system on {on} is damaged (Windows logged it {Times(n)} in the last 7 days)",
                        $"file system on {on} damaged",
                        $"has a damaged file system on {on}"));
                    break;
                case EventKind.NeedsRepair when group.Key.Letter == null || !dirty.Contains(group.Key.Letter):
                    signs.Add(new Sign(
                        DriveHealthState.Warning,
                        $"the file system on {on} needs repair (Windows logged it {Times(n)} in the last 7 days)",
                        $"{on} needs repair",
                        $"needs a file system repair on {on}"));
                    break;
                case EventKind.LogTrouble:
                    signs.Add(new Sign(
                        DriveHealthState.Watch,
                        $"the file system on {on} could not write its log {Times(n)} in the last 7 days",
                        $"{on} log trouble",
                        $"had file system log trouble on {on}"));
                    break;
            }
        }

        var dumps = Of(EventKind.DumpError);
        if (dumps > 0)
        {
            signs.Add(new Sign(
                DriveHealthState.Watch,
                $"Windows could not write a crash dump {Times(dumps)} in the last 7 days",
                "crash dump failed",
                "could not take a crash dump"));
        }
    }

    private static EventKind KindOf(HealthEvent e)
    {
        var p = e.Provider ?? string.Empty;
        if (p.Equals("disk", StringComparison.OrdinalIgnoreCase))
        {
            return e.Id switch
            {
                7 => EventKind.BadBlock,
                11 => EventKind.ControllerError,
                51 => EventKind.PagingError,
                153 => EventKind.Retry,
                _ => EventKind.Other,
            };
        }

        if (p.Equals("Ntfs", StringComparison.OrdinalIgnoreCase) || p.Equals("Microsoft-Windows-Ntfs", StringComparison.OrdinalIgnoreCase))
        {
            return e.Id switch
            {
                55 => EventKind.Corrupt,
                98 => EventKind.NeedsRepair,
                137 or 140 => EventKind.LogTrouble,
                _ => EventKind.Other,
            };
        }

        if (p.Equals("volmgr", StringComparison.OrdinalIgnoreCase))
        {
            return e.Id == 161 ? EventKind.DumpError : EventKind.Other;
        }

        if (p.Equals("storahci", StringComparison.OrdinalIgnoreCase) || p.Equals("stornvme", StringComparison.OrdinalIgnoreCase))
        {
            return e.Id == 129 ? EventKind.Reset : EventKind.Other;
        }

        return EventKind.Other;
    }

    /// <summary>
    /// What to back up first from a failing disk: the user's known folders on it in the order Documents, Desktop,
    /// Pictures, Videos, Music, Downloads; for a disk without them, its largest top-level folders other than Windows
    /// and programs (size unknown last). At most <paramref name="max"/>.
    /// </summary>
    /// <param name="letters">The disk's letters ("C:").</param>
    /// <param name="knownFolders">Known folders, named as in <see cref="KnownFolderOrder"/>, wherever they are.</param>
    /// <param name="topLevelFolders">Top-level folders of the disk's volumes (used when no known folder is on it).</param>
    public static IReadOnlyList<BackupCandidate> BackupOrder(
        IReadOnlyList<string> letters,
        IReadOnlyList<BackupCandidate> knownFolders,
        IReadOnlyList<BackupCandidate> topLevelFolders,
        int max = 6)
    {
        ArgumentNullException.ThrowIfNull(letters);
        ArgumentNullException.ThrowIfNull(knownFolders);
        ArgumentNullException.ThrowIfNull(topLevelFolders);
        var on = letters.Select(NormalLetter).ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool OnDisk(string path) => LetterOf(path) is { } l && on.Contains(l);

        var known = knownFolders
            .Where(k => OnDisk(k.Path))
            .Select(k => (Folder: k, Rank: IndexOf(KnownFolderOrder, k.Name)))
            .Where(k => k.Rank >= 0)
            .OrderBy(k => k.Rank)
            .Select(k => k.Folder)
            .DistinctBy(k => k.Path.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();
        if (known.Count > 0)
        {
            return known;
        }

        return topLevelFolders
            .Where(f => OnDisk(f.Path) && !SystemFolders.Contains(System.IO.Path.GetFileName(f.Path.TrimEnd('\\'))))
            .OrderBy(f => f.Size == null)
            .ThenByDescending(f => f.Size ?? 0)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(max)
            .ToList();
    }

    /// <summary>"Documents (12 GB), Desktop (2 GB), Pictures (size unknown)".</summary>
    public static string BackupText(IReadOnlyList<BackupCandidate> folders) =>
        string.Join(", ", folders.Select(f => $"{f.Name} ({(f.Size is { } s ? SpaceWatchService.Size(s) : "size unknown")})"));

    /// <summary>The note for a failing disk: the disk and its letters, what is wrong, and what to back up first.</summary>
    public static Notice FailingNotice(DriveHealth disk, IReadOnlyList<BackupCandidate> backUpFirst)
    {
        ArgumentNullException.ThrowIfNull(disk);
        ArgumentNullException.ThrowIfNull(backUpFirst);
        var letters = disk.Letters.Count > 0 ? $" ({string.Join(", ", disk.Letters)})" : string.Empty;
        var message = $"Disk '{disk.Name}'{letters} {disk.Headline ?? "shows signs of failing"}.";
        // The headline already says what the SMART sign says.
        var more = disk.Signs.Where((sign, i) => !(i == 0 && sign.StartsWith("the drive itself predicts", StringComparison.Ordinal))).ToList();
        if (more.Count > 0)
        {
            message += " " + Capital(string.Join("; ", more)) + ".";
        }

        message += backUpFirst.Count > 0
            ? $" Back up first: {BackupText(backUpFirst)}."
            : disk.Letters.Count > 0
                ? $" Back up what you keep on {string.Join(", ", disk.Letters)} soon."
                : " Back up what you keep on it soon.";
        var title = $"{(disk.Letters.Count > 0 ? string.Join(", ", disk.Letters) : disk.Name)} may be failing";
        return new Notice(NoticeKind.DriveFailing, title, message, TimeSpan.Zero)
        {
            OpenPath = backUpFirst.Count > 0 ? backUpFirst[0].Path : disk.Letters.Count > 0 ? disk.Letters[0] + "\\" : null,
        };
    }

    /// <summary>One line for the Automatic page: "3 disks healthy", "Disk 1 (D:): warning, 4 bad blocks",
    /// "2 healthy, 1 unknown (USB bridge hides SMART)".</summary>
    public static string Summary(DriveHealthReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Disks.Count == 0)
        {
            return "No disks could be read";
        }

        var parts = report.Disks
            .Where(d => d.State is DriveHealthState.Warning or DriveHealthState.Watch)
            .OrderByDescending(d => d.State)
            .Select(d => $"{d.Label}: {(d.State == DriveHealthState.Warning ? "warning" : "watch")}, {d.Short}")
            .ToList();
        var healthy = report.Disks.Count(d => d.State == DriveHealthState.Healthy);
        var unknown = report.Disks.Where(d => d.State == DriveHealthState.Unknown).ToList();
        if (parts.Count == 0 && unknown.Count == 0)
        {
            return healthy == 1 ? "1 disk healthy" : $"{healthy} disks healthy";
        }

        var counts = new List<string>();
        if (healthy > 0)
        {
            counts.Add($"{healthy} healthy");
        }

        if (unknown.Count > 0)
        {
            var reasons = unknown.Select(u => u.Short).Distinct().ToList();
            counts.Add($"{unknown.Count} unknown" + (reasons.Count == 1 ? $" ({reasons[0]})" : string.Empty));
        }

        if (counts.Count > 0)
        {
            parts.Add(string.Join(", ", counts));
        }

        return string.Join("; ", parts);
    }

    /// <summary>Who the notice and the 3-day memory are for: the serial number, or the name and number.</summary>
    public static string DiskKey(DriveHealth disk) =>
        disk.Serial is { Length: > 0 } serial ? "serial:" + serial : $"disk:{disk.Name}#{disk.Number}";

    /// <summary>"C:" from "c", "C:", "C:\", or "C:\Users".</summary>
    internal static string NormalLetter(string letter) =>
        letter.Length >= 1 && char.IsLetter(letter[0]) ? char.ToUpperInvariant(letter[0]) + ":" : letter;

    private static string? LetterOf(string path) =>
        path.Length >= 2 && path[1] == ':' && char.IsLetter(path[0]) ? NormalLetter(path) : null;

    private static int IndexOf(IReadOnlyList<string> list, string name)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (string.Equals(list[i], name, StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return -1;
    }

    private static string Count(long n, string singular, string? plural = null) =>
        $"{n.ToString(CultureInfo.InvariantCulture)} {(n == 1 ? singular : plural ?? singular + "s")}";

    private static string Times(int n) => n == 1 ? "once" : n == 2 ? "twice" : $"{n} times";

    private static string Capital(string text) =>
        text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;
}
