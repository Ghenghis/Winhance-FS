using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.AgentApp.DriveCare;

/// <summary>What a drive letter is taken by.</summary>
public enum LetterUseKind
{
    /// <summary>A local drive.</summary>
    Drive,

    /// <summary>A mapped network drive, connected or remembered.</summary>
    Network,

    /// <summary>A folder given a letter with SUBST; <see cref="LetterUse.Target"/> is the folder.</summary>
    Subst,

    /// <summary>Windows keeps it for a drive that is not connected; <see cref="LetterUse.Target"/> is that partition's identity.</summary>
    Reserved,
}

public sealed record LetterUse(char Letter, LetterUseKind Kind, string? Target);

public enum DriveUserKind
{
    Reading,
    Writing,
    Building,
    Program,
    Service,
    PageFile,

    /// <summary>Another way to the drive: a SUBST letter, a folder mount, a short name.</summary>
    Alias,
    ScheduledTask,
    InstalledProgram,
}

/// <summary>Something that uses a drive or names it.</summary>
/// <param name="Name">As shown to the user.</param>
/// <param name="InUseNow">It uses the drive at this moment, so the drive cannot leave.</param>
/// <param name="NamesLetter">It finds the drive by its letter, so another letter would break it.</param>
public sealed record DriveUser(DriveUserKind Kind, string Name, bool InUseNow, bool NamesLetter);

/// <summary>What Windows knows about letters, mounts and the programs on a drive (the system, or a fake in tests). Read-only.</summary>
public interface IVolumeFacts
{
    IReadOnlyList<LetterUse> Letters();

    /// <summary>The folders and letters a volume (<c>\\?\Volume{...}\</c>) is mounted at.</summary>
    IReadOnlyList<string> MountsOf(string volumeName);

    /// <summary>Why a drive is not a plain data drive (Windows, start-up, recovery, page file); null when it is one.</summary>
    string? WhyProtected(string root);

    /// <summary>Programs, services, page files, scheduled tasks and installed programs on a drive.</summary>
    IReadOnlyList<DriveUser> UsersOf(string root);
}

/// <summary>Who uses a drive, from Winhance's own work and from Windows (agent contract WF-27, WF-33).</summary>
public interface IDriveUsers
{
    IReadOnlyList<DriveUser> Of(string volumeId);
}

/// <summary>See <see cref="IDriveUsers"/>.</summary>
public sealed class DriveUsers(IVolumeIdentityService volumes, IVolumeObservationSource drives, IVolumeLeases leases, IVolumeFacts facts, IPathAliases aliases, IBackgroundWork? work = null) : IDriveUsers
{
    public IReadOnlyList<DriveUser> Of(string volumeId)
    {
        var volume = volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId);
        if (volume?.Root is not { } root)
        {
            return Array.Empty<DriveUser>();
        }

        var letter = root.TrimEnd('\\');
        var output = leases.Of(volumeId).Select(l => new DriveUser(
            l.Kind switch { VolumeLeaseKind.Write => DriveUserKind.Writing, VolumeLeaseKind.Build => DriveUserKind.Building, _ => DriveUserKind.Reading }, l.Holder, true, true)).ToList();
        output.AddRange((work?.Running ?? Array.Empty<BackgroundJob>())
            .Where(j => $"{j.Title} {j.Detail}".Contains(letter, StringComparison.OrdinalIgnoreCase))
            .Select(j => new DriveUser(DriveUserKind.Reading, j.Title, true, true)));
        output.AddRange(facts.UsersOf(root));
        output.AddRange(facts.Letters()
            .Where(l => l.Kind == LetterUseKind.Subst && l.Target?.StartsWith(letter, StringComparison.OrdinalIgnoreCase) == true)
            .Select(l => new DriveUser(DriveUserKind.Alias, $"{l.Letter}: (SUBST for {l.Target})", false, true)));
        if (drives.Observe().FirstOrDefault(m => string.Equals(m.Root, root, StringComparison.OrdinalIgnoreCase))?.VolumeName is { } name)
        {
            output.AddRange(facts.MountsOf(name).Where(m => m.Length > 3).Select(m => new DriveUser(DriveUserKind.Alias, m, false, false)));
        }

        output.AddRange(aliases.All().Where(a => a.VolumeId == volumeId).Select(a => new DriveUser(DriveUserKind.Alias, "@" + a.Name, false, false)));
        return output.OrderByDescending(u => u.InUseNow).ThenBy(u => u.Kind).ThenBy(u => u.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }
}
