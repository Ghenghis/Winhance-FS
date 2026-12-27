using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.DriveCare;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>
/// Gives an enrolled drive its preferred letter back (agent contract WF-33): only a letter nothing has and Windows keeps
/// for no other drive, only for a certain, healthy, idle data drive. Another drive is never moved to make room. Windows
/// takes a letter away while files are open under it, so it is asked for open files right before.
/// </summary>
public sealed class RestoreLetterOperation(IVolumeIdentityService volumes, IVolumeObservationSource drives, IVolumeHealth health, IDriveUsers users, IVolumeFacts facts, IVolumeMounter mounter, DriveCareSettings settings, IRepairPlans plans) : IRepairOperation
{
    public const string OperationName = "restore_letter";

    private const string From = "from";
    private const string To = "to";

    public string Name => OperationName;

    public string Title => "Give a drive its letter back";

    public bool OnByDefault => false;

    /// <summary>Makes the plan for an enrolled drive, or says why not (<see cref="DriveRules.Letter"/>). A drive that is not
    /// enrolled only gets a preview for <paramref name="previewLetter"/>.</summary>
    public DriveProposal Plan(string volumeId, char previewLetter = '\0')
    {
        if (PlannedDrive.Find(volumes, drives, volumeId) is not { } drive)
        {
            return new DriveProposal("offline", "The drive is not connected.");
        }

        var letter = settings.Enrolment(volumeId)?.Letter ?? previewLetter;
        if (letter == '\0')
        {
            return new DriveProposal("preview_only", "Choose a letter and press \"Keep this letter\" first.");
        }

        if (DrivePaths.SameRoot(drive.Root, $"{letter}:"))
        {
            return new DriveProposal("nothing_to_do", $"{drive.Volume.DisplayName} already has the letter {letter}:.");
        }

        var (code, reason) = Judge(drive, letter);
        if (code != "eligible_for_local_policy")
        {
            return new DriveProposal(code, reason);
        }

        var step = Words(drive, letter) with
        {
            Data = new Dictionary<string, string>
            {
                [PlannedDrive.VolumeKey] = volumeId,
                [PlannedDrive.NameKey] = drive.Seen.VolumeName ?? string.Empty,
                [From] = drive.Root,
                [To] = $@"{letter}:\",
            },
        };
        return new DriveProposal(code, reason, plans.Save(Name, $"{drive.Volume.DisplayName}: {drive.Root.TrimEnd('\\')} becomes {letter}:", new[] { step }, p => p with
        {
            Volumes = drive.AsPlanVolumes(),
            Notes = new[]
            {
                $"{drive.Root} will no longer lead to this drive. Shortcuts and settings that name it have to be changed.",
                "Checked again right before it runs. If the letter is taken by then, or a file on the drive is open, nothing is changed.",
                $"Undo works while {drive.Root} is still free.",
            },
        }));
    }

    public string? Check(RepairPlan plan, RepairStep step)
    {
        if (PlannedDrive.Of(Name, volumes, drives, plan, step, out var problem) is not { } drive)
        {
            return problem;
        }

        if (!Fits(drive, step, out var letter))
        {
            return "The plan does not fit the drive any more. Prepare it again.";
        }

        if (!step.ReadsLike(Words(drive, letter)))
        {
            return RepairStep.Unlike;
        }

        if (settings.Enrolment(drive.Volume.Id)?.Letter != letter)
        {
            return $"{letter}: is not kept for this drive (any more).";
        }

        var (code, reason) = Judge(drive, letter);
        return code == "eligible_for_local_policy" ? mounter.Problem ?? mounter.WhyOpen(drive.Root) : reason;
    }

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Check(plan, step) is { } problem
            ? RepairStepResult.Refused(problem)
            : Move(step.Data[PlannedDrive.VolumeKey], step.Data[PlannedDrive.NameKey], step.Data[From], step.Data[To]));
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (AgentSwitch.IsOff(Name) || mounter.Problem != null)
        {
            return Refused(mounter.Problem ?? "This kind of change is turned off on this PC.");
        }

        var (from, to) = (step.Data.GetValueOrDefault(From), step.Data.GetValueOrDefault(To));
        if (LetterOf(from) == '\0' || LetterOf(to) == '\0')
        {
            return Refused("The plan does not name two letters.");
        }

        var drive = PlannedDrive.Find(volumes, drives, step.Data.GetValueOrDefault(PlannedDrive.VolumeKey));
        if (drive == null || !DrivePaths.SameRoot(drive.Root, to) || drive.Seen.VolumeName != step.Data.GetValueOrDefault(PlannedDrive.NameKey))
        {
            return Refused($"The drive is not at {to} any more, so nothing was changed back.");
        }

        if (WhoHas(from![0], drive) is { } taken)
        {
            return Refused($"{taken}, so the old letter cannot be given back.");
        }

        return InUse(drive) is { } busy ? Refused(busy) : Task.FromResult(Move(drive.Volume.Id, drive.Seen.VolumeName!, to!, from));

        static Task<RepairStepResult> Refused(string why) => Task.FromResult(RepairStepResult.Refused(why));
    }

    private static RepairStep Words(PlannedDrive drive, char letter) => new("change letter", drive.Volume.DisplayName, drive.Root.TrimEnd('\\'), $"{letter}:");

    private (string Code, string Reason) Judge(PlannedDrive drive, char letter)
    {
        var state = health.Of(drive.Volume.Id);
        var kept = facts.WhyProtected(drive.Root);
        var taken = WhoHas(letter, drive);
        var busy = InUse(drive);
        var unique = drive.Volume.Match == VolumeMatch.Unique && drive.Seen.VolumeName is { Length: > 0 };
        var code = DriveRules.Letter(settings.Enrolment(drive.Volume.Id)?.Letter == letter, unique, state.State == VolumeIoState.Healthy, kept == null, taken == null, busy == null);
        return (code, code switch
        {
            "preview_only" => $"{drive.Root} would become {letter}:. Nothing is prepared until you press \"Keep this letter\"." + ((taken ?? busy) is { } first ? $" Now it could not be done: {first}" : string.Empty),
            "refused" when !unique => drive.Volume.Problem ?? "The drive cannot be told from another one.",
            "refused" when kept != null => $"The letter of {drive.Root} is never changed: {kept}.",
            "refused" => $"Only a drive without any sign of trouble gets another letter. {state.Reason}",
            "block_occupied" => $"{taken}. No other drive is moved to make room.",
            "block_in_use" => busy!,
            _ => $"{letter}: is free and nothing known uses the drive. Whether a file on it is open is asked right before the change.",
        });
    }

    /// <summary>What has a letter; null when it is free, or kept by Windows for this very drive.</summary>
    private string? WhoHas(char letter, PlannedDrive drive) => facts.Letters().FirstOrDefault(l => l.Letter == letter) switch
    {
        null => null,
        { Kind: LetterUseKind.Reserved } kept when kept.Target != null && string.Equals(kept.Target, drive.Seen.PartitionId, StringComparison.OrdinalIgnoreCase) => null,
        { Kind: LetterUseKind.Reserved } => $"Windows keeps {letter}: for another drive that is not connected now",
        { Kind: LetterUseKind.Network } => $"{letter}: is a network drive",
        { Kind: LetterUseKind.Subst } subst => $"{letter}: stands for the folder {subst.Target}",
        _ => $"{letter}: is another drive now",
    };

    private string? InUse(PlannedDrive drive)
    {
        var names = users.Of(drive.Volume.Id).Where(u => u.InUseNow || u.NamesLetter).Select(u => u.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        return names.Count == 0 ? null : $"{drive.Root} is used by {string.Join(", ", names.Take(5))}{(names.Count > 5 ? $" and {names.Count - 5} more" : string.Empty)}, which would not find it under another letter.";
    }

    private static bool Fits(PlannedDrive drive, RepairStep step, out char letter)
    {
        letter = LetterOf(step.Data.GetValueOrDefault(To));
        return letter != '\0' && step.Data.GetValueOrDefault(From) == drive.Root && step.Data.GetValueOrDefault(PlannedDrive.NameKey) == drive.Seen.VolumeName;
    }

    /// <summary>The letter of a root such as <c>M:\</c>, D to Z; else none.</summary>
    private static char LetterOf(string? root) => root is { Length: 3 } && root[0] is >= 'D' and <= 'Z' && root.EndsWith(@":\", StringComparison.Ordinal) ? root[0] : '\0';

    /// <summary>Takes the old letter away and gives the new one; when that fails, the old one is given back.</summary>
    private RepairStepResult Move(string volumeId, string volumeName, string from, string to)
    {
        if (mounter.VolumeAt(from) != volumeName || mounter.VolumeAt(to) != null)
        {
            return RepairStepResult.Refused("The letters changed just now, so nothing was done.");
        }

        if (mounter.WhyOpen(from) is { } open)
        {
            return RepairStepResult.Refused($"{open} Nothing was changed.");
        }

        if (mounter.Unmount(from) is { } kept)
        {
            return RepairStepResult.Refused($"Windows did not give {from} up: {kept}");
        }

        var failed = mounter.Mount(to, volumeName);
        if (failed == null && mounter.VolumeAt(to) == volumeName && volumes.Current().Volumes.Any(v => v.Id == volumeId && DrivePaths.SameRoot(v.Root, to)))
        {
            return RepairStepResult.Done;
        }

        if (failed == null)
        {
            mounter.Unmount(to);
        }

        var back = mounter.Mount(from, volumeName);
        volumes.Current();
        return RepairStepResult.Refused(back == null
            ? $"The drive could not get {to} ({failed ?? "it did not show up there"}), so it has {from} again."
            : $"The drive could not get {to} ({failed ?? "it did not show up there"}), and {from} could not be given back ({back}). Give it a letter in Disk Management; its files are untouched.");
    }
}
