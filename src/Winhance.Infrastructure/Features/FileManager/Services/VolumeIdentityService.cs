using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Which volume is which (see <see cref="IVolumeIdentityService"/>). A volume is known by its partition identity and its
/// file system serial together, checked against the partition's length. Its letter, label, size and enclosure never
/// decide. The app saves what it learns; the MCP server only reads it (<c>remember: false</c>).
/// </summary>
public sealed class VolumeIdentityService : IVolumeIdentityService
{
    /// <summary>Most volumes kept (the ones seen longest ago without a name or project go first).</summary>
    public const int MaxVolumes = 200;

    private readonly IVolumeObservationSource _source;
    private readonly VolumeIdentityStore _store;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _clock;
    private readonly bool _remember;
    private readonly object _gate = new();
    private readonly Dictionary<string, KnownVolume> _volumes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, KnownProject> _projects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _copies = new(StringComparer.Ordinal); // when this program last saw a drive together with its copy
    private readonly Dictionary<string, DateTime> _forgotten = new(StringComparer.Ordinal); // identities the user forgot a drive of
    private DateTime _fileTime = DateTime.MinValue;
    private string? _fingerprint;
    private int _generation;
    private DateTime _verified;
    private VolumeSnapshot? _snapshot; // asked for before every step and for every project, so it is made once for each change

    public VolumeIdentityService(IVolumeObservationSource source, VolumeIdentityStore store, ILogService? log = null, bool remember = true, Func<DateTime>? clock = null)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _log = log;
        _remember = remember;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public event EventHandler? Changed;

    /// <inheritdoc/>
    public VolumeSnapshot Current()
    {
        bool changed;
        VolumeSnapshot snapshot;
        lock (_gate)
        {
            changed = Refresh();
            snapshot = _snapshot ??= new VolumeSnapshot(
                _generation,
                _verified,
                _volumes.Values.OrderByDescending(v => v.IsOnline).ThenBy(v => v.Root, StringComparer.OrdinalIgnoreCase).ThenByDescending(v => v.LastSeenUtc).ToList(),
                _projects.Values.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(p => p.Id, StringComparer.Ordinal).ToList());
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return snapshot;
    }

    /// <inheritdoc/>
    public ProjectLocation? Locate(string projectId)
    {
        var now = Current();
        var project = now.Projects.FirstOrDefault(p => p.Id == projectId);
        return project == null ? null : Locate(project, now);
    }

    private static ProjectLocation Locate(KnownProject project, VolumeSnapshot now)
    {
        var volume = now.Volumes.FirstOrDefault(v => v.Id == project.VolumeId);
        if (volume?.Root is not { } root)
        {
            var problem = volume == null
                ? "The drive it was on is no longer remembered."
                : $"It is on {volume.DisplayName}, which is not connected (last at {volume.LastRoot}).";
            var there = volume == null ? null : now.Volumes.FirstOrDefault(v => SameRoot(v.Root, volume.LastRoot));
            if (there != null)
            {
                problem += $" {volume!.LastRoot} is now {there.DisplayName}, a different drive.";
            }

            return new ProjectLocation(project, volume, ProjectState.Offline, null, problem);
        }

        if (volume.Match != VolumeMatch.Unique)
        {
            return new ProjectLocation(project, volume, ProjectState.Ambiguous, null, volume.Problem);
        }

        var folder = Path.Combine(root, project.RelativePath);
        if (!Directory.Exists(folder))
        {
            return new ProjectLocation(project, volume, ProjectState.Missing, null, $"{project.RelativePath} is not on {volume.DisplayName} any more.");
        }

        if (HasLinkBelow(root, project.RelativePath))
        {
            return new ProjectLocation(project, volume, ProjectState.Changed, null, "The path now goes through a link to another place.");
        }

        var (_, marker) = ProjectMarkers.Read(folder);
        return marker == project.Marker
            ? new ProjectLocation(project, volume, ProjectState.Ready, folder, null)
            : new ProjectLocation(project, volume, ProjectState.Changed, null, "The folder now holds a different project. Pin it again if that is right.");
    }

    /// <inheritdoc/>
    public KnownProject Pin(string folder, string? name = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim().Trim('"')));
        if (!Directory.Exists(full))
        {
            throw new InvalidOperationException($"{full} does not exist.");
        }

        var volume = VolumeAt(Current(), full)
            ?? throw new InvalidOperationException("The drive that folder is on is not a local drive.");
        if (volume.Match != VolumeMatch.Unique)
        {
            throw new InvalidOperationException(volume.Problem ?? "The drive cannot be told from another one.");
        }

        var relative = Path.GetRelativePath(volume.Root!, full);
        if (relative == ".")
        {
            relative = string.Empty;
        }

        if (HasLinkBelow(volume.Root!, relative))
        {
            throw new InvalidOperationException("The path goes through a link to another place. Pin the real folder.");
        }

        var (engine, marker) = ProjectMarkers.Read(full);
        var project = new KnownProject(
            "prj-" + Hash(volume.Id + "|" + relative.ToUpperInvariant()),
            OutsideText.Line(string.IsNullOrWhiteSpace(name) ? (relative.Length == 0 ? volume.DisplayName : Path.GetFileName(relative)) : name.Trim()),
            volume.Id,
            relative)
        {
            Engine = engine,
            Marker = marker,
            LastVerifiedUtc = _clock(),
        };
        Update(() => _projects[project.Id] = project);
        return project;
    }

    /// <inheritdoc/>
    public bool Unpin(string projectId) => Update(() => _projects.Remove(projectId));

    /// <inheritdoc/>
    public bool Rename(string volumeId, string nickname)
    {
        var name = OutsideText.Line((nickname ?? string.Empty).Trim());
        return Update(() =>
        {
            if (!_volumes.TryGetValue(volumeId, out var volume))
            {
                return false;
            }

            _volumes[volumeId] = volume with { Nickname = name[..Math.Min(name.Length, 60)] };
            return true;
        });
    }

    /// <inheritdoc/>
    public bool Forget(string volumeId) => Update(() =>
    {
        if (!_volumes.Remove(volumeId))
        {
            return false;
        }

        foreach (var id in _projects.Values.Where(p => p.VolumeId == volumeId).Select(p => p.Id).ToList())
        {
            _projects.Remove(id);
        }

        // Of a drive and its copies the user kept one: when no other is left, that one is certain again.
        var identity = IdentityOf(volumeId);
        var now = _clock();
        _forgotten[identity] = now;
        if (_volumes.Values.Where(v => IdentityOf(v.Id) == identity).ToList() is [var left])
        {
            _volumes[left.Id] = left.Match == VolumeMatch.Ambiguous
                ? left with { HasClone = false, CopyForgottenUtc = now, Match = VolumeMatch.Unique, Problem = null }
                : left with { HasClone = false, CopyForgottenUtc = now };
        }

        _fingerprint = null; // looked at afresh when it is connected
        return true;
    });

    /// <inheritdoc/>
    public string? VolumeIdOf(string path) => VolumeAt(Current(), path)?.Id;

    /// <inheritdoc/>
    public string? WhyNotWritable(string path)
    {
        var now = Current();
        var here = VolumeAt(now, path);

        // A pinned project's path under a letter its drive no longer has must not be written on whatever took the
        // letter, unless that drive has its own pinned project there.
        foreach (var project in now.Projects)
        {
            var home = now.Volumes.FirstOrDefault(v => v.Id == project.VolumeId);
            if (home == null || home.Id == here?.Id)
            {
                continue;
            }

            var old = home.PastRoots.Split(';', StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(root => !SameRoot(root, home.Root) && IsAtOrInside(path, Path.Combine(root + "\\", project.RelativePath)));
            if (old != null && (here == null || !now.Projects.Any(p => p.VolumeId == here.Id && IsAtOrInside(path, Path.Combine(here.Root!, p.RelativePath)))))
            {
                return $"the project {project.Name} is on {home.DisplayName}, which is {(home.Root is { } at ? $"at {at} now" : "not connected")}; {old}\\ is not that drive any more";
            }
        }

        if (here == null)
        {
            return null;
        }

        if (here.Match == VolumeMatch.Ambiguous)
        {
            return $"two drives report the same identity as {here.DisplayName}, so it is not certain which one this is";
        }

        var held = now.Projects.FirstOrDefault(p => p.VolumeId == here.Id && here.Match != VolumeMatch.Unique && IsAtOrInside(path, Path.Combine(here.Root!, p.RelativePath)));
        return held == null ? null : $"the drive of the project {held.Name} cannot be identified for certain";
    }

    /// <summary>The volume a full local path is on now.</summary>
    private static KnownVolume? VolumeAt(VolumeSnapshot now, string path)
    {
        string? root;
        try
        {
            root = Path.GetPathRoot(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        return string.IsNullOrEmpty(root) ? null : now.Volumes.FirstOrDefault(v => SameRoot(v.Root, root));
    }

    private bool Update(Func<bool> change)
    {
        lock (_gate)
        {
            Refresh();
            if (!change())
            {
                return false;
            }

            _snapshot = null;
            try
            {
                Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _fileTime = DateTime.MinValue; // what the user is told was not kept does not stay in memory either
                throw;
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private void Update(Action change) => Update(() =>
    {
        change();
        return true;
    });

    /// <summary>Reads the drives again when they may have changed. True when something did.</summary>
    private bool Refresh()
    {
        var reloaded = Reload();
        var fingerprint = _source.Fingerprint();
        if (!reloaded && _fingerprint != null && fingerprint == _fingerprint)
        {
            return false;
        }

        _snapshot = null;
        var seen = _source.Observe();
        var changed = Apply(seen);
        _fingerprint = fingerprint;
        _verified = _clock();
        if (changed)
        {
            try
            {
                Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Log(LogLevel.Warning, $"The drive library could not be saved: {ex.Message}");
            }
        }

        return changed || reloaded;
    }

    /// <summary>Takes what another process saved (the app, for the MCP server). Mount state is always read live.</summary>
    private bool Reload()
    {
        var time = _store.FileTimeUtc();
        if (time == _fileTime)
        {
            return false;
        }

        _fileTime = time;
        if (_store.Load() is not { } saved)
        {
            return false;
        }

        // A volume keeps the higher attachment count of the two, so an old number is never handed out again.
        var before = _volumes.Values.ToDictionary(v => v.Id, StringComparer.Ordinal);
        _volumes.Clear();
        foreach (var volume in saved.Volumes)
        {
            var known = before.GetValueOrDefault(volume.Id);
            _volumes[volume.Id] = volume with
            {
                Root = known?.Root,
                Generation = Math.Max(volume.Generation, known?.Generation ?? 0),
                Mount = known?.Generation > volume.Generation ? known.Mount : volume.Mount,
                HasClone = volume.HasClone || (_copies.TryGetValue(volume.Id, out var seen) && !(volume.CopyForgottenUtc >= seen)),
            };
        }

        _projects.Clear();
        foreach (var project in saved.Projects)
        {
            _projects[project.Id] = project;
        }

        _generation = Math.Max(_generation, saved.Generation);
        return true;
    }

    private bool Apply(IReadOnlyList<VolumeObservation> seen)
    {
        var now = _clock();
        var changed = false;
        var online = new HashSet<string>(StringComparer.Ordinal);

        // The same mount listed twice (two letters for one volume) is one volume; the first letter stands for it.
        var mounts = seen
            .GroupBy(o => o.VolumeName is { Length: > 0 } n ? n : o.Root, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderBy(o => o.Root, StringComparer.OrdinalIgnoreCase).First())
            .ToList();

        foreach (var group in mounts.GroupBy(IdOf, StringComparer.Ordinal))
        {
            var copies = group.OrderBy(o => o.Root, StringComparer.OrdinalIgnoreCase).ToList();
            for (var i = 0; i < copies.Count; i++)
            {
                // A clone is kept apart under its own id; neither is trusted.
                var id = i == 0 ? group.Key : $"{group.Key}-copy{i + 1}";
                online.Add(id);
                changed |= See(id, copies[i], copies.Count > 1, now);
            }
        }

        foreach (var gone in _volumes.Values.Where(v => v.IsOnline && !online.Contains(v.Id)).ToList())
        {
            _volumes[gone.Id] = gone with { Root = null, Mount = null, LastSeenUtc = now };
            changed = true;
        }

        if (changed)
        {
            _generation++;
            Trim();
        }

        return changed;
    }

    private bool See(string id, VolumeObservation o, bool cloned, DateTime now)
    {
        _volumes.TryGetValue(id, out var known);
        if (cloned)
        {
            _copies[id] = now;
        }

        var hasClone = cloned || known?.HasClone == true;
        var moved = known is { PartitionLength: > 0 } && o.PartitionLength > 0 && known.PartitionLength != o.PartitionLength;
        var strong = HasStrongIdentity(o);
        var (match, problem) = !strong
            ? (VolumeMatch.Weak, "It reports no usable identity, so it cannot be told from a similar drive.")
            : hasClone
                ? (VolumeMatch.Ambiguous, "Another drive with the same identity (a clone) was connected. Forget the drive you no longer use.")
                : moved
                    ? (VolumeMatch.Ambiguous, "It has a known identity but a different partition size, so it may be a copy.")
                    : (VolumeMatch.Unique, (string?)null);
        // One attachment seen by the app, the MCP server or the app after a restart is still one attachment.
        var same = known?.Mount != null && known.Mount == o.Mount && SameRoot(known.LastRoot, o.Root);
        var attached = !same && (known?.Root == null || !SameRoot(known.Root, o.Root) || known.Mount != o.Mount);
        var next = new KnownVolume(id, (known?.Generation ?? 0) + (attached ? 1 : 0), match)
        {
            Root = o.Root,
            LastRoot = o.Root,
            PastRoots = AddRoot(known?.PastRoots ?? string.Empty, o.Root),
            Nickname = known?.Nickname ?? string.Empty,
            Label = OutsideText.Line(o.Label),
            FileSystem = o.FileSystem,
            Model = OutsideText.Line(o.Model),
            Serial = o.Serial,
            TotalBytes = o.TotalBytes,
            PartitionLength = moved ? known!.PartitionLength : o.PartitionLength,
            LastSeenUtc = now,
            IsExternal = o.IsExternal,
            HasClone = hasClone,
            CopyForgottenUtc = known != null ? known.CopyForgottenUtc : _forgotten.TryGetValue(IdentityOf(id), out var forgotten) ? forgotten : null,
            Mount = o.Mount,
            Problem = problem,
        };
        _volumes[id] = next;
        return known == null || next with { LastSeenUtc = known.LastSeenUtc } != known;
    }

    private static string AddRoot(string past, string root)
    {
        var name = root.TrimEnd('\\');
        return string.Join(';', past.Split(';', StringSplitOptions.RemoveEmptyEntries).Where(r => !SameRoot(r, name)).Append(name).TakeLast(26));
    }

    private void Trim()
    {
        var spare = _volumes.Count - MaxVolumes;
        if (spare <= 0)
        {
            return;
        }

        var kept = _projects.Values.Select(p => p.VolumeId).ToHashSet(StringComparer.Ordinal);
        foreach (var old in _volumes.Values.Where(v => !v.IsOnline && v.Nickname.Length == 0 && !kept.Contains(v.Id)).OrderBy(v => v.LastSeenUtc).Take(spare).ToList())
        {
            _volumes.Remove(old.Id);
        }
    }

    private void Save()
    {
        if (!_remember)
        {
            return;
        }

        _store.Save(new SavedVolumes(VolumeIdentityStore.Version, _generation, _volumes.Values.Select(v => v with { Root = null }).ToList(), _projects.Values.ToList()));
        _fileTime = _store.FileTimeUtc();
    }

    /// <summary>A partition identity and a file system serial, neither of them a filler value.</summary>
    internal static bool HasStrongIdentity(VolumeObservation o) => IsReal(o.PartitionId) && IsReal(o.Serial);

    /// <summary>Whether an identifier says anything: not empty, not one character repeated (all zeros, all F).</summary>
    internal static bool IsReal(string? value)
    {
        var text = (value ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToList();
        return text.Count >= 4 && text.Distinct().Count() > 1;
    }

    private static string IdOf(VolumeObservation o) => HasStrongIdentity(o)
        ? "vol-" + Hash(o.PartitionId!.ToUpperInvariant() + "|" + o.Serial!.ToUpperInvariant())
        : "weak-" + Hash(string.Join('|', o.PartitionId, o.Serial, o.VolumeName, o.FileSystem, o.TotalBytes));

    /// <summary>The identity a drive's id stands for: a copy has the id of the first with a number behind it.</summary>
    private static string IdentityOf(string id) => id.IndexOf("-copy", StringComparison.Ordinal) is > 0 and var at ? id[..at] : id;

    internal static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20].ToLowerInvariant();

    private static bool SameRoot(string? a, string? b) =>
        a != null && b != null && string.Equals(a.TrimEnd('\\'), b.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static bool IsAtOrInside(string path, string folder)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path).TrimEnd('\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        var parent = folder.TrimEnd('\\');
        return full.Equals(parent, StringComparison.OrdinalIgnoreCase) || full.StartsWith(parent + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether a folder on the way is a junction or symbolic link (it may lead to another drive).</summary>
    private static bool HasLinkBelow(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            path = Path.Combine(path, part);
            if (new DirectoryInfo(path) is { Exists: true, LinkTarget: not null })
            {
                return true;
            }
        }

        return false;
    }
}
