using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>Finds projects, tells their copies apart and compares them (see <see cref="IProjectInventory"/> and
/// <see cref="IWorkCoverage"/>). The last results are kept in memory only.</summary>
public sealed class ProjectInventoryService : IProjectInventory, IWorkCoverage
{
    private const int MostKept = 8;
    private const int MostCompared = 4;

    // What a new Godot project is called until someone names it: it ties nothing together.
    private const string UnnamedGodot = "New Game Project";

    // The surest tie first.
    private static readonly string[] KeyOrder = { "first", "guid", "remote", "name" };

    private readonly IVolumeIdentityService _volumes;
    private readonly ReadLimits _limits;
    private readonly ReadLimits _oneFolder;
    private readonly IVolumeLeases? _leases;
    private readonly ReadPace? _pace;
    private readonly string? _folder;
    private readonly List<ProjectInventoryResult> _recent = new();

    public ProjectInventoryService(IVolumeIdentityService volumes, IVolumeLeases? leases = null, ReadPace? pace = null)
        : this(volumes, ReadLimits.Default, ReadLimits.OneFolder, leases)
    {
        _pace = pace;
        _folder = AgentFiles.Folder("inventories");
    }

    internal ProjectInventoryService(IVolumeIdentityService volumes, ReadLimits limits, ReadLimits oneFolder, IVolumeLeases? leases = null)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _limits = limits;
        _oneFolder = oneFolder;
        _leases = leases;
    }

    /// <inheritdoc/>
    public InventoryRoot Find(string rootRef)
    {
        if (rootRef.StartsWith("prj-", StringComparison.Ordinal))
        {
            return _volumes.Locate(rootRef) is not { } at ? new InventoryRoot(null, null, "unknown_root", "No pinned project has that id.")
                : at.Path == null ? new InventoryRoot(null, at.Volume, at.State.ToString().ToLowerInvariant(), at.Problem)
                : new InventoryRoot(at.Path, at.Volume);
        }

        var colon = rootRef.IndexOf(':');
        var id = colon < 0 ? rootRef : rootRef[..colon];
        var relative = colon < 0 ? string.Empty : rootRef[(colon + 1)..].Replace('/', '\\').TrimEnd('\\');
        var volume = _volumes.Current().Volumes.FirstOrDefault(v => v.Id == id);
        if (volume == null)
        {
            return new InventoryRoot(null, null, "unknown_root", "No drive has that id. volume_list gives the ids of the drives.");
        }

        // Only plain names: no way up, no other drive, no device, no second stream of a file.
        if (relative.Length > 0 && relative.Split('\\').Any(p => p.Length == 0 || p.Trim('.', ' ').Length == 0 || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
        {
            return new InventoryRoot(null, volume, "invalid_root", "The path is not a plain path on the drive.");
        }

        return On(volume, relative);
    }

    /// <inheritdoc/>
    public InventoryRoot FindFolder(string folder)
    {
        var full = Path.IsPathFullyQualified(folder) ? SharedFile.FullPath(folder, folder) : null;
        var id = full == null ? null : _volumes.VolumeIdOf(full);
        var volume = _volumes.Current().Volumes.FirstOrDefault(v => v.Id == id);
        return volume?.Root == null
            ? new InventoryRoot(null, null, "unknown_root", "That folder is not on a drive of this PC.")
            : On(volume, Relative(volume, full!));
    }

    /// <inheritdoc/>
    public Task<ProjectInventoryResult> ScanAsync(InventoryRoot root, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        return root is { Folder: { } folder, Volume: { } volume }
            ? Task.Run(() => DriveWork.ReadAsync(_leases, new[] { volume.Id }, "Project search", token => Task.FromResult(Scan(root, folder, volume, progress, token)), cancellationToken, _pace), cancellationToken)
            : throw new ArgumentException("There is no folder to look through.", nameof(root));
    }

    /// <inheritdoc/>
    public ProjectInventoryResult? Recent(string id)
    {
        lock (_recent)
        {
            if (_recent.FirstOrDefault(r => r.Id == id) is { } mine)
            {
                return mine;
            }
        }

        // One scan answers every program that asked for it, and each asks its own server for the next page.
        return _folder != null && AgentFiles.IsId(id, "inv-") ? AgentFiles.Read<ProjectInventoryResult>(FileOf(id)) : null;
    }

    /// <inheritdoc/>
    public Task<WorkCoverage> CheckAsync(string folder, IReadOnlyList<string>? others = null, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        return Task.Run(
            () =>
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                if (new DirectoryInfo(full) is { Exists: true, LinkTarget: not null })
                {
                    return new WorkCoverage(full, CoverageDecision.Unknown, "It is a link to another place, which is not followed.");
                }

                var alive = Watch(full, _volumes.Current().Volumes.FirstOrDefault(v => v.Id == _volumes.VolumeIdOf(full)));
                alive();
                progress?.Report(0, 1, "projects");
                var pinned = Pinned().Select(p => p.Path!).ToList();
                var places = (others ?? pinned).Select(o => Path.TrimEndingDirectorySeparator(Path.GetFullPath(o))).ToList();
                using var reader = new CheckoutReader(_oneFolder, new ReadBudget(_oneFolder.ReadBytes), f => MayRead(full, f) || places.Concat(pinned).Contains(f, StringComparer.OrdinalIgnoreCase), alive, cancellationToken);
                if (others == null)
                {
                    lock (_recent)
                    {
                        places.AddRange(_recent.SelectMany(r => r.Projects).Where(p => p.Checkouts.Any(c => c.Folder.Equals(full, StringComparison.OrdinalIgnoreCase)))
                            .SelectMany(p => p.Checkouts).Where(c => c.Kind != CheckoutKind.PlayerBuild).Select(c => c.Folder));
                    }

                    var mine = KeysOf(reader, Probe(full, cancellationToken), cancellationToken);
                    places = places.Distinct(StringComparer.OrdinalIgnoreCase).Where(p => Directory.Exists(p) && AreTied(KeysOf(reader, Probe(p, cancellationToken), cancellationToken), mine)).ToList();
                }

                if (CheckoutAround(full, Path.GetPathRoot(full)!) is { } around)
                {
                    places.Insert(0, around); // a folder in a checkout: what was committed stays in its repository
                }

                var result = new CoverageReader(reader, _oneFolder, cancellationToken).Check(full, places, _oneFolder.LocalFiles); // a storage plan asks about every file
                alive();
                progress?.Report(1, 1, "projects");
                return result;
            },
            cancellationToken);
    }

    private ProjectInventoryResult Scan(InventoryRoot root, string folder, KnownVolume volume, IAgentJobProgress? progress, CancellationToken cancellationToken)
    {
        var alive = Watch(folder, volume);
        alive();
        var start = CheckoutAround(folder, volume.Root!) ?? folder;
        var found = ProjectFinder.Find(start, _limits, progress, alive, cancellationToken);
        var leftOut = found.LeftOut.ToList();
        if (start != folder)
        {
            leftOut.Add("The folder is inside a Git checkout, so that whole checkout was looked at.");
        }

        var pins = Pinned();
        using var reader = new CheckoutReader(_limits, new ReadBudget(_limits.ReadBytes), f => MayRead(start, f) || pins.Any(p => f.Equals(p.Path, StringComparison.OrdinalIgnoreCase)), alive, cancellationToken);

        // A repository takes in the engine projects inside it; everything else is a place of its own.
        var places = new List<Place>();
        foreach (var at in found.Places.OrderBy(p => p.Folder.Length))
        {
            var around = at.IsRepository || at.Build != null ? null
                : places.Where(p => p.Found.IsRepository && SharedFile.IsAtOrInside(at.Folder, p.Found.Folder)).MaxBy(p => p.Found.Folder.Length);
            if (around != null)
            {
                around.Engines.Add(at.Engine! with { Folder = Path.GetRelativePath(around.Found.Folder, at.Folder).Replace('\\', '/') });
            }
            else
            {
                places.Add(new Place(at));
            }
        }

        foreach (var place in places)
        {
            place.Keys.UnionWith(KeysOf(reader, place, cancellationToken));
        }

        // Pinned projects elsewhere on this PC are known places too, when they are the same project.
        foreach (var pin in pins)
        {
            var place = places.Where(p => p.Found.Folder.Equals(pin.Path, StringComparison.OrdinalIgnoreCase)
                || p.Engines.Any(e => Path.Combine(p.Found.Folder, e.Folder.Replace('/', '\\')).Equals(pin.Path, StringComparison.OrdinalIgnoreCase))).MaxBy(p => p.Found.Folder.Length);
            if (place == null && !SharedFile.IsAtOrInside(pin.Path!, start))
            {
                var elsewhere = Probe(pin.Path!, cancellationToken);
                elsewhere.Keys.UnionWith(KeysOf(reader, elsewhere, cancellationToken));
                if (places.Any(p => AreTied(p.Keys, elsewhere.Keys)))
                {
                    elsewhere.OutsideRoot = true;
                    places.Add(place = elsewhere);
                }
            }

            if (place != null)
            {
                place.PinnedId = pin.Project.Id;
            }
        }

        var families = new List<ProjectFamily>();
        var groups = Families(places).Where(g => g.Any(p => !p.OutsideRoot)).ToList();
        var done = 0;
        foreach (var group in groups)
        {
            progress?.Report(done, places.Count, "projects");
            families.Add(Describe(group, reader, alive, cancellationToken));
            done += group.Count;
        }

        alive();
        progress?.Report(places.Count, places.Count, "projects");
        families = families.OrderByDescending(f => f.Checkouts.Any(c => c.PinnedId != null)).ThenBy(f => f.Choice == "no_source").ThenBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Id, StringComparer.Ordinal).ToList();
        var result = new ProjectInventoryResult("inv-" + Guid.NewGuid().ToString("N"), root, volume.Generation, DateTime.UtcNow, AgentFiles.Hash(volume.Generation + JsonSerializer.Serialize(families, AgentFiles.Json)), families)
        {
            Folders = found.Folders,
            IsPartial = found.IsPartial,
            LeftOut = leftOut,
        };
        lock (_recent)
        {
            _recent.Insert(0, result);
            _recent.RemoveRange(Math.Min(MostKept, _recent.Count), Math.Max(0, _recent.Count - MostKept));
        }

        Share(result);
        return result;
    }

    /// <summary>Keeps a result where the other programs of this user find it.</summary>
    private void Share(ProjectInventoryResult result)
    {
        if (_folder == null)
        {
            return;
        }

        try
        {
            AgentFiles.Write(FileOf(result.Id), result);
            foreach (var old in new DirectoryInfo(_folder).GetFiles("inv-*.json").OrderByDescending(f => f.LastWriteTimeUtc).Skip(MostKept))
            {
                old.Delete();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // This program still has it.
        }
    }

    private string FileOf(string id) => Path.Combine(_folder!, id + ".json");

    private ProjectFamily Describe(List<Place> group, CheckoutReader reader, Action alive, CancellationToken cancellationToken)
    {
        var volumes = _volumes.Current().Volumes;
        var rows = group.OrderBy(p => p.Found.Folder, StringComparer.OrdinalIgnoreCase).Select(place =>
        {
            alive();
            var volumeId = _volumes.VolumeIdOf(place.Found.Folder);
            var volume = volumes.FirstOrDefault(v => v.Id == volumeId);
            var relative = volume == null ? place.Found.Folder : Relative(volume, place.Found.Folder);
            var repository = place.Found.IsRepository ? reader.Repository(place.Found.Folder, out _) : null;
            var work = place.Found.Build != null && repository == null
                ? new LocalWork { FilesRead = false, StagedRead = false, CommitsRead = false, Unknown = new[] { "It is an exported game; its files were not compared." } }
                : reader.Read(place.Found.Folder).Work;
            return new Row(place, "chk-" + AgentFiles.Hash(volumeId + "|" + relative.ToUpperInvariant()), volume, relative, repository, work);
        }).ToList();

        // A folder link or a letter given twice can lead to the same place again.
        rows = rows.DistinctBy(r => r.Id).ToList();
        var order = CheckoutRanking.Rank(rows.Select(r => Facts(r, rows)).ToList());
        var ranked = order.Ranked.Select(o => (Row: rows.Single(r => r.Id == o.Id), o.Kind, o.Because)).ToList();
        var comparer = new CoverageReader(reader, _limits, cancellationToken);
        var checkouts = ranked.Select(o =>
        {
            var commit = o.Row.Repository?.Head;
            return new ProjectCheckout(o.Row.Id, o.Row.Place.Found.Folder, o.Kind)
            {
                VolumeId = o.Row.Volume?.Id,
                RelativePath = o.Row.Relative,
                VolumeCertain = o.Row.Volume?.Match == VolumeMatch.Unique,
                PinnedId = o.Row.Place.PinnedId,
                OutsideRoot = o.Row.Place.OutsideRoot,
                Branch = o.Row.Repository?.Branch,
                Commit = commit?.Hex(o.Row.Repository!.Store.IdSize),
                CommitUtc = commit is { } id ? o.Row.Repository!.Store.Commit(id)?.Utc : null,
                Remote = RemoteAddress.Public(o.Row.Repository?.Store.Remote),
                Engines = o.Row.Place.Engines,
                Work = o.Row.Work,
                Because = o.Because,
                Coverage = o.Kind == CheckoutKind.PlayerBuild
                    ? new WorkCoverage(o.Row.Place.Found.Folder, CoverageDecision.Unknown, "It is an exported game; its files were not compared.")
                    : comparer.Check(o.Row.Place.Found.Folder, Others(o.Row, ranked.Select(r => r.Row))),
            };
        }).ToList();
        var first = checkouts[0];
        var engine = checkouts.SelectMany(c => c.Engines).FirstOrDefault();
        var build = group.Select(p => p.Found.Build).FirstOrDefault(b => b != null);
        var name = engine?.Name ?? build?.Name ?? first.Remote?.Split('/')[^1] ?? Path.GetFileName(first.Folder);
        var key = group.SelectMany(p => p.Keys).Where(k => !k.StartsWith("store:", StringComparison.Ordinal)).OrderBy(k => Array.IndexOf(KeyOrder, k.Split(':')[0])).ThenBy(k => k, StringComparer.Ordinal).FirstOrDefault();
        return new ProjectFamily("grp-" + AgentFiles.Hash(key ?? rows[0].Id), name.Length > 0 ? name : first.Folder,
            engine?.Engine ?? build?.Engine ?? (first.Kind == CheckoutKind.Copy ? "Folder" : "Git"), order.WorkIn, order.Choice, order.Reason, checkouts)
        {
            Matches = Matches(ranked.Select(r => r.Row).ToList(), checkouts),
        };
    }

    /// <summary>The places a checkout is compared with: those with a repository or files of their own, the best first.</summary>
    private static List<string> Others(Row row, IEnumerable<Row> ranked) => ranked
        .Where(o => o != row && !o.Place.IsBuild && (row.Repository == null || o.Repository?.Store != row.Repository.Store))
        .DistinctBy(o => o.Repository?.Store.Folder ?? o.Place.Found.Folder, StringComparer.OrdinalIgnoreCase)
        .Take(MostCompared).Select(o => o.Place.Found.Folder).ToList();

    private static CheckoutFacts Facts(Row row, IReadOnlyList<Row> all)
    {
        var repository = row.Repository;
        var others = all.Where(o => o.Repository is { Head: not null } r && r.Store != repository?.Store).ToList();
        return new CheckoutFacts(row.Id)
        {
            Fixed = row.Place.IsBuild ? CheckoutKind.PlayerBuild : repository?.IsBare == true ? CheckoutKind.BareRepository : repository?.IsSubmodule == true ? CheckoutKind.Submodule : null,
            IsPinned = row.Place.PinnedId != null,
            VolumeCertain = row.Volume?.Match == VolumeMatch.Unique,
            HasHistory = repository != null,
            Branch = repository?.Branch,
            HasOwnChanges = row.Work.HasOwnChanges && repository != null,
            Commits = (repository == null ? 0 : others.Count(o => repository.Store.Objects.Has(o.Repository!.Head!.Value)), others.Count),
            IsHeldElsewhere = repository?.Head is { } head && others.Any(o => o.Repository!.Store.Objects.Has(head)),
            HasProjectFile = row.Place.Engines.Count > 0,
            IsLinked = repository?.IsLinked == true,
            RepositoryIsHere = repository?.IsLinked == true && all.Any(o => o.Repository is { IsLinked: false } r && r.Store == repository.Store),
        };
    }

    /// <summary>Why the places are one project: each one against the first, and what the comparisons showed.</summary>
    private static List<ProjectMatch> Matches(IReadOnlyList<Row> rows, IReadOnlyList<ProjectCheckout> checkouts)
    {
        var matches = new List<ProjectMatch>();
        var ids = checkouts.ToDictionary(c => c.Folder, c => c.Id, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < rows.Count; i++)
        {
            if (i > 0)
            {
                var (to, from) = (rows[0], rows[i]);
                foreach (var key in from.Place.Keys.Intersect(to.Place.Keys).Order(StringComparer.Ordinal))
                {
                    var (kind, detail) = key.Split(':')[0] switch
                    {
                        "store" => ("same_repository", "One is a worktree of the other."),
                        "first" => ("same_history", "Both begin with the same first commit."),
                        "guid" => ("same_project_guid", (string?)null),
                        "remote" => ("same_remote_address", "The address alone does not show that the work is the same."),
                        _ => ("same_name", "A name alone does not show that the work is the same."),
                    };
                    matches.Add(new ProjectMatch(checkouts[i].Id, checkouts[0].Id, kind, "match", detail));
                }
            }

            foreach (var comparison in checkouts[i].Coverage.Comparisons.Where(c => ids.ContainsKey(c.Other)))
            {
                matches.AddRange(comparison.Checks.Take(5).Select(c => new ProjectMatch(checkouts[i].Id, ids[comparison.Other], c.Kind, c.Result, c.Detail == null ? c.Name : $"{c.Name}: {c.Detail}")));
            }
        }

        return matches;
    }

    /// <summary>Whether two places may be one project. A name alone does not tie two histories that begin differently.</summary>
    private static bool AreTied(HashSet<string> a, HashSet<string> b) =>
        a.Overlaps(b) && (a.Any(k => !IsName(k) && b.Contains(k)) || !a.Any(IsFirst) || !b.Any(IsFirst));

    private static bool IsName(string key) => key.StartsWith("name:", StringComparison.Ordinal);

    private static bool IsFirst(string key) => key.StartsWith("first:", StringComparison.Ordinal);

    /// <summary>Puts the places of one project together: those that share a repository, first commit, GUID or remote, then
    /// those that share a name. A copy without Git or an exported game joins by name only when one project has that name.</summary>
    private static List<List<Place>> Families(List<Place> places)
    {
        var groups = new List<List<Place>>();
        foreach (var place in places.Where(p => p.Found.Build == null || p.Found.IsRepository))
        {
            Join(groups.Where(g => g.Any(p => p.Keys.Any(k => !IsName(k) && place.Keys.Contains(k)))).Append(new List<Place> { place }).ToList());
        }

        foreach (var name in groups.SelectMany(g => g).SelectMany(p => p.Keys).Where(IsName).Distinct().Order(StringComparer.Ordinal).ToList())
        {
            var named = groups.Where(g => g.Any(p => p.Keys.Contains(name))).ToList();
            var histories = named.Where(g => g.Any(p => p.Keys.Any(IsFirst))).ToList();
            Join(histories.Count < 2 ? named : named.Except(histories).ToList());
        }

        foreach (var place in places.Where(p => p.Found.Build != null && !p.Found.IsRepository))
        {
            var build = place.Found.Build!;
            var named = groups.Where(g => g.Any(p => p.Engines.Any(e => e.Engine == build.Engine && Plain(e.Name) == Plain(build.Name)) || (p.Found.Build is { } b && b.Engine == build.Engine && Plain(b.Name) == Plain(build.Name)))).ToList();
            if (named.Count == 1)
            {
                place.Keys.Add($"name:{build.Engine}:{Plain(build.Name)}");
                named[0].ForEach(p => p.Keys.Add($"name:{build.Engine}:{Plain(build.Name)}"));
                named[0].Add(place);
            }
            else
            {
                groups.Add(new List<Place> { place });
            }
        }

        return groups;

        void Join(List<List<Place>> some)
        {
            groups.RemoveAll(some.Contains);
            if (some.Count > 0)
            {
                groups.Add(some.SelectMany(g => g).ToList());
            }
        }
    }

    /// <summary>What ties a place to its copies: its repository and first commit, project GUIDs, names and remote.</summary>
    private static HashSet<string> KeysOf(CheckoutReader reader, Place place, CancellationToken cancellationToken)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (place.Found.IsRepository && reader.Repository(place.Found.Folder, out _) is { } repository)
        {
            keys.Add("store:" + repository.Store.Folder.ToUpperInvariant());
            if ((repository.Head ?? repository.Store.Refs.Values.FirstOrDefault()) is { IsZero: false } head && repository.Store.First(head, cancellationToken) is { } first)
            {
                keys.Add("first:" + first.Hex(repository.Store.IdSize));
            }

            if (RemoteAddress.Key(repository.Store.Remote) is { } remote)
            {
                keys.Add("remote:" + remote);
            }
        }

        foreach (var engine in place.Engines)
        {
            if (engine.ProjectGuid != null)
            {
                keys.Add("guid:" + engine.ProjectGuid.ToUpperInvariant());
            }
            else if (engine.Name != UnnamedGodot)
            {
                keys.Add($"name:{engine.Engine}:{Plain(engine.Name)}");
            }
        }

        return keys;
    }

    private static string Plain(string name) => new(name.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>One folder as a place, without looking further in. Inside a checkout, it is that checkout.</summary>
    private static Place Probe(string folder, CancellationToken cancellationToken)
    {
        var at = CheckoutAround(folder, Path.GetPathRoot(folder)!) ?? folder;
        var names = Names(folder);
        var engine = EngineReader.Read(folder, names, cancellationToken);
        var repository = at != folder || names.Contains(".git", StringComparer.OrdinalIgnoreCase) || (names.Contains("HEAD") && names.Contains("objects") && names.Contains("refs"));
        var place = new Place(new FoundPlace(at, repository, at == folder ? engine : null, engine == null ? EngineReader.ReadBuild(folder, names) : null));
        if (engine != null && at != folder)
        {
            place.Engines.Add(engine with { Folder = Path.GetRelativePath(at, folder).Replace('\\', '/') });
        }

        return place;

        static List<string> Names(string folder)
        {
            try
            {
                return Directory.EnumerateFileSystemEntries(folder).Select(p => Path.GetFileName(p)).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new List<string>();
            }
        }
    }

    /// <summary>The checkout a folder belongs to, when it is not one itself. A repository further up that tracks nothing
    /// in the folder (a home folder kept in Git) does not count.</summary>
    private static string? CheckoutAround(string folder, string root)
    {
        if (HasGit(folder))
        {
            return null;
        }

        for (var at = Path.GetDirectoryName(folder); at != null && at.Length >= root.Length; at = Path.GetDirectoryName(at))
        {
            if (HasGit(at))
            {
                return Tracks(at, Path.GetRelativePath(at, folder).Replace('\\', '/') + "/") ? at : null;
            }
        }

        return null;

        static bool Tracks(string at, string below)
        {
            using var reader = new CheckoutReader(ReadLimits.Default, new ReadBudget(0), _ => false, () => { }, CancellationToken.None);
            return reader.Repository(at, out _) is { } repository
                && GitIndexFile.Read(Path.Combine(repository.GitFolder, "index"), repository.Store.IdSize, out _)?.Entries.Any(e => e.Path.StartsWith(below, StringComparison.OrdinalIgnoreCase)) == true;
        }

        static bool HasGit(string at) => File.Exists(Path.Combine(at, ".git")) || File.Exists(Path.Combine(at, ".git", "HEAD"));
    }

    private List<ProjectLocation> Pinned() => _volumes.Current().Projects.Select(p => _volumes.Locate(p.Id)).OfType<ProjectLocation>().Where(l => l is { State: ProjectState.Ready, Path: not null }).ToList();

    /// <summary>A check that the drive is still attached as it was when the reading began.</summary>
    private Action Watch(string folder, KnownVolume? volume) => () =>
    {
        var now = volume == null ? null : _volumes.Current().Volumes.FirstOrDefault(v => v.Id == volume.Id);
        if ((volume != null && (now?.Root == null || now.Generation != volume.Generation)) || !Directory.Exists(folder))
        {
            throw new DirectoryNotFoundException(volume == null || now?.Root != null ? "The folder is not there any more." : $"{volume.DisplayName} was removed or replaced while it was read.");
        }
    };

    private static InventoryRoot On(KnownVolume volume, string relative)
    {
        if (volume.Root is not { } root)
        {
            return new InventoryRoot(null, volume, "offline", $"{volume.DisplayName} is not connected.");
        }

        if (volume.Match == VolumeMatch.Ambiguous)
        {
            return new InventoryRoot(null, volume, "ambiguous", volume.Problem);
        }

        var folder = relative.Length == 0 ? root : Path.Combine(root, relative);
        return !Directory.Exists(folder) ? new InventoryRoot(null, volume, "missing", "That folder is not there.")
            : HasLink(root, relative) ? new InventoryRoot(null, volume, "link", "The path goes through a link to another place. Name the real folder.")
            : new InventoryRoot(folder, volume);
    }

    private static string Relative(KnownVolume volume, string folder) => Path.GetRelativePath(volume.Root ?? Path.GetPathRoot(folder)!, folder) is var path && path == "." ? string.Empty : path;

    /// <summary>Inside the folder that is looked through, and not by way of a link.</summary>
    private static bool MayRead(string root, string folder) => SharedFile.IsAtOrInside(folder, root) && !HasLink(root, Path.GetRelativePath(root, folder));

    private static bool HasLink(string root, string relative)
    {
        var path = root;
        foreach (var part in relative.Split('\\', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."))
        {
            path = Path.Combine(path, part);
            if (new DirectoryInfo(path) is { Exists: true, LinkTarget: not null })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>A found place while its project is put together.</summary>
    private sealed class Place(FoundPlace found)
    {
        public FoundPlace Found { get; } = found;

        public List<EngineProject> Engines { get; } = found.Engine == null ? new() : new() { found.Engine };

        /// <summary>Gets a value indicating whether it is an exported game and nothing else: a repository may keep one beside
        /// the project it was made from.</summary>
        public bool IsBuild => Found.Build != null && Engines.Count == 0;

        public HashSet<string> Keys { get; } = new(StringComparer.Ordinal);

        public string? PinnedId { get; set; }

        public bool OutsideRoot { get; set; }
    }

    private sealed record Row(Place Place, string Id, KnownVolume? Volume, string Relative, GitRepository? Repository, LocalWork Work);
}
