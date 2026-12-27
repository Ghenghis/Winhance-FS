using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>
/// Ejects an external drive (agent contract WF-27). What uses it is listed first, and anything that reads, writes or
/// builds on it now blocks it. Windows then asks every program; when one says no, the drive stays as it was.
/// </summary>
public sealed class EjectOperation(IVolumeIdentityService volumes, IVolumeObservationSource drives, IDriveUsers users, IVolumeFacts facts, IDeviceEjector ejector, IRepairPlans plans) : IRepairOperation
{
    public const string OperationName = "eject";

    /// <summary>How long Windows gets to take the drive away after it agreed.</summary>
    internal static readonly TimeSpan Leave = TimeSpan.FromSeconds(5);

    public string Name => OperationName;

    public string Title => "Eject a drive safely";

    public bool OnByDefault => false;

    /// <summary>Makes the plan to eject a drive, or says what is in the way.</summary>
    public DriveProposal Plan(string volumeId)
    {
        if (PlannedDrive.Find(volumes, drives, volumeId) is not { } drive)
        {
            return new DriveProposal("offline", "The drive is not connected.");
        }

        if (Blocker(drive) is { } blocked)
        {
            return new DriveProposal(blocked.Code, blocked.Reason);
        }

        var target = ejector.TargetOf(drive.Seen.DiskNumber!.Value)!;
        var together = Together(target);
        var notes = together.SelectMany(v => users.Of(v.Volume.Id)).Where(u => !u.InUseNow).Select(u => $"Not available while it is unplugged: {u.Name}")
            .Append("Windows asks every program with an open file. If one says no, the drive stays connected.").ToList();
        if (LeaveTogether(together) is { } more)
        {
            notes.Insert(0, more);
        }

        var step = Words(drive) with { Data = new Dictionary<string, string> { [PlannedDrive.VolumeKey] = volumeId } };
        return new DriveProposal("ready", "Nothing known uses the drive.", plans.Save(Name, $"Eject {Describe(drive)}", new[] { step }, p => p with { Volumes = drive.AsPlanVolumes(), Notes = notes, Reversible = false }));
    }

    public string? Check(RepairPlan plan, RepairStep step)
    {
        if (PlannedDrive.Of(Name, volumes, drives, plan, step, out var problem) is not { } drive)
        {
            return problem;
        }

        if (plan.Reversible || !step.ReadsLike(Words(drive)))
        {
            return RepairStep.Unlike;
        }

        // Another drive can have joined it since: the user agreed to those that were named.
        return Blocker(drive)?.Reason
            ?? (LeaveTogether(Together(ejector.TargetOf(drive.Seen.DiskNumber!.Value)!)) is { } more && !plan.Notes.Contains(more) ? $"{more} The plan did not say so. Prepare it again." : null);
    }

    public async Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        if (Check(plan, step) is { } problem)
        {
            return RepairStepResult.Refused(problem);
        }

        var drive = PlannedDrive.Of(Name, volumes, drives, plan, step, out _);
        if (drive?.Seen.DiskNumber is not { } disk)
        {
            return RepairStepResult.Refused("The drive is not connected.");
        }

        if (ejector.Eject(disk) is { } veto)
        {
            return RepairStepResult.Refused($"{veto} The drive is still connected; do not unplug it yet.");
        }

        for (var waited = TimeSpan.Zero; waited < Leave; waited += TimeSpan.FromMilliseconds(250))
        {
            if (volumes.Current().Volumes.FirstOrDefault(v => v.Id == drive.Volume.Id) is not { IsOnline: true })
            {
                return RepairStepResult.Done;
            }

            await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
        }

        return RepairStepResult.Refused("Windows agreed, but the drive is still there. Do not unplug it yet.");
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) =>
        Task.FromResult(RepairStepResult.Refused("Plug the drive in again to use it."));

    /// <summary>What keeps the drive from being ejected now; null when nothing known does.</summary>
    private (string Code, string Reason)? Blocker(PlannedDrive drive)
    {
        if (facts.WhyProtected(drive.Root) is { } protectedBy)
        {
            return ("refused", $"{Describe(drive)} cannot be ejected: {protectedBy}.");
        }

        if (drive.Seen.DiskNumber is not { } disk || ejector.TargetOf(disk) is not { } target)
        {
            return ("refused", $"Windows does not call {Describe(drive)} removable.");
        }

        foreach (var other in Together(target))
        {
            if (other.Volume.Id != drive.Volume.Id && facts.WhyProtected(other.Root) is { } why)
            {
                return ("refused", $"{Describe(other)} would leave with it, and {why}.");
            }

            var busy = users.Of(other.Volume.Id).Where(u => u.InUseNow).ToList();
            if (busy.Count > 0)
            {
                return (busy.Any(u => u.Kind == DriveUserKind.Writing) ? "block_writing" : "block_in_use", $"{Describe(other)} is in use: {string.Join(", ", busy.Take(5).Select(Describe))}{(busy.Count > 5 ? $" and {busy.Count - 5} more" : string.Empty)}. Let them finish or close them first.");
            }
        }

        return null;
    }

    /// <summary>The drives on the disks that leave together.</summary>
    private List<PlannedDrive> Together(EjectTarget target)
    {
        var seen = drives.Observe();
        return volumes.Current().Volumes.Where(v => v.IsOnline)
            .Select(v => (Volume: v, Seen: seen.FirstOrDefault(m => string.Equals(m.Root, v.Root, StringComparison.OrdinalIgnoreCase))))
            .Where(v => v.Seen?.DiskNumber is { } n && target.Disks.Contains(n))
            .Select(v => new PlannedDrive(v.Volume, v.Seen!))
            .ToList();
    }

    private static string? LeaveTogether(IReadOnlyList<PlannedDrive> together) =>
        together.Count > 1 ? $"These leave together: {string.Join(", ", together.Select(Describe))}." : null;

    private static RepairStep Words(PlannedDrive drive) => new("eject", Describe(drive), "connected", "ejected");

    private static string Describe(PlannedDrive drive) => $"{drive.Volume.DisplayName} ({drive.Root})";

    private static string Describe(DriveUser user) => user.Kind switch
    {
        DriveUserKind.Writing => $"{user.Name} (writing)",
        DriveUserKind.Reading => $"{user.Name} (reading)",
        DriveUserKind.Building => $"{user.Name} (building)",
        DriveUserKind.Service => $"{user.Name} (a service)",
        _ => user.Name,
    };
}
