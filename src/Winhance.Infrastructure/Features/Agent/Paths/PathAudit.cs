using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>Finds what a moved project left behind (see <see cref="IPathAudit"/>).</summary>
public sealed class PathAudit(IVolumeIdentityService volumes, IPathSources sources, IRepairPlans plans, IVolumeLeases? leases = null, ReadPace? pace = null) : IPathAudit
{
    /// <summary>Most missing assets listed whose place is not known.</summary>
    private const int MaxUnknownAssets = 100;

    private const int MaxShortcut = 1024 * 1024;

    private static readonly EnumerationOptions Everything = new() { IgnoreInaccessible = true, AttributesToSkip = 0 };

    /// <summary>Folders that hold thousands of items and no links a person made.</summary>
    private static readonly HashSet<string> NoLinks = new(new[] { ".git", ".godot", "node_modules", "Library", "Temp", "Intermediate", "DerivedDataCache", "obj", "bin" }, StringComparer.OrdinalIgnoreCase);

    public Task<PathAuditReport?> AuditAsync(string projectId, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => DriveWork.ReadAsync(leases, new[] { volumes.Locate(projectId)?.Volume is { IsOnline: true } v ? v.Id : null }, "Path check", token => Task.FromResult(Audit(projectId, progress, token)), cancellationToken, pace), cancellationToken);

    public RepairPlan? Propose(PathAuditReport report, string? principal = null)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (report.Steps.Count == 0)
        {
            return null;
        }

        var fixes = report.Broken.Count(b => b.After != null);
        var left = report.Broken.Count - fixes;
        var programs = report.Steps.Select(s => s.Data.GetValueOrDefault(PatchRefsOperation.CloseKey)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var notes = new List<string> { "Only these fields change, and only while they still are as shown. Undo puts the old folders back, field by field." };
        if (programs.Count > 0)
        {
            notes.Add($"Close {string.Join(", ", programs)} first: a program that runs would write its own list over the change.");
        }

        if (left > 0)
        {
            notes.Add($"{left} more places name an old folder and are not changed here; the Path fixes page says why.");
        }

        return plans.Save(PatchRefsOperation.OperationName, $"Fix {fixes} {(fixes == 1 ? "path" : "paths")} of {report.Project.Name}", report.Steps, p => p with
        {
            Principal = principal,
            ProjectId = report.Project.Id,
            Volumes = report.Volumes,
            Notes = notes,
        });
    }

    private PathAuditReport? Audit(string projectId, IAgentJobProgress? progress, CancellationToken cancel)
    {
        var now = volumes.Current();
        if (volumes.Locate(projectId) is not { } at)
        {
            return null;
        }

        var moves = PathMoves.Of(volumes).Select(m => (Move: m, Matcher: new PathMatcher(m))).ToList();
        var own = moves.Where(m => m.Move.Project.Id == projectId).ToList();
        var ready = now.Projects.Select(p => volumes.Locate(p.Id)).OfType<ProjectLocation>().Where(p => p.State == ProjectState.Ready).ToList();
        var (broken, steps, gaps, hubVersions) = (new List<BrokenPath>(), new List<RepairStep>(), new List<string>(), new HashSet<string>(StringComparer.Ordinal));
        if (!sources.SeesAllTasks)
        {
            gaps.Add("Scheduled tasks that only administrators may read, such as a backup that runs as SYSTEM. The Path fixes page shows them when Winhance-FS runs as administrator.");
        }

        // 1. Files whose fields can be changed: the apps' lists, and the settings of every pinned project. A project's own
        //    files may name any moved project; other places are only searched for this one.
        var places = PathPlaces.OfApps(sources).Select(p => (Place: p, Moves: own))
            .Concat(ready.SelectMany(r => PathPlaces.OfProject(r.Project.Id, r.Path!).Select(p => (Place: p, Moves: r.Project.Id == projectId ? moves : own))))
            .DistinctBy(p => p.Place.File, StringComparer.OrdinalIgnoreCase)
            .Where(p => (p.Moves.Count > 0 || p.Place.Source == "unity_hub") && (File.Exists(p.Place.File) || PathText.IsCutShort(p.Place))).ToList();
        for (var i = 0; i < places.Count; i++)
        {
            cancel.ThrowIfCancellationRequested();
            progress?.Report(i, places.Count, "files");
            try
            {
                Look(places[i].Place, places[i].Moves, at, broken, steps, gaps, hubVersions);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
            {
                gaps.Add($"{places[i].Place.File}: {ex.Message}");
            }
        }

        // A write that was cut short can have taken away the file its project is recognised by, so it is not among these.
        gaps.AddRange(PathPlaces.OfProjects(now).Where(p => ready.All(r => r.Project.Id != p.ProjectId) && PathText.IsCutShort(p))
            .Select(p => $"{p.File}: a path fix was interrupted here. Go on with it or undo it on the Repairs page; both put the file back."));

        // 2. Places that are only told about.
        if (own.Count > 0)
        {
            broken.AddRange(Shortcuts(own, cancel));
            broken.AddRange(History(own));
        }

        broken.AddRange(Links(sources.UserProfile, now, ready, projectId, moves, own, cancel));
        if (at.Volume is { } home)
        {
            try
            {
                broken.AddRange(TaskPaths.Read(sources.Tasks(), home, now));
            }
            catch (InvalidOperationException ex)
            {
                gaps.Add(ex.Message);
            }
        }

        // 3. Assets the project uses and no longer has.
        IReadOnlyList<MissingAsset> assets = Array.Empty<MissingAsset>();
        UnityFacts? unity = null;
        if (at is { State: ProjectState.Ready, Project.Engine: "Unity" or "Godot" })
        {
            var graph = AssetGraph.Read(at.Path!, at.Project.Engine == "Unity", n => progress?.Report(n, 0, "files"), cancel);
            unity = at.Project.Engine == "Unity" ? UnityProject.Read(at.Path!, graph, hubVersions) : null;
            gaps.AddRange(graph.Gaps);
            assets = Missing(graph, at, ready, moves, gaps, progress, cancel);
        }

        if (volumes.Current().Generation != now.Generation)
        {
            throw new DriveNotFoundException("A drive came, went or changed its letter during the check. Start it again.");
        }

        var affected = broken.Select(b => b.InProjectId ?? projectId).Concat(assets.Where(a => a.Suggestion != null).Select(_ => projectId)).Distinct(StringComparer.Ordinal)
            .Select(id => now.Projects.First(p => p.Id == id)).Select(p => new AffectedProject(p.Id, p.Name)).ToList();
        return new PathAuditReport(at.Project, at.State, at.Problem, broken, affected, assets, unity)
        {
            Steps = steps,
            Volumes = steps.Select(s => s.Data.GetValueOrDefault(PatchRefsOperation.VolumeKey)).Append(at.Project.VolumeId).OfType<string>().Distinct(StringComparer.Ordinal)
                .Select(id => now.Volumes.FirstOrDefault(v => v.Id == id)).OfType<KnownVolume>().ToDictionary(v => v.Id, v => v.Generation, StringComparer.Ordinal),
            NotChecked = gaps.Distinct(StringComparer.Ordinal).Take(20).ToList(),
        };
    }

    private void Look(PathPlace place, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves, ProjectLocation at, List<BrokenPath> broken, List<RepairStep> steps, List<string> gaps, HashSet<string> hubVersions)
    {
        var texts = PathText.Open(place);
        foreach (var text in texts)
        {
            IReadOnlyList<PathFinding> findings;
            try
            {
                findings = moves.Count == 0 ? Array.Empty<PathFinding>() : PathEditor.Find(place, text, moves, texts.Where(t => t != text && t.Row != null).Select(t => t.Row!).ToList());
                if (findings.Any(f => f.Edit != null) && place.WhyLinked() is { } linked)
                {
                    findings = findings.Select(f => f.Edit == null ? f : f with { Edit = null, WhyNoFix = linked }).ToList();
                }

                if (place.Source == "unity_hub")
                {
                    hubVersions.UnionWith(HubVersions(place.Format, text.Text, at, moves));
                }
            }
            catch (FormatException ex) when (text.Row != null)
            {
                gaps.Add($"{place.File}, {text.Row}: {ex.Message}"); // one damaged row does not hide the others
                continue;
            }

            broken.AddRange(findings.Select(f => new BrokenPath(
                f.Id,
                place.Source,
                place.File,
                text.Row != null && place.Format == PathFormat.HubDatabase ? $"{text.Row}: {PathEditor.Show(f.At)}" : PathEditor.Show(f.At),
                f.Move.State,
                f.Written,
                f.Edit?.Spans[0].New,
                f.Move.Problem)
            {
                InProjectId = place.ProjectId,
                WhyNoFix = f.WhyNoFix,
            }));
            var fixes = findings.Where(f => f.Edit != null).ToList();
            if (fixes.Count > 0)
            {
                steps.Add(PatchRefsOperation.Step(place, text.Row, volumes.VolumeIdOf(place.File), fixes));
            }
        }
    }

    /// <summary>The editor versions Unity Hub has for the project, at its old or present folder.</summary>
    private static IEnumerable<string> HubVersions(PathFormat format, string text, ProjectLocation at, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves)
    {
        const string path = "/path";
        var fields = PathFields.Read(format, text);
        var folders = moves.Select(m => m.Move.Old).Append(at.Path ?? string.Empty).ToList();
        return fields.Where(f => f.Address.EndsWith(path, StringComparison.Ordinal) && folders.Any(o => o.Length > 0 && PathMoves.Same(o, f.Value)))
            .Select(f => f.Address[..^path.Length] + "/version")
            .SelectMany(v => fields.Where(f => f.Address == v)).Select(f => f.Value).ToList();
    }

    private IEnumerable<BrokenPath> Shortcuts(IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves, CancellationToken cancel)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, MaxRecursionDepth = 4 };
        foreach (var file in sources.ShortcutFolders.Where(Directory.Exists).SelectMany(f => Directory.EnumerateFiles(f, "*.lnk", options)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancel.ThrowIfCancellationRequested();
            byte[] bytes;
            try
            {
                bytes = new FileInfo(file).Length > MaxShortcut ? Array.Empty<byte>() : File.ReadAllBytes(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // taken away meanwhile
            }

            // The target is there as plain bytes, as UTF-16, or both.
            if (Mention(moves, Encoding.Latin1.GetString(bytes), Encoding.Unicode.GetString(bytes), Encoding.Unicode.GetString(bytes, Math.Min(1, bytes.Length), Math.Max(0, bytes.Length - 1))) is { } hit)
            {
                yield return Told("shortcut", file, "target", hit.Move, hit.Written, "A shortcut is made again, not edited.");
            }
        }
    }

    /// <summary>Unity's own recent list is in the registry. It is reviewed apart from the files and never changed.</summary>
    private IEnumerable<BrokenPath> History(IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves)
    {
        foreach (var value in sources.UnityHistory())
        {
            var text = Encoding.UTF8.GetString(value.Data).TrimEnd('\0');
            if (Mention(moves, text) is { } hit)
            {
                yield return Told("unity_history", @"Unity's recent projects (registry)", $"{value.Name} ({value.Type}, bytes after the text: {value.Data.Length - Encoding.UTF8.GetByteCount(text)})", hit.Move, hit.Written, "Winhance does not change the registry for this. Unity corrects the list when the project is opened from its new place.");
            }
        }
    }

    private static IEnumerable<BrokenPath> Links(string home, VolumeSnapshot now, IReadOnlyList<ProjectLocation> ready, string projectId, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> own, CancellationToken cancel)
    {
        var folders = now.Volumes.Where(v => v.Root != null).Select(v => (Folder: v.Root!, Depth: 1, Project: (string?)null, Moves: own))
            .Append((Folder: home, Depth: 1, Project: (string?)null, Moves: own))
            .Concat(ready.Select(r => (Folder: r.Path!, Depth: 3, Project: (string?)r.Project.Id, Moves: r.Project.Id == projectId ? moves : own)));
        foreach (var (folder, depth, project, wanted) in folders.Where(f => f.Moves.Count > 0).DistinctBy(f => PathMoves.Trim(f.Folder), StringComparer.OrdinalIgnoreCase))
        {
            foreach (var (link, target) in LinksIn(folder, depth, cancel))
            {
                if (Mention(wanted, target) is { } hit)
                {
                    yield return Told("link", link, "target", hit.Move, hit.Written, "A link is made again, not edited: remove the link (not what it leads to) and make it to the new place.") with { InProjectId = project };
                }
            }
        }
    }

    /// <summary>Junctions and folder links down to a depth; links are not followed.</summary>
    private static IEnumerable<(string Link, string Target)> LinksIn(string folder, int depth, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        List<DirectoryInfo> inside;
        try
        {
            inside = new DirectoryInfo(folder).EnumerateDirectories("*", Everything).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            yield break;
        }

        foreach (var item in inside)
        {
            if (item.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (item.LinkTarget is { } target)
                {
                    yield return (item.FullName, target);
                }
            }
            else if (depth > 1 && !NoLinks.Contains(item.Name))
            {
                foreach (var link in LinksIn(item.FullName, depth - 1, cancel))
                {
                    yield return link;
                }
            }
        }
    }

    private static (PathMove Move, string Written)? Mention(IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves, params string[] texts)
    {
        foreach (var (move, matcher) in moves)
        {
            if (texts.Select(matcher.Mention).FirstOrDefault(w => w != null) is { } written)
            {
                return (move, written);
            }
        }

        return null;
    }

    private static BrokenPath Told(string source, string place, string field, PathMove move, string written, string why) =>
        new("ref-" + AgentFiles.Hash(string.Join('|', source, place.ToUpperInvariant(), field)), source, place, field, move.State, written, null, move.Problem) { WhyNoFix = move.WhyNoFix ?? why };

    private static IReadOnlyList<MissingAsset> Missing(AssetGraph graph, ProjectLocation at, IReadOnlyList<ProjectLocation> ready, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves, List<string> gaps, IAgentJobProgress? progress, CancellationToken cancel)
    {
        var unity = at.Project.Engine == "Unity";
        var lost = graph.Uses.Select(u => (Id: u.Key, Use: u.Value, Kind: unity ? "unity_guid" : "godot_uid"))
            .Concat(graph.LostPaths.Select(p => (Id: p.Key, Use: p.Value, Kind: "file_alias"))).ToList();
        var wanted = lost.SelectMany(l => new[] { l.Id, l.Use.NamedPath }).OfType<string>().Where(w => !w.Contains('\\', StringComparison.Ordinal)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var found = new Dictionary<string, (ProjectLocation Project, string File)>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in ready.Where(r => r.Project.Id != at.Project.Id && (r.Project.Engine == at.Project.Engine || r.Project.Engine is "Folder" or "Git")))
        {
            var left = wanted.Where(w => !found.ContainsKey(w)).ToList();
            if (left.Count == 0)
            {
                break;
            }

            foreach (var (id, file) in AssetGraph.Look(other.Path!, unity, left, gaps, n => progress?.Report(n, 0, "files"), cancel))
            {
                found[id] = (other, file);
            }
        }

        var all = lost.Select(l => Tell(l.Id, l.Kind, l.Use, graph, at, found, moves)).ToList();
        return all.Where(a => a.Suggestion != null).Concat(all.Where(a => a.Suggestion == null).OrderByDescending(a => a.Uses).Take(MaxUnknownAssets)).ToList();
    }

    private static MissingAsset Tell(string id, string kind, AssetUse use, AssetGraph graph, ProjectLocation at, Dictionary<string, (ProjectLocation Project, string File)> found, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves)
    {
        var missing = new MissingAsset(id, kind, "unknown", use.Files, use.Count);
        var named = id.StartsWith("res://", StringComparison.Ordinal) ? id : use.NamedPath;
        if (named != null && graph.ByName.GetValueOrDefault(Path.GetFileName(named)) is { } inside)
        {
            return missing with { State = "moved_inside", FoundAt = inside, Suggestion = $"A file with that name is at {inside} now. Set it again in Godot in the files that use it." };
        }

        if (found.TryGetValue(id, out var hit) || (named != null && found.TryGetValue(named, out hit)))
        {
            var beside = kind == "unity_guid" ? "with its .meta file, which holds the GUID" : "with the .import or .uid file beside it";
            return missing with
            {
                State = "in_other_project",
                FoundAt = hit.File,
                FoundInProjectId = hit.Project.Project.Id,
                Suggestion = $"It is in {hit.Project.Project.Name} now. Copy it back into {at.Project.Name} {beside}, or use that folder as a shared package.",
            };
        }

        // A local package or link that led to a pinned project's old folder.
        if (Mention(moves, id) is { Move: { New: { } target } move })
        {
            return missing with
            {
                State = "in_other_project",
                FoundAt = target + (id.Length > move.Old.Length ? id[move.Old.Length..] : string.Empty),
                FoundInProjectId = move.Project.Id,
                Suggestion = $"{move.Problem} The path to change is in the list of broken paths.",
            };
        }

        return missing;
    }
}
