using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>The whole step has to stop here (a drive is gone, a link moved, the disk is full). What was copied is kept.</summary>
internal sealed class CopyStoppedException(string message) : Exception(message);

/// <summary>
/// One copy_verified step on the drives as they are now: where its files are, and what must stay so while it runs.
/// </summary>
internal sealed class CopyJob
{
    private readonly IVolumeIdentityService _volumes;
    private readonly IModelRuntimes _runtimes;
    private readonly Dictionary<string, int> _attached;
    private readonly string _realSource;
    private readonly string _realTarget;
    private readonly string? _model;
    private readonly int _shared;

    /// <exception cref="CopyStoppedException">It cannot run now; the message is for the user.</exception>
    public CopyJob(RepairPlan plan, RepairStep step, string folder, IVolumeIdentityService volumes, IModelRuntimes runtimes, CopyManifest? cached = null)
    {
        _volumes = volumes;
        _runtimes = runtimes;
        var now = volumes.Current();
        Manifest = cached ?? CopyManifests.Load(folder, step.Data.GetValueOrDefault(CopyManifests.Manifest), step.Data.GetValueOrDefault(CopyManifests.ManifestDigest))
            ?? throw new CopyStoppedException("The list of files of this plan is missing or was changed. Make a new plan.");
        Id = step.Data[CopyManifests.Manifest];
        Store = step.Data.GetValueOrDefault(CopyManifests.Store);
        _model = step.Data.GetValueOrDefault(CopyManifests.Model);
        _shared = int.TryParse(step.Data.GetValueOrDefault(CopyManifests.Shared), out var shared) ? shared : 0;
        SourceRoot = VolumeRef.Resolve(now, step.Data.GetValueOrDefault(CopyManifests.Source)) ?? throw new CopyStoppedException("The drive with the originals is not connected.");
        TargetRoot = VolumeRef.Resolve(now, step.Data.GetValueOrDefault(CopyManifests.Target)) ?? throw new CopyStoppedException("The destination drive is not connected.");
        (SourceVolume, _) = VolumeRef.Find(now, SourceRoot)!.Value;
        (TargetVolume, _) = VolumeRef.Find(now, TargetRoot)!.Value;
        _realSource = Real(SourceVolume, SourceRoot);
        _realTarget = Real(TargetVolume, TargetRoot);
        _attached = now.Volumes.Where(v => plan.Volumes.ContainsKey(v.Id)).ToDictionary(v => v.Id, v => v.Generation, StringComparer.Ordinal);
    }

    public CopyManifest Manifest { get; }

    /// <summary>Gets the manifest's id: it names the step's files.</summary>
    public string Id { get; }

    /// <summary>Gets which app's models it copies; null for an ordinary copy.</summary>
    public string? Store { get; }

    public string SourceRoot { get; }

    public string TargetRoot { get; }

    public KnownVolume SourceVolume { get; }

    public KnownVolume TargetVolume { get; }

    /// <summary>Gets a value indicating whether a file keeps its id on the destination, so that it can be told from one
    /// put in its place.</summary>
    public bool HasFileIds => TargetVolume.FileSystem.Equals("NTFS", StringComparison.OrdinalIgnoreCase) || TargetVolume.FileSystem.Equals("ReFS", StringComparison.OrdinalIgnoreCase);

    public string Source(string relative) => ExactPath.For(relative.Length == 0 ? SourceRoot : Path.Combine(SourceRoot, relative));

    public string Target(string relative) => ExactPath.For(relative.Length == 0 ? TargetRoot : Path.Combine(TargetRoot, relative));

    /// <summary>What a plan has to say of it.</summary>
    public RepairStep Words() => CopyPlanner.Words(Manifest, SourceRoot, TargetRoot, _model, _shared);

    /// <summary>Where an unfinished copy is.</summary>
    public string Part(int index) => Path.Combine(Path.GetDirectoryName(Target(Manifest.Files[index].Path))!, CopyManifests.PartName(Id, index));

    /// <summary>What another app's running would spoil, or null.</summary>
    public string? RuntimeProblem() => Store != null && _runtimes.Running(Store) is { Count: > 0 } running
        ? $"{string.Join(", ", running)} is running and uses these models. Close it, then go on; Winhance does not close it."
        : null;

    /// <summary>A link that points somewhere else than when the plan was made, or null.</summary>
    /// <param name="all">The links inside the source too, not only those that lead to it.</param>
    public string? LinkProblem(bool all)
    {
        var now = _volumes.Current();
        foreach (var link in all ? Manifest.Route.Concat(Manifest.Links) : Manifest.Route)
        {
            var at = VolumeRef.Resolve(now, link.At);
            if (at == null || new FileInfo(ExactPath.For(at)).LinkTarget != link.Target)
            {
                return $"The link {at ?? link.At} does not point where it did when the plan was made, so the plan is not valid any more. Make a new one.";
            }
        }

        return null;
    }

    /// <summary>The drives are attached as they were when this started.</summary>
    /// <exception cref="CopyStoppedException">One is not.</exception>
    public void RequireDrives()
    {
        var now = _volumes.Current();
        foreach (var (id, generation) in _attached)
        {
            if (now.Volumes.FirstOrDefault(v => v.Id == id) is not { IsOnline: true, Match: VolumeMatch.Unique } volume || volume.Generation != generation)
            {
                throw new CopyStoppedException($"{now.Volumes.FirstOrDefault(v => v.Id == id)?.DisplayName ?? "A drive"} was disconnected. What was copied is kept: connect it again and continue.");
            }
        }
    }

    /// <summary>Whether an original really is where its path says: no part of the path became a link meanwhile.</summary>
    public bool IsRealSource(CopyFile file) => IsReal(Source(file.Path), file.Path.Length == 0 ? _realSource : Path.Combine(_realSource, file.Path));

    /// <summary>The same for the folder its copy goes to.</summary>
    public bool IsRealFolder(CopyFile file) =>
        IsReal(Path.GetDirectoryName(Target(file.Path))!, Path.GetDirectoryName(file.Path.Length == 0 ? _realTarget : Path.Combine(_realTarget, file.Path))!);

    /// <summary>Whether an original is as it was when the plan was made.</summary>
    public bool IsOriginal(CopyFile file) =>
        new FileInfo(Source(file.Path)) is { Exists: true, LinkTarget: null } info && info.Length == file.Size && info.LastWriteTimeUtc.Ticks == file.Modified && IsRealSource(file);

    /// <summary>Whether a copy is as it was left.</summary>
    /// <param name="strict">Read it when its file system has no lasting file ids.</param>
    public bool IsCopy(int index, CopyMark mark, bool strict)
    {
        var path = Target(Manifest.Files[index].Path);
        if (new FileInfo(path) is not { Exists: true, LinkTarget: null } info || info.Length != Manifest.Files[index].Size || (mark.Modified != null && info.LastWriteTimeUtc.Ticks != mark.Modified))
        {
            return false;
        }

        return mark.Id != null ? IdOf(path) == mark.Id : !strict || FileCopier.HashOf(path, default).Hash == mark.Hash;
    }

    public string? IdOf(string path) => HasFileIds && SafeDirectoryCopy.TryIdentify(path, out var id) ? $"{id.Volume:x}-{id.FileId:x}" : null;

    private static bool IsReal(string path, string expected) =>
        SafeDirectoryCopy.TryRealPath(path, out var real) && string.Equals(real.TrimEnd('\\'), expected.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The path as Windows opens it, from where the drive is mounted: links on it show as another path.</summary>
    private static string Real(KnownVolume volume, string path) =>
        SafeDirectoryCopy.TryRealPath(volume.Root!, out var root) && VolumeRef.IsBelow(path, volume.Root!)
            ? Path.Combine(root, path[Math.Min(path.Length, volume.Root!.TrimEnd('\\').Length + 1)..])
            : throw new CopyStoppedException($"{volume.DisplayName} cannot be read.");
}
