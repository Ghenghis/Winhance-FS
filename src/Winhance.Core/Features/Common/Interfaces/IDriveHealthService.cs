using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>How a disk looks to health watch (plan Z16).</summary>
public enum DriveHealthState
{
    /// <summary>Windows does not report the drive's health (a USB bridge, RAID, a virtual disk), and nothing in the
    /// event log points at it. Never read as healthy.</summary>
    Unknown,

    /// <summary>The drive reports itself healthy and nothing worrying was logged.</summary>
    Healthy,

    /// <summary>Worth watching: a few retries or resets, a hot or worn drive. No notice.</summary>
    Watch,

    /// <summary>Signs of failing: the drive predicts failure, bad blocks, errors it could not correct, a damaged file
    /// system. One notice, with what to back up first.</summary>
    Warning,
}

/// <summary>One physical disk as health watch sees it.</summary>
/// <param name="Number">The disk number Windows uses (Disk Management), or <see cref="UnnamedDisk"/> for signs Windows
/// logged without saying which disk.</param>
/// <param name="Name">"Samsung SSD 970 EVO 1TB".</param>
/// <param name="Letters">Drive letters on the disk ("C:", "D:"), possibly none.</param>
/// <param name="State">The verdict.</param>
/// <param name="Signs">Plain-English findings, the most serious first ("the drive itself predicts it will fail
/// (SMART)"); empty for a healthy disk.</param>
public sealed record DriveHealth(
    int Number,
    string Name,
    IReadOnlyList<string> Letters,
    DriveHealthState State,
    IReadOnlyList<string> Signs)
{
    /// <summary>The number of the entry that collects signs Windows logged without naming a disk.</summary>
    public const int UnnamedDisk = -1;

    /// <summary>The drive's serial number, when Windows reports one.</summary>
    public string? Serial { get; init; }

    /// <summary>The finding in a few words for a one-line summary ("4 bad blocks", "USB bridge hides SMART"); null
    /// for a healthy disk.</summary>
    public string? Short { get; init; }

    /// <summary>What the disk does, to follow its name in a sentence ("predicts it will fail"); null unless the
    /// state is <see cref="DriveHealthState.Warning"/> or <see cref="DriveHealthState.Watch"/>.</summary>
    public string? Headline { get; init; }

    /// <summary>The drive's temperature in Celsius, when it reports one.</summary>
    public int? Temperature { get; init; }

    /// <summary>"Disk 1 (D:, E:)", "Disk 2", or "Unnamed disk".</summary>
    public string Label => (Number == UnnamedDisk ? "Unnamed disk" : $"Disk {Number}")
        + (Letters.Count > 0 ? $" ({string.Join(", ", Letters)})" : string.Empty);
}

/// <summary>The result of one health check: every disk, and when it was checked (UTC).</summary>
public sealed record DriveHealthReport(IReadOnlyList<DriveHealth> Disks, DateTime? Checked)
{
    /// <summary>Before the first check.</summary>
    public static DriveHealthReport Empty { get; } = new(Array.Empty<DriveHealth>(), null);
}

/// <summary>
/// Health watch (plan Z16): drive SMART warnings, file-system errors and failing-drive signs in the event log, read
/// every few hours in the background, raise one clear note with what to back up first. Windows reports drive failure
/// late or not at all. Read-only: it never changes anything on a disk.
/// </summary>
public interface IDriveHealthService
{
    /// <summary>The last check; <see cref="DriveHealthReport.Empty"/> before the first.</summary>
    DriveHealthReport Current { get; }

    /// <summary>Raised after each check (on a worker thread).</summary>
    event EventHandler? Changed;

    /// <summary>Checks every disk now (a few WMI calls and an event log query).</summary>
    Task<DriveHealthReport> CheckNowAsync(CancellationToken cancellationToken = default);
}
