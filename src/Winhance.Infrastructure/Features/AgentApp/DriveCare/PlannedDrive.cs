using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.DriveCare;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>What the page gets when it asks for a change: a plan to approve, or why there is none.</summary>
/// <param name="Code">E.g. <c>ready</c>, <c>block_in_use</c>, <c>preview_only</c>.</param>
public sealed record DriveProposal(string Code, string Reason, RepairPlan? Plan = null);

/// <summary>A connected drive with what Windows reports about it now.</summary>
internal sealed record PlannedDrive(KnownVolume Volume, VolumeObservation Seen)
{
    /// <summary>The keys every drive step has.</summary>
    public const string VolumeKey = "volume";
    public const string NameKey = "volumeName";

    public string Root => Volume.Root!;

    /// <summary>Finds a connected drive.</summary>
    public static PlannedDrive? Find(IVolumeIdentityService volumes, IVolumeObservationSource drives, string? volumeId)
    {
        var volume = volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId);
        var seen = volume?.Root == null ? null : drives.Observe().FirstOrDefault(m => DrivePaths.SameRoot(m.Root, volume.Root));
        return seen == null ? null : new PlannedDrive(volume!, seen);
    }

    /// <summary>The drive a step was planned for: only while it is the same attachment, and only when the plan says so itself.</summary>
    public static PlannedDrive? Of(string operation, IVolumeIdentityService volumes, IVolumeObservationSource drives, RepairPlan plan, RepairStep step, out string? problem)
    {
        problem = null;
        if (AgentSwitch.IsOff(operation))
        {
            problem = "This kind of change is turned off on this PC.";
            return null;
        }

        if (plan.Operation != operation || !step.Data.TryGetValue(VolumeKey, out var id) || !plan.Volumes.TryGetValue(id, out var generation))
        {
            problem = "The plan does not say which drive it is for.";
            return null;
        }

        var drive = Find(volumes, drives, id);
        if (drive == null)
        {
            problem = "The drive is not connected.";
        }
        else if (drive.Volume.Generation != generation)
        {
            problem = "The drive was unplugged or moved since the plan was made. Prepare it again.";
        }

        return problem == null ? drive : null;
    }

    public IReadOnlyDictionary<string, int> AsPlanVolumes() => new Dictionary<string, int>(StringComparer.Ordinal) { [Volume.Id] = Volume.Generation };
}
