using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>Plans of verified copies (see <see cref="ICopyPlanner"/>). Folders and files are only listed, never opened.</summary>
public sealed class CopyPlanner(IVolumeIdentityService volumes, IRepairPlans plans, string? folder = null, Func<string, long>? freeBytes = null) : ICopyPlanner
{
    /// <summary>Most files in one plan; a bigger folder is copied in parts.</summary>
    public const int MaxFiles = 500_000;

    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false };

    private readonly string _folder = folder ?? CopyManifests.DefaultFolder();
    private readonly Func<string, long> _free = freeBytes ?? (root => new DriveInfo(root).AvailableFreeSpace);

    public RepairPlan PlanCopy(string source, string destination, string? principal = null, string? projectId = null, CancellationToken cancellationToken = default)
    {
        var now = volumes.Current();
        var route = new List<CopyLink>();
        var asked = Full(source);
        var from = Follow(now, asked, route);
        var single = File.Exists(ExactPath.For(from));
        if (!single && !Directory.Exists(ExactPath.For(from)))
        {
            throw new InvalidOperationException($"{from} does not exist.");
        }

        if (SourceProblem(from) is { } why)
        {
            throw new InvalidOperationException(why);
        }

        var origin = Place(now, from);
        var name = Path.GetFileName(asked) is { Length: > 0 } given ? given : string.Concat(origin.Volume.DisplayName.Split(Path.GetInvalidFileNameChars()));
        var to = Path.Combine(Follow(now, Full(destination), route), name);
        var end = Place(now, to);
        if (!single && VolumeRef.IsBelow(to, from))
        {
            throw new InvalidOperationException("A folder cannot be copied into itself.");
        }

        if (File.Exists(to) || Directory.Exists(to))
        {
            throw new InvalidOperationException($"{to} is there already. Nothing is ever overwritten: choose another folder.");
        }

        var manifest = single ? new CopyManifest(new[] { Describe(new FileInfo(from), string.Empty) }, Array.Empty<string>(), route, Array.Empty<CopyLink>(), Array.Empty<CopyLeftOut>())
            : List(now, from, origin.Relative.Length == 0, route, cancellationToken);
        CheckTarget(to, end.Volume, manifest.Files);
        var step = Step(Words(manifest, from, to), origin, end, new Dictionary<string, string>());
        var notes = Notes(origin.Volume, end.Volume);
        if (manifest.LeftOut.Count + manifest.Links.Count > 0)
        {
            notes.Insert(0, $"Left out, so this is not a full copy of the folder: {string.Join("; ", manifest.LeftOut.GroupBy(l => l.Why).Select(g => $"{CopyManifests.Count(g.Count(), "item")} ({g.Key})").Concat(manifest.Links.Count == 0 ? Array.Empty<string>() : new[] { $"{CopyManifests.Count(manifest.Links.Count, "link")} (links are not followed)" }))}. The list is under Files.");
        }

        // The copy of a pinned project counts as one: its restore check is kept with the project's other proofs.
        projectId ??= now.Projects.FirstOrDefault(p => p.VolumeId == origin.Volume.Id && p.RelativePath.Equals(origin.Relative, StringComparison.OrdinalIgnoreCase))?.Id;
        return Save($"Copy {name} to {end.Volume.DisplayName}", new[] { step }, now, new[] { manifest }, origin.Volume, end.Volume, notes, principal, projectId, to);
    }

    public IReadOnlyList<string> ModelFolders() => ModelStores.KnownFolders();

    public ModelStore? ReadModels(string folder)
    {
        var path = Full(folder);
        return ModelStores.Read(path);
    }

    public RepairPlan PlanModels(string folder, IReadOnlyList<string> models, string destination, string? principal = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(models);
        var now = volumes.Current();
        var route = new List<CopyLink>();
        var from = Follow(now, Full(folder), route);
        var to = Follow(now, Full(destination), route);
        var (origin, end) = (Place(now, from), Place(now, to));
        if (VolumeRef.IsBelow(to, from) || VolumeRef.IsBelow(from, to))
        {
            throw new InvalidOperationException("Choose a model folder outside the one the models are in.");
        }

        var store = ModelStores.Read(from) ?? throw new InvalidOperationException($"No models of Ollama or LM Studio are in {from}.");
        var chosen = models.Distinct(StringComparer.Ordinal).Select(m => store.Models.FirstOrDefault(s => s.Name == m) ?? throw new InvalidOperationException($"{m} is not in {from}.")).ToList();
        if (chosen.Count == 0)
        {
            throw new InvalidOperationException("Choose at least one model.");
        }

        if (chosen.FirstOrDefault(m => m.Problem != null) is { } broken)
        {
            throw new InvalidOperationException($"{broken.Name}: {broken.Problem}. Only complete models are moved.");
        }

        var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var manifests = new List<CopyManifest>();
        var steps = new List<RepairStep>();
        foreach (var model in chosen)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var files = model.Files.Where(listed.Add).Select(f => File(from, f)).ToList();
            var manifest = new CopyManifest(files, Array.Empty<string>(), route, Array.Empty<CopyLink>(), Array.Empty<CopyLeftOut>());
            var shared = model.Files.Count - files.Count;
            manifests.Add(manifest);
            steps.Add(Step(Words(manifest, from, to, model.Name, shared), origin, end,
                new Dictionary<string, string> { [CopyManifests.Store] = store.Kind, [CopyManifests.Model] = model.Name, [CopyManifests.Shared] = shared.ToString(CultureInfo.InvariantCulture) }));
        }

        CheckTarget(to, end.Volume, manifests.SelectMany(m => m.Files).ToList());
        var app = store.Kind == ModelStores.Ollama ? "Ollama" : "LM Studio";
        var notes = Notes(origin.Volume, end.Volume);
        notes.Insert(0, $"{app} must be closed while this runs. Winhance does not close it.");
        notes.Insert(1, "The originals are not removed. When the copies are checked and the models would load, this page offers to propose the originals for the Recycle Bin.");
        notes.Insert(2, store.Kind == ModelStores.Ollama
            ? $"Ollama looks for models where OLLAMA_MODELS says. Set it to {to} before you remove the originals; this plan does not change it."
            : $"LM Studio looks for models in the folder chosen in its settings. Choose {to} there before you remove the originals; this plan does not change it.");
        var others = store.Models.Except(chosen).Select(m => m.Problem == null ? m.Name : $"{m.Name} ({m.Problem})").ToList();
        notes.Insert(3, $"Only the models above are copied. Anything else in {from} stays there{(others.Count == 0 ? string.Empty : $", also the models {string.Join(", ", others.Take(10))}{(others.Count > 10 ? $" and {others.Count - 10} more" : string.Empty)}")}.");
        return Save($"Copy {CopyManifests.Count(steps.Count, "model")} to {end.Volume.DisplayName}", steps, now, manifests, origin.Volume, end.Volume, notes, principal, null, to);

        static CopyFile File(string root, string relative)
        {
            if (LinkBelow(root, relative) is { } link)
            {
                throw new InvalidOperationException($"{link} is a link to another place. Models are moved from the folder their files are really in.");
            }

            return Describe(new FileInfo(ExactPath.For(Path.Combine(root, relative))), relative) with { Sha256 = ModelStores.HashInName(relative) };
        }
    }

    /// <summary>What the user reads of one copy. Its numbers are written one way for everybody: an assistant's server makes the
    /// plan, and the app, which can be set to another language, compares it.</summary>
    /// <param name="model">Null when it is a folder or file.</param>
    /// <param name="shared">How many parts of the model are copied with one before it.</param>
    internal static RepairStep Words(CopyManifest manifest, string from, string to, string? model = null, int shared = 0)
    {
        var numbers = CultureInfo.InvariantCulture;
        var what = $"{CopyManifests.Count(manifest.Files.Count, "file", culture: numbers)}, {CopyManifests.Size(manifest.Bytes, numbers)}";
        var before = model == null ? $"{what} at {from}" : $"{what} in {from}{(shared == 0 ? string.Empty : $" ({CopyManifests.Count(shared, "shared part", culture: numbers)} with a model above)")}";
        return new RepairStep(
            model != null ? "copy model" : manifest.Files is [{ Path.Length: 0 }] ? "copy file" : "copy folder",
            model ?? to,
            before,
            $"the same {what}, each read back and checked, {(model == null ? "at" : "in")} {to}; the originals stay as they are");
    }

    private static RepairStep Step(RepairStep words, (KnownVolume Volume, string Relative) from, (KnownVolume Volume, string Relative) to, Dictionary<string, string> data)
    {
        data[CopyManifests.Source] = VolumeRef.Of(from.Volume.Id, from.Relative);
        data[CopyManifests.Target] = VolumeRef.Of(to.Volume.Id, to.Relative);
        return words with { Data = data };
    }

    private RepairPlan Save(string title, IReadOnlyList<RepairStep> steps, VolumeSnapshot now, IReadOnlyList<CopyManifest> manifests, KnownVolume from, KnownVolume to, IReadOnlyList<string> notes, string? principal, string? projectId, string target)
    {
        var named = steps.Zip(manifests, (step, manifest) =>
        {
            var (id, digest) = CopyManifests.Save(_folder, manifest with { Target = step.Data[CopyManifests.Target] });
            return step with { Data = new Dictionary<string, string>(step.Data) { [CopyManifests.Manifest] = id, [CopyManifests.ManifestDigest] = digest } };
        }).ToList();
        var ids = manifests.SelectMany(m => m.Route).Select(l => l.At[..l.At.IndexOf(':')]).Append(from.Id).Append(to.Id).Distinct(StringComparer.Ordinal);
        var recycles = RecycleBinInfo.Available(target);
        return plans.Save(RepairOperations.CopyVerified, title, named, p => p with
        {
            Principal = principal,
            ProjectId = projectId,
            Volumes = ids.ToDictionary(i => i, i => now.Volumes.First(v => v.Id == i).Generation, StringComparer.Ordinal),
            Notes = recycles ? notes : notes.Append("The destination has no Recycle Bin, so Winhance cannot take the copy back: you would delete it yourself.").ToList(),
            Reversible = recycles,
        });
    }

    private static List<string> Notes(KnownVolume from, KnownVolume to)
    {
        var notes = new List<string>();
        if (from.Id == to.Id)
        {
            notes.Add("Both places are on the same drive, so this does not protect against that drive failing.");
        }

        notes.Add($"Times, attributes and extra data streams are kept where {(to.FileSystem.Length > 0 ? to.FileSystem : "the destination")} can store them; what is lost is listed afterwards. Permissions are not copied, and encrypted files become ordinary ones.");
        if (to.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase))
        {
            notes.Add("On FAT32 the space is checked first but cannot be reserved.");
        }

        return notes;
    }

    private void CheckTarget(string to, KnownVolume volume, IReadOnlyList<CopyFile> files)
    {
        if (files.Count == 0)
        {
            throw new InvalidOperationException("There is nothing to copy.");
        }

        if (ChangeProposalRules.ProtectedDestination(to) is { } why)
        {
            throw new InvalidOperationException($"{to} is {why}. Choose another folder.");
        }

        if (volume.FileSystem.Equals("FAT32", StringComparison.OrdinalIgnoreCase) && files.FirstOrDefault(f => f.Size >= uint.MaxValue) is { } big)
        {
            throw new InvalidOperationException($"{volume.DisplayName} is FAT32, which cannot hold a file of 4 GB or more ({Path.GetFileName(big.Path)} is {CopyManifests.Size(big.Size)}).");
        }

        var (needed, free) = (RoomFor(files), _free(volume.Root!));
        if (free < needed)
        {
            throw new InvalidOperationException($"{volume.DisplayName} has {CopyManifests.Size(free)} free and this needs {CopyManifests.Size(needed)}.");
        }
    }

    /// <summary>Why a place may not be copied. Winhance can read more than the user can, and a copy has the permissions of
    /// its new folder, so Windows' own files (its password store is among them) stay where they are.</summary>
    internal static string? SourceProblem(string path) =>
        VolumeRef.IsBelow(path, Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ? $"{path} is part of Windows and is not copied." : null;

    /// <summary>What files take on a drive, with a little to spare for whole clusters.</summary>
    internal static long RoomFor(IEnumerable<CopyFile> files) => files.Sum(f => f.Size + 4096) + (4 << 20);

    private static CopyFile Describe(FileInfo file, string relative) => new(relative, file.Length, file.LastWriteTimeUtc.Ticks);

    /// <summary>Whether a folder still holds exactly what a list says: the same files with the same sizes and times, the same
    /// folders and links. Nothing is opened.</summary>
    internal static bool IsAsListed(VolumeSnapshot now, string folder, CopyManifest manifest)
    {
        var here = List(now, folder, Place(now, folder).Relative.Length == 0, new List<CopyLink>(), CancellationToken.None);
        return here.Files.ToHashSet().SetEquals(manifest.Files) && here.Folders.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(manifest.Folders)
            && here.Links.ToHashSet().SetEquals(manifest.Links) && here.LeftOut.ToHashSet().SetEquals(manifest.LeftOut);
    }

    private static CopyManifest List(VolumeSnapshot now, string from, bool wholeDrive, List<CopyLink> route, CancellationToken cancellationToken)
    {
        var (files, folders, links, leftOut) = (new List<CopyFile>(), new List<string>(), new List<CopyLink>(), new List<CopyLeftOut>());
        var pending = new Stack<string>();
        pending.Push(string.Empty);
        while (pending.TryPop(out var at))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileSystemInfo[] items;
            try
            {
                items = new DirectoryInfo(ExactPath.For(Path.Combine(from, at))).GetFileSystemInfos("*", Everything);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException && at.Length > 0)
            {
                leftOut.Add(new CopyLeftOut(at, ex is UnauthorizedAccessException ? "access is denied" : "it cannot be read"));
                continue;
            }

            foreach (var item in items)
            {
                var relative = at.Length == 0 ? item.Name : at + "\\" + item.Name;
                if (wholeDrive && at.Length == 0 && (item.Name.StartsWith('$') || item.Name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase)))
                {
                    leftOut.Add(new CopyLeftOut(relative, "Windows' own"));
                }
                else if (!VolumeRef.IsPlain(relative))
                {
                    leftOut.Add(new CopyLeftOut(relative, "its name cannot be used in Windows"));
                }
                else if (ExactPath.IsLink(item))
                {
                    links.Add(new CopyLink(Locate(now, Path.Combine(from, relative)), item.LinkTarget!));
                }
                else if (ExactPath.IsOnlineOnly(item.Attributes))
                {
                    leftOut.Add(new CopyLeftOut(relative, "only online: reading it would download it"));
                }
                else if (item is FileInfo file)
                {
                    files.Add(Describe(file, relative));
                }
                else
                {
                    folders.Add(relative);
                    pending.Push(relative);
                }

                if (files.Count + folders.Count + links.Count > MaxFiles)
                {
                    throw new InvalidOperationException($"There are more than {MaxFiles:N0} files. Copy the folders in it one by one.");
                }
            }
        }

        return new CopyManifest(files, folders, route, links, leftOut);
    }

    private static string Full(string path)
    {
        var text = (path ?? string.Empty).Trim().Trim('"');
        if (!Path.IsPathFullyQualified(text) || text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Give the full path of a folder on a drive of this PC.");
        }

        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(text));
        return full.IndexOf(':', 2) < 0 ? full : throw new InvalidOperationException("A data stream cannot be copied by itself.");
    }

    private static (KnownVolume Volume, string Relative) Place(VolumeSnapshot now, string path)
    {
        var at = VolumeRef.Find(now, path) ?? throw new InvalidOperationException($"The drive of {path} is not a drive Winhance knows.");
        return at.Volume.Match == VolumeMatch.Unique ? at : throw new InvalidOperationException($"{at.Volume.DisplayName}: {at.Volume.Problem}");
    }

    private static string Locate(VolumeSnapshot now, string path)
    {
        var (volume, relative) = Place(now, path);
        return VolumeRef.Of(volume.Id, relative);
    }

    /// <summary>The path with every link on the way replaced by where it points, and the links noted.</summary>
    private static string Follow(VolumeSnapshot now, string path, List<CopyLink> route)
    {
        for (var hops = 0; hops < 16; hops++)
        {
            var (real, link) = FirstLink(path);
            if (link == null)
            {
                return real;
            }

            var at = Locate(now, link.FullName);
            if (route.All(l => l.At != at))
            {
                route.Add(new CopyLink(at, link.LinkTarget!));
            }

            var next = link.ResolveLinkTarget(returnFinalTarget: false)?.FullName ?? throw new InvalidOperationException($"{link.FullName} is a link that leads nowhere.");
            path = Full(real.Length > link.FullName.Length ? Path.Combine(next, real[(link.FullName.Length + 1)..]) : next);
        }

        throw new InvalidOperationException($"{path} goes through too many links.");
    }

    /// <summary>The path with short names (<c>PROGRA~1</c>) written out, and the first link on it.</summary>
    private static (string Path, DirectoryInfo? Link) FirstLink(string path)
    {
        var at = Path.GetPathRoot(path)!;
        var parts = path[at.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Contains('~') && Directory.Exists(at) && Directory.GetFileSystemEntries(at, parts[i]) is { Length: 1 } entry)
            {
                parts[i] = Path.GetFileName(entry[0]);
            }

            at = Path.Combine(at, parts[i]);
            if (new DirectoryInfo(at) is { LinkTarget: not null } link)
            {
                return (Path.Combine(at, Path.Combine(parts[(i + 1)..])), link);
            }
        }

        return (at, null);
    }

    /// <summary>The first link below a folder on the way to a file, or the file itself when it is one.</summary>
    private static string? LinkBelow(string root, string relative)
    {
        var at = root;
        foreach (var part in relative.Split('\\'))
        {
            at = Path.Combine(at, part);
            if (new FileInfo(at).LinkTarget != null)
            {
                return at;
            }
        }

        return null;
    }
}
