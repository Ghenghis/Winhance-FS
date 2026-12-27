using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.DriveCare;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>
/// Gives a drive a folder of its own in one library folder (agent contract WF-34), such as <c>C:\Users\me\Drives\Media A</c>.
/// Windows ties that folder to the drive itself, so the path stays right under any letter, and leads nowhere, not to
/// another disk, while the drive is away. The drive keeps its letter too.
/// </summary>
public sealed class FolderMountOperation(IVolumeIdentityService volumes, IVolumeObservationSource drives, IVolumeHealth health, IVolumeFacts facts, IVolumeMounter mounter, DriveCareSettings settings, IRepairPlans plans) : IRepairOperation
{
    public const string OperationName = "folder_mount";

    private const string Folder = "folder";

    public string Name => OperationName;

    public string Title => "Give a drive a folder that keeps its path";

    public bool OnByDefault => false;

    public bool WorksUnderAnyLetter => true;

    /// <summary>The drive's folder in the library; null when it has none.</summary>
    public string? MountOf(string volumeId) => PlannedDrive.Find(volumes, drives, volumeId) is { } drive ? InLibrary(drive) : null;

    public DriveProposal Plan(string volumeId)
    {
        if (PlannedDrive.Find(volumes, drives, volumeId) is not { } drive)
        {
            return new DriveProposal("offline", "The drive is not connected.");
        }

        if (InLibrary(drive) is { } there)
        {
            return new DriveProposal("nothing_to_do", $"{drive.Volume.DisplayName} is already at {there}.");
        }

        var folder = Path.Combine(settings.LibraryFolder, FolderName(drive.Volume.DisplayName));
        for (var n = 2; Taken(folder) != null && n < 100; n++)
        {
            folder = Path.Combine(settings.LibraryFolder, $"{FolderName(drive.Volume.DisplayName)} {n}");
        }

        if (Blocker(drive, folder) is { } reason)
        {
            return new DriveProposal("refused", reason);
        }

        var step = Words(drive, folder) with
        {
            Data = new Dictionary<string, string> { [PlannedDrive.VolumeKey] = volumeId, [PlannedDrive.NameKey] = drive.Seen.VolumeName!, [Folder] = folder },
        };
        return new DriveProposal("ready", $"{drive.Volume.DisplayName} can also be reached at {folder}.", plans.Save(Name, $"{drive.Volume.DisplayName} at {folder}", new[] { step }, p => p with
        {
            Volumes = WithLibrary(drive.AsPlanVolumes(), folder),
            Notes = new[] { "The drive keeps its letter.", "While the drive is away the folder leads nowhere.", "Undo removes the folder only; the files on the drive stay as they are." },
        }));
    }

    public string? Check(RepairPlan plan, RepairStep step)
    {
        if (PlannedDrive.Of(Name, volumes, drives, plan, step, out var problem) is not { } drive)
        {
            return problem;
        }

        var folder = step.Data.GetValueOrDefault(Folder);
        if (folder == null || step.Data.GetValueOrDefault(PlannedDrive.NameKey) != drive.Seen.VolumeName || !DrivePaths.SameRoot(Path.GetDirectoryName(folder), settings.LibraryFolder))
        {
            return "The plan does not fit the drive or the library folder any more. Prepare it again.";
        }

        if (!step.ReadsLike(Words(drive, folder)))
        {
            return RepairStep.Unlike;
        }

        return InLibrary(drive) is { } there ? $"The drive is already at {there}." : Blocker(drive, folder) ?? mounter.Problem;
    }

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (Check(plan, step) is { } problem)
        {
            return Refused(problem);
        }

        var (folder, name) = (step.Data[Folder], step.Data[PlannedDrive.NameKey]);
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Refused($"{folder} could not be made: {ex.Message}");
        }

        var failed = mounter.Mount(folder + "\\", name);
        if (failed == null && mounter.VolumeAt(folder + "\\") == name)
        {
            return Task.FromResult(RepairStepResult.Done);
        }

        if (failed == null)
        {
            mounter.Unmount(folder + "\\");
        }

        RemoveEmpty(folder);
        return Refused($"Windows did not mount the drive there: {failed ?? "it did not show up"}. Nothing was changed.");
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (AgentSwitch.IsOff(Name) || mounter.Problem != null)
        {
            return Refused(mounter.Problem ?? "This kind of change is turned off on this PC.");
        }

        if (step.Data.GetValueOrDefault(Folder) is not { Length: > 3 } folder || step.Data.GetValueOrDefault(PlannedDrive.NameKey) is not { Length: > 0 } name)
        {
            return Refused("The plan does not name a folder and a drive.");
        }

        if (mounter.VolumeAt(folder + "\\") != name)
        {
            return Refused($"{folder} does not lead to that drive any more, so it was left as it is.");
        }

        if (mounter.Unmount(folder + "\\") is { } kept)
        {
            return Refused($"Windows did not remove the mount: {kept}");
        }

        RemoveEmpty(folder);
        return Task.FromResult(RepairStepResult.Done);
    }

    private static RepairStep Words(PlannedDrive drive, string folder) => new("mount in folder", folder, null, drive.Volume.DisplayName);

    private static Task<RepairStepResult> Refused(string why) => Task.FromResult(RepairStepResult.Refused(why));

    /// <summary>The library can be on another drive than Windows, and the empty folder is made there: the plan names that drive too.</summary>
    private IReadOnlyDictionary<string, int> WithLibrary(IReadOnlyDictionary<string, int> own, string folder) =>
        volumes.VolumeIdOf(folder) is { } id && !own.ContainsKey(id) && volumes.Current().Volumes.FirstOrDefault(v => v.Id == id) is { } library
            ? new Dictionary<string, int>(own, StringComparer.Ordinal) { [id] = library.Generation }
            : own;

    private string? InLibrary(PlannedDrive drive) => drive.Seen.VolumeName is not { } name ? null
        : facts.MountsOf(name).Select(m => m.TrimEnd('\\')).FirstOrDefault(m => DrivePaths.SameRoot(Path.GetDirectoryName(m), settings.LibraryFolder));

    private string? Blocker(PlannedDrive drive, string folder)
    {
        if (drive.Volume.Match != VolumeMatch.Unique || drive.Seen.VolumeName is not { Length: > 0 })
        {
            return drive.Volume.Problem ?? "The drive cannot be told from another one.";
        }

        if (facts.WhyProtected(drive.Root) is { } kept)
        {
            return $"{drive.Root} is not a data drive: {kept}.";
        }

        if (health.Of(drive.Volume.Id) is { State: VolumeIoState.Stop } bad)
        {
            return bad.Reason;
        }

        var library = settings.LibraryFolder;
        var home = DrivePaths.VolumeAt(volumes.Current(), library);
        if (home == null || home.IsExternal || home.Id == drive.Volume.Id || home.FileSystem is not ("NTFS" or "ReFS"))
        {
            return $"The library folder ({library}) has to be on another drive that stays in the PC, formatted with NTFS.";
        }

        return DrivePaths.HasLink(library) ? $"The library folder ({library}) goes through a link to another place." : Taken(folder);
    }

    /// <summary>Why a folder cannot be used; null when it is not there or is an empty plain folder.</summary>
    private static string? Taken(string folder)
    {
        try
        {
            return File.Exists(folder) || (new DirectoryInfo(folder) is { Exists: true } there && ((there.Attributes & FileAttributes.ReparsePoint) != 0 || there.EnumerateFileSystemInfos().Any()))
                ? $"{folder} is already used."
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"{folder} cannot be read: {ex.Message}";
        }
    }

    private static void RemoveEmpty(string folder)
    {
        try
        {
            Directory.Delete(folder); // only ever an empty folder
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // someone put a file there meanwhile: leave it
        }
    }

    private static string FolderName(string name)
    {
        var clean = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c).ToArray()).Trim(' ', '.');
        return clean.Length == 0 ? "Drive" : clean;
    }
}
