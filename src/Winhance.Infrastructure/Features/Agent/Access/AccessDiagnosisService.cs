using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Why a file operation fails (see <see cref="IAccessDiagnosis"/>). It looks from the outside in: the drive, the way to the
/// item, the item itself, what the operation needs, and only then who holds it. When the cause can be removed by a change
/// Winhance can make, that change is saved as a plan the user can approve in the app.
/// </summary>
internal sealed class AccessDiagnosisService(IVolumeIdentityService volumes, IRepairPlans plans, IAccessProbe probe, ILockOwners owners, IVolumeHealth? health = null, IPathAliases? names = null) : IAccessDiagnosis
{
    /// <summary>With less room than this, saving fails sooner or later (or 5% of a small drive).</summary>
    private const long LittleSpace = 64L * 1024 * 1024;

    /// <summary>Paths this long do not work in many programs (files; 12 less for folders).</summary>
    private const int ClassicPathLimit = 260;

    /// <summary>The plans offered so far, so that asking twice about the same problem gives the same plan.</summary>
    private readonly ConcurrentDictionary<string, string> _offered = new(StringComparer.Ordinal);

    /// <summary>How long it may take to work out which files in a folder each program holds.</summary>
    private static readonly TimeSpan WhichFiles = TimeSpan.FromSeconds(10);

    /// <summary>Gets how long a folder is gone through for open files (shorter in tests).</summary>
    internal TimeSpan Patience { get; init; } = LockScope.Patience;

    public AccessReport Diagnose(string targetRef, AccessOperation operation, string? principal = null, CancellationToken cancellationToken = default)
    {
        targetRef = names?.RootRef(targetRef) ?? targetRef;
        if (AgentFiles.IsId(targetRef, "prj-"))
        {
            return Project(targetRef, operation, principal, cancellationToken);
        }

        var (volumeId, relative, problem) = AccessTarget.Parse(targetRef);
        if (problem != null)
        {
            return Refused("invalid_target", problem);
        }

        var volume = volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId);
        if (volume == null)
        {
            return Refused("unknown_volume", "No drive has that id. Get ids from volume_list.");
        }

        return volume.Root is { } root ? Look(Path.Combine(root, relative), volume, operation, principal, cancellationToken) : Offline(volume);
    }

    public AccessReport DiagnosePath(string path, AccessOperation operation, CancellationToken cancellationToken = default)
    {
        const string help = "Give a full path such as D:\\Projects\\Game\\scene.txt.";
        var text = Environment.ExpandEnvironmentVariables((path ?? string.Empty).Trim().Trim('"'));
        if (text.Length == 0 || text.Length > AccessTarget.MaxLength)
        {
            return Refused("invalid_target", help);
        }

        if (AgentFiles.IsId(text, "prj-") || text.IndexOf(':') > 1 || text.StartsWith('@'))
        {
            return Diagnose(text, operation, null, cancellationToken);
        }

        text = ExactPath.Normal(text);
        if (!Path.IsPathFullyQualified(text) || text.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return Refused("invalid_target", help);
        }

        var root = Path.GetPathRoot(text)!;
        if (AccessTarget.Problem(text[root.Length..].Replace('/', '\\').Trim('\\')) is { } problem)
        {
            return Refused("invalid_target", problem);
        }

        var full = Path.GetFullPath(text);
        var id = volumes.VolumeIdOf(full);
        return Look(full, volumes.Current().Volumes.FirstOrDefault(v => v.Id == id), operation, null, cancellationToken);
    }

    public IReadOnlyList<string> LockedDrives() => probe.LockedDrives();

    private AccessReport Project(string projectId, AccessOperation operation, string? principal, CancellationToken cancellationToken)
    {
        if (volumes.Locate(projectId) is not { } at)
        {
            return Refused("unknown_project", "No pinned project has that id. The user pins projects in Winhance-FS > Drive library.");
        }

        if (at.Volume?.Root is not { } root)
        {
            return at.Volume == null
                ? new AccessReport(AccessCause.OfflineVolume, at.Problem!, "Ask the user to connect its drive and pin the project again.")
                : Offline(at.Volume);
        }

        var report = Look(Path.Combine(root, at.Project.RelativePath), at.Volume, operation, principal, cancellationToken);
        return at.Problem != null && report.Cause == AccessCause.None
            ? report with
            {
                Cause = AccessCause.Unknown,
                IsCertain = false,
                Summary = at.Problem,
                NextStep = at.State == ProjectState.Ambiguous ? "Ask the user to disconnect the copy and then forget the drive that is away in Winhance-FS > Projects > Drive library." : "Ask the user which project belongs there, and to pin it again.",
            }
            : report;
    }

    /// <summary>The drive is not here. Whether a drive BitLocker holds locked is the missing one can only be told once it is unlocked.</summary>
    private AccessReport Offline(KnownVolume volume)
    {
        var locked = probe.LockedDrives();
        if (locked.FirstOrDefault(r => r.Equals(volume.LastRoot, StringComparison.OrdinalIgnoreCase)) is { } here)
        {
            return Locked(here) with { VolumeId = volume.Id, IsCertain = false, Notes = new[] { $"{volume.DisplayName} was last at {here}. Whether it is this drive shows once it is unlocked." } };
        }

        return new AccessReport(AccessCause.OfflineVolume, $"{volume.DisplayName} is not connected. It was last at {volume.LastRoot}.", $"Connect {volume.DisplayName}, then check again. Do not use the old path: another drive can have its letter.")
        {
            VolumeId = volume.Id,
            Options = locked.Count > 0 ? new[] { "connect_drive", "unlock_in_windows" } : new[] { "connect_drive" },
            Notes = locked.Select(r => $"The drive at {r} is locked by BitLocker. If it is this one, unlock it in Windows.").ToList(),
        };
    }

    private static AccessReport Locked(string root) =>
        new(AccessCause.VolumeLocked, $"The drive at {root} is locked by BitLocker.", "Unlock it on Windows' own page (Control Panel > BitLocker Drive Encryption), then check again. Winhance never asks for its password or key.")
        {
            Path = root,
            Options = new[] { "unlock_in_windows" },
        };

    private AccessReport Look(string path, KnownVolume? volume, AccessOperation operation, string? principal, CancellationToken cancellationToken)
    {
        var report = Find(path, operation, cancellationToken) with { VolumeId = volume?.Id };
        report = report with { Path = report.Path ?? path };
        if (report.Cause == AccessCause.OfflineVolume)
        {
            return report;
        }

        // Nothing refuses it, but the drive had errors: "try again" would be the wrong advice.
        if (report.Cause == AccessCause.None && volume != null && health?.Of(volume.Id) is { State: VolumeIoState.Stop } trouble)
        {
            report = report with
            {
                Cause = AccessCause.DamagedStorage,
                Summary = $"{volume.DisplayName} is left alone for now. {trouble.Reason}",
                NextStep = "Do not write to it. Copy what is important to another drive first, then look at Drive care in Winhance-FS.",
                Options = new[] { "check_drive_health" },
            };
        }

        if ((volumes.WhyNotWritable(path) ?? volume?.Problem) is { } doubt)
        {
            report = report with { Notes = report.Notes.Append(Sentence(doubt)).ToList() };
        }

        return report.Cause switch
        {
            AccessCause.SharingViolation => OfferClose(report, volume, principal),

            // The folder around an item is only repaired when a new file was to go into it.
            AccessCause.AclDenied when report.Path == path || operation == AccessOperation.Write => OfferPermission(report, volume, operation, principal),
            _ => report,
        };
    }

    private AccessReport Find(string path, AccessOperation operation, CancellationToken cancellationToken)
    {
        var root = Path.GetPathRoot(path)!;
        root = root.EndsWith('\\') ? root : root + "\\";
        var drive = probe.Drive(root);
        if (drive.Error != 0)
        {
            return OldLetter(path) ?? Of(drive.Error, root, "The drive");
        }

        // The way to the item: where it stops, and where a link leads nowhere.
        var name = Name(path);
        var at = root;
        var item = probe.Item(root);
        string? link = null;
        foreach (var part in path[Math.Min(root.Length, path.Length)..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Length > 255)
            {
                return new AccessReport(AccessCause.PathTooLong, "A name in the path is longer than the 255 characters Windows allows.", "Shorten that name.") { Options = new[] { "shorten_path" } };
            }

            var parent = at;
            at = Path.Combine(at, part);
            item = probe.Item(at);
            if (WindowsError.Cause(item.Error) == AccessCause.MissingPath)
            {
                return OldLetter(path) ?? Missing(at, parent, isItem: at.Length >= path.TrimEnd('\\').Length, operation, cancellationToken);
            }

            if (item.LinkTarget == null)
            {
                continue;
            }

            if (WindowsError.Cause(probe.Follow(at)) is AccessCause.MissingPath or AccessCause.BrokenLink or AccessCause.OfflineVolume && !(at == path && operation is AccessOperation.Rename or AccessOperation.Move))
            {
                return new AccessReport(AccessCause.BrokenLink, $"{Name(at)} is a link to {item.LinkTarget}, which is not there.", "Bring back what the link leads to (connect that drive if it is on another one), or ask the user where the link should lead now.") { Options = new[] { "fix_link" } };
            }

            link ??= $"{Name(at)} is a link: the item is really in {item.LinkTarget}.";
        }

        var report = Item(path, name, item, drive, operation, cancellationToken);
        return link == null ? report : report with { Notes = report.Notes.Append(link).ToList() };
    }

    private AccessReport Item(string path, string name, ItemFacts item, DriveFacts drive, AccessOperation operation, CancellationToken cancellationToken)
    {
        if (item.Error != 0 && WindowsError.Cause(item.Error) is not null)
        {
            return Of(item.Error, path, name);
        }

        if (operation is AccessOperation.Read or AccessOperation.Write && ExactPath.IsOnlineOnly(item.Attributes))
        {
            return Of(362, path, name);
        }

        if (operation != AccessOperation.Read && drive.IsReadOnly)
        {
            return Of(WindowsError.WriteProtected, path, name);
        }

        var folder = item.IsFolder;
        var error = probe.Try(path, operation, folder, strict: false);
        var lacks = drive.HasPermissions ? Lacking(path, operation, folder) : (Rights: Array.Empty<string>(), Parent: null, Known: true);
        if (error == WindowsError.AccessDenied)
        {
            return Denied(path, name, item, operation, lacks);
        }

        if (error != 0)
        {
            return WindowsError.Cause(error) switch
            {
                AccessCause.SharingViolation => Held(name, folder, Holders(path, cancellationToken)),
                AccessCause.MissingPath => new AccessReport(AccessCause.MissingPath, $"{name} was just removed or renamed.", "Check again.") { Options = new[] { "check_path" } },
                _ => Of(error, path, name),
            };
        }

        if (lacks.Rights.Count > 0 && probe.MayDoMore)
        {
            // This program could; the ones the user starts normally cannot.
            return NoRight(name, lacks) with { Notes = new[] { "Winhance itself could, with its administrator rights, but programs started normally cannot." } };
        }

        if (operation == AccessOperation.Write && Space(name, item, drive) is { } full)
        {
            return full;
        }

        var (held, missed) = InUse(path, name, folder, operation, cancellationToken);
        if (held != null)
        {
            return held;
        }

        var report = path.Length >= ClassicPathLimit - (folder ? 12 : 0) ? Of(206, path, name)
            : operation != AccessOperation.Read && probe.IsControlledFolder(path) ? Controlled(name) with { IsCertain = false }
            : new AccessReport(
                AccessCause.None,
                missed == null ? $"Nothing stops this account from {Doing(operation)} {name} now." : $"Nothing was found that stops this account from {Doing(operation)} {name}, but not everything could be looked at.",
                "Try it again. If it fails, check once more while it is failing.") { Options = new[] { "retry" } };
        return missed == null ? report : report with { IsCertain = false, Notes = report.Notes.Append(missed).ToList() };
    }

    /// <summary>It answers "access denied", which Windows says for several different reasons.</summary>
    private AccessReport Denied(string path, string name, ItemFacts item, AccessOperation operation, (IReadOnlyList<string> Rights, string? Parent, bool Known) lacks)
    {
        if (lacks.Rights.Count > 0)
        {
            return NoRight(name, lacks);
        }

        if (operation == AccessOperation.Write && !item.IsFolder && item.Attributes.HasFlag(FileAttributes.ReadOnly))
        {
            return new AccessReport(AccessCause.ReadOnly, $"{name} is marked read-only.", "Ask the user whether it may be changed: the mark is often there on purpose (version control sets it on files that are not checked out). It is under Properties in Explorer.") { Options = new[] { "clear_read_only" } };
        }

        if (item.Attributes.HasFlag(FileAttributes.Encrypted) && operation is AccessOperation.Read or AccessOperation.Write)
        {
            return Of(6002, path, name);
        }

        if (operation != AccessOperation.Read && probe.IsControlledFolder(path))
        {
            return Controlled(name);
        }

        return lacks.Known
            ? new AccessReport(AccessCause.PolicyBlock, $"The permissions of {name} allow it, but Windows still refuses.", "Look at Windows Security > Protection history: antivirus or a rule of your organisation may be blocking it.") { IsCertain = false, Options = new[] { "check_windows_security", "ask_administrator" } }
            : new AccessReport(AccessCause.AclDenied, $"This account may not even see the permissions of {name}.", "Ask the person it belongs to, or an administrator of this PC, for access.") { RequiredRights = AccessRights.Words(AccessRights.Required(operation, item.IsFolder), item.IsFolder), Options = new[] { "ask_administrator" } };
    }

    private static AccessReport NoRight(string name, (IReadOnlyList<string> Rights, string? Parent, bool Known) lacks) =>
        new(AccessCause.AclDenied, $"The permissions of {Name(lacks.Parent ?? name)} do not let this account {string.Join(" or ", lacks.Rights)}.", "Ask the person it belongs to, or an administrator of this PC, for just this right.")
        {
            RequiredRights = lacks.Rights,
            Path = lacks.Parent,
            Options = new[] { "ask_administrator" },
        };

    private static AccessReport Controlled(string name) =>
        new(AccessCause.PolicyBlock, $"Controlled folder access is on and protects the folder of {name}, so Windows only lets programs it trusts change it.", "If you trust the program that failed, allow it in Windows Security > Ransomware protection.") { Options = new[] { "allow_app_in_windows_security" } };

    /// <summary>The rights an operation lacks. Renaming and moving also need the folder around the item.</summary>
    private (IReadOnlyList<string> Rights, string? Parent, bool Known) Lacking(string path, AccessOperation operation, bool folder)
    {
        var needed = AccessRights.Required(operation, folder);
        if (probe.Granted(path) is not { } has)
        {
            return (Array.Empty<string>(), null, false);
        }

        var missing = needed & ~has;
        if (operation is AccessOperation.Rename or AccessOperation.Move && Path.GetDirectoryName(path) is { } parent && probe.Granted(parent) is { } around)
        {
            if ((around & AccessRights.DeleteInside) != 0)
            {
                missing = 0; // whoever may delete inside the folder needs no right on the item
            }

            var add = folder ? AccessRights.AddFolders : AccessRights.AddFiles;
            if (missing == 0 && (around & add) != add)
            {
                return (AccessRights.Words(add, folder: true), parent, true);
            }
        }

        return (AccessRights.Words(missing, folder), null, true);
    }

    private static AccessReport? Space(string name, ItemFacts item, DriveFacts drive)
    {
        // Many programs write a new copy before they replace the old file, so its own size must fit once more.
        var needed = Math.Max(Math.Min(LittleSpace, drive.Total / 20), item.IsFolder ? 0 : item.Length);
        if (drive.FreeForUser >= needed)
        {
            return null;
        }

        return drive.Free - drive.FreeForUser > LittleSpace
            ? new AccessReport(AccessCause.Quota, $"This account has used up its share of the drive: {Size(drive.FreeForUser)} left for it, {Size(drive.Free)} free in all.", "Delete or move files of this account, or ask an administrator for a larger share.") { Options = new[] { "free_space", "ask_administrator" } }
            : new AccessReport(AccessCause.LowSpace, $"The drive has only {Size(drive.FreeForUser)} left, too little to save {name}.", "Free some space on this drive, then try again.") { Options = new[] { "free_space" } };
    }

    /// <summary>In use although it can be opened: a program shares it with some and not with others, or holds something in
    /// the folder that is to be renamed.</summary>
    /// <returns>The report when it is; else what could not be looked at, null when everything was.</returns>
    private (AccessReport? Report, string? Missed) InUse(string path, string name, bool folder, AccessOperation operation, CancellationToken cancellationToken)
    {
        // Reading or adding to a folder is not stopped by open files in it, nor renaming a file by a program that shares it.
        if (folder != (operation is AccessOperation.Rename or AccessOperation.Move))
        {
            return default;
        }

        var look = Holders(path, cancellationToken);
        var held = folder
            ? look.Owners.Count > 0 || look.FolderInUse
            : look.Owners.Count > 0 // only then is the stricter way of opening tried, as briefly as the first one
              && WindowsError.Cause(probe.Try(path, operation, folder, strict: true)) == AccessCause.SharingViolation;
        return held ? (Held(name, folder, look), null) : (null, look.Missed ?? (look.Complete ? null : "Windows did not say whether a program has it open."));
    }

    private LockLook Holders(string path, CancellationToken cancellationToken) => LockScope.Look(
        owners,
        path,
        Patience,
        WhichFiles,
        cancellationToken,
        inUse: folder =>
        {
            // The current folder of a program cannot be renamed, nor any folder around it.
            cancellationToken.ThrowIfCancellationRequested();
            return probe.Try(folder, AccessOperation.Rename, folder: true, strict: false) == WindowsError.SharingViolation;
        });

    private static AccessReport Held(string name, bool folder, LockLook look)
    {
        var who = look.Owners;
        var notes = new List<string>();
        if (look.Missed != null)
        {
            notes.Add(look.Missed);
        }

        if (folder && who.Count == 0)
        {
            notes.Add("Windows names no program. A terminal or another program whose current folder is in here holds it too: close it or change its folder.");
        }
        else if (who.Count == 0)
        {
            notes.Add("Windows does not say which program it is. It may have let go already, or run as administrator.");
        }

        var names = Listed(who.Select(o => $"{o.Name} (process {o.ProcessId})"));
        var where = folder ? $"Something in {name}" : name;
        var asks = who.Where(o => o.CanClose).ToList();
        var options = new List<string> { "inspect_lock_owner", "wait_and_retry" };
        if (asks.Count > 0)
        {
            options.Add("request_close");
        }

        if (who.Any(o => o.CanRestart))
        {
            options.Add("restart_service");
        }

        return new AccessReport(
            AccessCause.SharingViolation,
            who.Count > 0 ? $"{where} is in use by {names}." : $"{where} is in use by another program.",
            asks.FirstOrDefault(o => o.ShowsUnsavedWork) is { } unsaved ? $"{unsaved.Name} shows unsaved work. Save it there and close the file, then try again."
                : asks.Count > 0 ? $"Finish with the file in {asks[0].Name} and close it there, then try again."
                : who.Count > 0 ? $"Wait until {who[0].Name} is done, then try again."
                : "Wait a moment, then try again.")
        {
            Owners = who,
            Options = options,
            Notes = notes,
            IsCertain = look.Missed == null || who.Count > 0,
        };
    }

    private AccessReport Missing(string at, string parent, bool isItem, AccessOperation operation, CancellationToken cancellationToken)
    {
        if (isItem && operation == AccessOperation.Write)
        {
            // Saving a new file: what matters is the folder it goes in.
            var folder = Find(parent, operation, cancellationToken);
            return folder.Cause == AccessCause.None
                ? folder with { Summary = $"{Name(at)} does not exist yet, and its folder takes new files.", Path = parent }
                : folder with { Path = folder.Path ?? parent, Notes = folder.Notes.Append($"{Name(at)} does not exist yet.").ToList() };
        }

        return new AccessReport(AccessCause.MissingPath, $"{Name(at)} is not in {parent}.", isItem ? "Check the name, or ask the user where the item went." : "Check the path: this folder on the way to the item is missing.")
        {
            Path = parent,
            Options = new[] { "check_path" },
        };
    }

    /// <summary>The path is one of a project whose drive has another letter now.</summary>
    private AccessReport? OldLetter(string path) => volumes.WhyNotWritable(path) is { } reason && reason.StartsWith("the project", StringComparison.Ordinal)
        ? new AccessReport(AccessCause.OfflineVolume, Sentence(reason), "Use the project where it is now, or connect its drive. Do not use the old path.") { Options = new[] { "connect_drive" } }
        : null;

    /// <summary>What a Windows error code means and what to do about it.</summary>
    private static AccessReport Of(int error, string path, string name) => WindowsError.Cause(error) switch
    {
        AccessCause.OfflineVolume or AccessCause.MissingPath => new(AccessCause.OfflineVolume, $"The drive at {Path.GetPathRoot(path)} is not connected or not ready.", "Connect the drive (or put its disk in), then check again.") { Options = new[] { "connect_drive" } },
        AccessCause.VolumeLocked => Locked(Path.GetPathRoot(path)!),
        AccessCause.DamagedStorage => new(AccessCause.DamagedStorage, $"Windows reports a fault reading {name} ({Words(error)}).", "Copy what is important to another drive first, then check the drive's cable and its health. Do not write to it.") { Options = new[] { "check_drive_health" } },
        AccessCause.ReadOnly => new(AccessCause.ReadOnly, "The drive can only be read, not written.", "Look for a lock switch on the disk or card, or use another drive.") { Options = new[] { "use_another_drive" } },
        AccessCause.LowSpace => new(AccessCause.LowSpace, "The drive is full.", "Free some space on this drive, then try again.") { Options = new[] { "free_space" } },
        AccessCause.Quota => new(AccessCause.Quota, "This account has used up its share of the drive.", "Delete or move files of this account, or ask an administrator for a larger share.") { Options = new[] { "free_space", "ask_administrator" } },
        AccessCause.CloudPlaceholder => new(AccessCause.CloudPlaceholder, $"{name} is only in the cloud, so it has to be downloaded before it can be used.", "In Explorer choose \"Always keep on this device\" for it, with the sync app running and online. Then try again.") { Options = new[] { "download_first" } },
        AccessCause.PathTooLong => new(AccessCause.PathTooLong, $"The path of {name} has {path.Length} characters; many programs stop at 260.", "Shorten the folder names, or move the project closer to the top of the drive.") { IsCertain = path.Length >= 32_000, Options = new[] { "shorten_path" } },
        AccessCause.PolicyBlock => new(AccessCause.PolicyBlock, $"Antivirus or a rule of your organisation blocks {name}.", "Look at Windows Security > Protection history before you allow anything.") { Options = new[] { "check_windows_security", "ask_administrator" } },
        AccessCause.EncryptedFile => new(AccessCause.EncryptedFile, $"{name} is encrypted by Windows (EFS) for another account.", "Open it with the account that encrypted it. Winhance never asks for a certificate or password.") { Options = new[] { "open_as_owner" } },
        AccessCause.BrokenLink => new(AccessCause.BrokenLink, $"{name} is a link that leads nowhere.", "Bring back what the link leads to, or ask the user where it should lead now.") { Options = new[] { "fix_link" } },
        _ => new(AccessCause.Unknown, $"Windows refuses it for another reason: {Words(error)}.", "Try again, and check once more while it is failing.") { IsCertain = false, Options = new[] { "retry" } },
    };

    private static AccessReport Refused(string code, string problem) => new(AccessCause.Unknown, problem, "Correct the target and ask again.") { Refusal = code, IsCertain = false };

    // --- Plans the user can approve in the app ---

    private AccessReport OfferClose(AccessReport report, KnownVolume? volume, string? principal)
    {
        var path = report.Path!;
        if (volume is not { Match: VolumeMatch.Unique, Root: { } root } || volumes.WhyNotWritable(path) != null || AgentSwitch.IsOff("request_close"))
        {
            return report;
        }

        var target = AccessTarget.Of(volume.Id, root, path);
        RepairStep Step(LockOwner owner, string kind) => CloseWords(owner, owner.Name, owner.Windows, kind == "service") with
        {
            Data = new Dictionary<string, string>
            {
                ["target"] = target,
                ["kind"] = kind,
                ["pid"] = owner.ProcessId.ToString(CultureInfo.InvariantCulture),
                ["started"] = owner.Started.ToString(CultureInfo.InvariantCulture),
                ["name"] = owner.Name,
                ["service"] = owner.Service ?? string.Empty,
                ["windows"] = owner.Windows.ToString(CultureInfo.InvariantCulture),
            },
        };

        var name = Name(path);
        if (report.Owners.Where(o => o.CanClose).ToList() is { Count: > 0 } apps)
        {
            var programs = apps.GroupBy(o => o.Name).Select(g => g.Sum(o => o.Windows) is > 1 and var windows ? $"{g.Key} (all {windows} windows)" : g.Key);
            var title = $"Ask {Listed(programs)} to close, to free {name}";
            report = report with
            {
                PlanOperation = "request_close",
                PlanTitle = title,
                PlanId = Offer("request_close", title, apps.Select(o => Step(o, "app")).ToList(), volume, null, principal, false, new[]
                {
                    "All windows of the program are asked to close, not only the one with this file. Other files open in them close too, without a question when they are saved.",
                    "Each is asked the way its own close button asks. The program can ask you to save, and it can stay open: nothing is forced.",
                    "A closed program is not started again by undo.",
                }),
            };
        }

        if (report.Owners.Where(o => o.CanRestart).ToList() is { Count: > 0 } services)
        {
            var title = $"Restart the service {Listed(services.Select(o => o.Name).Distinct())}, to free {name}";
            report = report with
            {
                ServicePlanTitle = title,
                ServicePlanId = Offer("request_close", title, services.Select(o => Step(o, "service")).ToList(), volume, null, principal, false, new[]
                {
                    "The service is stopped the ordinary way and started again. What it was doing is interrupted.",
                    "If it does not stop by itself, it is left alone.",
                }),
            };
        }

        return report;
    }

    private AccessReport OfferPermission(AccessReport report, KnownVolume? volume, AccessOperation operation, string? principal)
    {
        var path = report.Path!;
        if (volume?.Root == null || AgentSwitch.IsOff("repair_acl"))
        {
            return report;
        }

        var (change, problem) = AclPlanner.Plan(volumes, path, operation);
        if (change == null)
        {
            return report with { Notes = report.Notes.Append($"Winhance cannot repair this: {char.ToLowerInvariant(problem![0])}{problem[1..].TrimEnd('.')}.").ToList() };
        }

        var title = $"Let your account {string.Join(" and ", AccessRights.Words(AccessRights.Grant(operation), change.IsFolder))}: {Name(path)}";
        var step = PermissionWords(change, operation) with
        {
            Data = new Dictionary<string, string>
            {
                ["target"] = AccessTarget.Of(volume.Id, volume.Root, path),
                ["operation"] = operation.ToString().ToLowerInvariant(),
                ["account"] = AclPlanner.User.Value,
                ["rights"] = AccessRights.Grant(operation).ToString("x", CultureInfo.InvariantCulture),
                ["before"] = change.Before.GetSddlForm(AclPlanner.Parts),
            },
        };
        var notes = new List<string> { "Only your own account gets the right, and only on this item. Its owner, the folders around it and other people's rights stay as they are." };
        if (AclPlanner.Reaches(AccessRights.Grant(operation), change.IsFolder))
        {
            notes.Add("Files and folders inside that take their permissions from this folder get it too. Those with permissions of their own are left alone.");
        }

        notes.Add("The permissions as they are now are kept, and undo puts exactly those back.");
        return report with
        {
            Options = new[] { "repair_acl" }.Concat(report.Options).ToList(),
            NextStep = "Send this repair to Winhance-FS > Projects > Repairs, where you see it before you approve it: it adds just this right for your account and can be undone.",
            PlanOperation = "repair_acl",
            PlanTitle = title,
            PlanId = Offer("repair_acl", title, new[] { step }, volume, change.Project.Id, principal, true, notes),
        };
    }

    /// <summary>What the user reads of a permission change.</summary>
    internal static RepairStep PermissionWords(AclChange change, AccessOperation operation)
    {
        var had = AccessRights.Words(change.HadRights, change.IsFolder);
        return new RepairStep(
            "add permission",
            change.Path,
            had.Count == 0 ? "Your account has no access" : "Your account may " + string.Join(", ", had),
            $"Your account may also {string.Join(", ", AccessRights.Words(AccessRights.Grant(operation), change.IsFolder))}");
    }

    /// <summary>What the user reads of a program or service that is asked to let go.</summary>
    /// <param name="name">Its own name or that of its file; both are true.</param>
    internal static RepairStep CloseWords(LockOwner owner, string name, int windows, bool service) => new(
        service ? "restart service" : "ask to close",
        $"{name} (process {owner.ProcessId}{(!service && windows > 1 ? $", all {windows} windows" : string.Empty)})",
        "It has the file open",
        "It has let go of the file");

    private string Offer(string operation, string title, IReadOnlyList<RepairStep> steps, KnownVolume volume, string? projectId, string? principal, bool reversible, IReadOnlyList<string> notes)
    {
        var key = AgentFiles.Hash(principal + "\n" + operation + volume.Generation + JsonSerializer.Serialize(steps, AgentFiles.Json));
        if (_offered.TryGetValue(key, out var known) && plans.Load(known) != null)
        {
            return known;
        }

        return _offered[key] = plans.Save(operation, title, steps, p => p with
        {
            Principal = principal,
            ProjectId = projectId,
            Volumes = new Dictionary<string, int> { [volume.Id] = volume.Generation },
            Notes = notes,
            Reversible = reversible,
        }).Id;
    }

    // --- Words ---

    private static string Listed(IEnumerable<string> names)
    {
        var all = names.ToList();
        return string.Join(", ", all.Take(3)) + (all.Count > 3 ? $" and {all.Count - 3} more" : string.Empty);
    }

    private static string Name(string path) => Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : path;

    private static string Sentence(string text) => char.ToUpperInvariant(text[0]) + text[1..].TrimEnd('.') + ".";

    private static string Doing(AccessOperation operation) => operation switch
    {
        AccessOperation.Read => "reading",
        AccessOperation.Write => "writing",
        AccessOperation.Rename => "renaming",
        _ => "moving",
    };

    private static string Words(int error) => new Win32Exception(error).Message.TrimEnd('.', ' ');

    private static string Size(long bytes) => bytes >= 1L << 30
        ? string.Create(CultureInfo.CurrentCulture, $"{bytes / (double)(1L << 30):0.#} GB")
        : string.Create(CultureInfo.CurrentCulture, $"{bytes / (double)(1L << 20):0.#} MB");
}
