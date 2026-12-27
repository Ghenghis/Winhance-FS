using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>What a comparison established. Everything is false until it was shown.</summary>
/// <param name="Untracked">Files that are in no commit were not found in the other place.</param>
/// <param name="LocalDelta">Edits, stashes or commits that are not pushed were not found in the other place.</param>
/// <param name="VerifiedBytes">What the other place holds was read and matches.</param>
/// <param name="Independent">Losing the folder leaves the other place whole.</param>
/// <param name="AllObjectsPresent">Every commit, object and file that is needed is there.</param>
/// <param name="SameRemote">Both name the same remote. It is reported and decides nothing.</param>
internal sealed record CoverageFacts(bool Untracked = false, bool LocalDelta = false, bool VerifiedBytes = false, bool Independent = false, bool AllObjectsPresent = false, bool SameRemote = false)
{
    /// <summary>The one rule (kit scenarios CASE-15 to CASE-17).</summary>
    public CoverageDecision Decide() =>
        Untracked || LocalDelta ? CoverageDecision.ProtectUnique
        : VerifiedBytes && Independent && AllObjectsPresent ? CoverageDecision.VerifiedCopy
        : CoverageDecision.Unknown;
}

/// <summary>
/// Compares a folder with other places (see <see cref="IWorkCoverage"/>). Commits are followed to every folder and file
/// they hold, in the other place's own store; packs there are hashed. For one thread.
/// </summary>
internal sealed class CoverageReader(CheckoutReader reader, ReadLimits limits, CancellationToken cancellationToken)
{
    private const int MostChecks = 40;
    private const string Leftover = "It has this only as a leftover that no branch, tag, stash or worktree leads to, and Git deletes those by itself.";
    private const string NotTold = "Whether a branch, tag, stash or worktree there leads to it cannot be told, so Git may delete it.";

    private readonly Dictionary<(string Path, int IdSize), FileContent?> _contents = new();
    private readonly Dictionary<(GitStore Store, string? Without), GitReachable> _reachable = new();
    private readonly Dictionary<(GitStore Store, GitStore There, bool OwnsStore), Followed> _followed = new();
    private readonly Dictionary<string, Dictionary<(string Name, long Length), List<string>>?> _listed = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="mostNamed">Most things that are only here to name; the reason gives their number.</param>
    public WorkCoverage Check(string folder, IEnumerable<string> others, int mostNamed = MostChecks)
    {
        var state = reader.Read(folder);
        var repository = reader.Repository(folder, out _);
        var places = others.Where(o => !o.Equals(folder, StringComparison.OrdinalIgnoreCase)).ToList();
        if (repository is { IsLinked: true })
        {
            // The commits of a linked worktree are kept by its repository, which stays when the worktree goes.
            var store = repository.Store.Folder;
            places.Insert(0, Path.GetFileName(store).Equals(".git", StringComparison.OrdinalIgnoreCase) ? Path.GetDirectoryName(store)! : store);
        }

        var compared = places.Distinct(StringComparer.OrdinalIgnoreCase).Select(o => Compare(folder, repository, state, o)).ToList();
        var comparisons = compared.Select(c => c.Comparison).ToList();
        var tools = state.Work.ToolFiles > 0 ? $" {state.Work.ToolFiles:N0} files that tools write were not compared." : string.Empty;
        if (comparisons.FirstOrDefault(c => c.Decision == CoverageDecision.VerifiedCopy) is { } copy)
        {
            return new WorkCoverage(folder, CoverageDecision.VerifiedCopy, $"All of it is in {copy.Other} too, compared byte by byte.{tools}") { CoveredBy = copy.Other, Comparisons = comparisons };
        }

        var holding = CheckoutReader.Sentence(state.Work);
        if (compared.Count == 0)
        {
            return state.Work.HasWork
                ? new WorkCoverage(folder, CoverageDecision.ProtectUnique, $"It holds {holding}, and no other copy was found.")
                : new WorkCoverage(folder, CoverageDecision.Unknown, "No other copy was found here to prove that its work exists elsewhere.");
        }

        // Work is only here when none of the places has it.
        var only = compared.Select(c => c.Work).Aggregate((a, b) => a.IntersectBy(b.Select(Key), Key).ToList()).OrderBy(o => o.Detail != null).ToList();
        return only.Count > 0
            ? new WorkCoverage(folder, CoverageDecision.ProtectUnique, only.Count == 1 ? only[0].Detail is { } detail ? $"{only[0].Name}: {detail}" : $"{only[0].Name} exists only here." : $"{only.Count:N0} things exist only here, such as {only[0].Name}.") { Comparisons = comparisons, OnlyHere = only.Take(mostNamed).ToList() }
            : new WorkCoverage(folder, CoverageDecision.Unknown, comparisons.Count == 1 ? comparisons[0].Reason : $"No single copy was shown to hold all of it. The closest is {Closest().Other}: {Closest().Reason}") { Comparisons = comparisons };

        CopyComparison Closest() => comparisons.OrderBy(c => c.Checks.Count == 0).ThenBy(c => c.Checks.Count(x => x.Result != "same")).First();

        static string Key(CoverageCheck check) => check.Kind + "|" + check.Name;
    }

    private (CopyComparison Comparison, List<CoverageCheck> Work) Compare(string folder, GitRepository? repository, CheckoutState state, string other)
    {
        var found = new Findings();
        var theirs = reader.Repository(other, out var problem);
        var sameRemote = repository != null && theirs != null && RemoteAddress.Key(repository.Store.Remote) is { } remote && remote == RemoteAddress.Key(theirs.Store.Remote);
        var dependent = !Directory.Exists(other) ? "It is not there."
            : SharedFile.IsAtOrInside(other, folder) ? "It lies inside this folder, so it would go with it."
            : repository is { IsLinked: false } && theirs != null && IsSame(theirs.Store.Folder, repository.Store.Folder) ? "It is a worktree of this repository, which holds its commits."
            : problem;
        if (dependent != null)
        {
            found.AddWork(state);
        }
        else
        {
            // What only this worktree is on does not stay in its repository once the worktree is gone.
            var there = theirs == null ? null : Reachable(theirs.Store, repository is { IsLinked: true } && repository.Store == theirs.Store ? repository.GitFolder : null);
            if (repository != null)
            {
                CompareCommits(repository, there, found);
                CompareLfs(folder, repository, state, theirs, found);
            }

            foreach (var file in state.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CompareFile(folder, file, other, there, found);
            }

            if (state.Work.InProgress is { } step)
            {
                found.Missing("commits", "the unfinished " + step, isWork: true, null, isUntracked: false);
            }

            if (state.FilesCut)
            {
                found.Unknown("file", "the rest of its local files", "There are too many to compare.");
            }

            foreach (var inner in state.Inner)
            {
                var place = PlaceOf(inner, repository, other, theirs);
                var result = Check(inner.Folder, Directory.Exists(place) ? new[] { place } : Array.Empty<string>());
                found.Add("submodule", inner.Name, result.Decision switch { CoverageDecision.VerifiedCopy => true, CoverageDecision.ProtectUnique => false, _ => null }, result.Reason);
            }

            foreach (var unread in state.Work.Attached.Where(a => a.State == "unknown" && a.Relation != "worktree" && state.Inner.All(i => i.Name != a.Name)))
            {
                found.Unknown("submodule", unread.Name, unread.Detail);
            }

            if (repository is { IsLinked: false })
            {
                CompareWorktrees(repository, state, found);
            }

            foreach (var reason in state.Work.Unknown)
            {
                found.Unknown("file", "its state", reason);
            }
        }

        // Nothing missing is not enough: something must have been found there.
        var isVerified = found.VerifiedBytes && found.Complete && found.Checks.Any(c => c.Result == "same");
        var facts = new CoverageFacts(found.Untracked, found.LocalDelta, isVerified, dependent == null && found.SharedFile == null, found.Complete, sameRemote);
        var decision = facts.Decide();
        var comparison = new CopyComparison(other, decision, decision switch
        {
            CoverageDecision.VerifiedCopy => "It holds every commit, object and local file, compared byte by byte.",
            _ when dependent != null => dependent,
            _ when found.SharedFile != null => $"Both share the same file on the disk ({found.SharedFile}), so there is one copy and not two.",
            _ when found.Checks.FirstOrDefault(c => c.Result != "same") is { } first => first.Detail != null ? $"{first.Name}: {first.Detail}" : first.Result == "missing" ? $"It does not have {first.Name}." : $"{first.Name} could not be compared.",
            _ => "There was nothing to compare.",
        })
        {
            SameRemote = sameRemote,
            Independent = facts.Independent,
            AllObjectsPresent = facts.AllObjectsPresent,
            VerifiedBytes = facts.VerifiedBytes,
            Checks = found.Checks.OrderBy(c => c.Result switch { "missing" => 0, "unknown" => 1, _ => 2 }).Take(MostChecks).ToList(),
        };
        return (comparison, found.Work);
    }

    /// <summary>Where the other place has an inner repository: in the same folder, or as what Git keeps for a submodule
    /// whose files are not there.</summary>
    private string PlaceOf(InnerRepository inner, GitRepository? repository, string other, GitRepository? theirs)
    {
        var place = Path.Combine(other, inner.Name.Replace('/', '\\'));
        if (repository != null && theirs != null && reader.Repository(place, out _) == null
            && reader.Repository(inner.Folder, out _) is { } own && SharedFile.IsAtOrInside(own.GitFolder, repository.GitFolder))
        {
            var kept = Path.Combine(theirs.GitFolder, Path.GetRelativePath(repository.GitFolder, own.GitFolder));
            return Directory.Exists(kept) ? kept : place;
        }

        return place;
    }

    private GitReachable Reachable(GitStore store, string? without)
    {
        if (!_reachable.TryGetValue((store, without), out var reachable))
        {
            _reachable[(store, without)] = reachable = new GitReachable(store, without, limits.Objects, cancellationToken);
        }

        return reachable;
    }

    /// <summary>Whether the other store has every commit named here, with all it leads to, and whether its bytes are whole.</summary>
    private void CompareCommits(GitRepository repository, GitReachable? theirs, Findings found)
    {
        var store = repository.Store;
        var tips = new List<(string Kind, string Name, GitId Id)>();
        if (repository.Head is { } head)
        {
            tips.Add(("commits", repository.Branch ?? "detached HEAD", head));
        }

        if (!repository.IsLinked)
        {
            tips.AddRange(store.Refs.Where(r => r.Key.StartsWith("refs/heads/", StringComparison.Ordinal)).Select(r => ("commits", r.Key["refs/heads/".Length..], r.Value)));
            tips.AddRange(store.OtherRefs.Select(r => ("commits", r.Key["refs/".Length..], r.Value)));
            tips.AddRange(store.Worktrees.Where(w => w.Head != null).Select(w => ("commits", w.Branch ?? "detached HEAD of " + w.Name, w.Head!.Value)));
            tips.AddRange(store.Stashes.Select((id, i) => ("stash", $"stash {i + 1}", id)));
        }

        tips = tips.DistinctBy(t => (t.Kind, t.Id)).ToList();
        var there = theirs?.Store.IdSize == store.IdSize ? theirs.Store : null;
        var pushed = store.Pushed(cancellationToken).Commits;
        foreach (var (kind, name, id) in tips.Where(t => there?.Objects.Has(t.Id) != true))
        {
            // A commit the remote had at the last fetch is missing there, but it is not work that is only here.
            var isWork = kind == "stash" || !pushed.Contains(store.Peel(id));
            found.Missing(kind, name, isWork, there == null ? "It has no such history." : null, isUntracked: false);
        }

        var present = tips.Where(t => there?.Objects.Has(t.Id) == true).ToLookup(t => theirs!.HasCommit(t.Id));
        foreach (var (kind, name, id) in present.Where(p => p.Key != true).SelectMany(p => p))
        {
            found.Unknown(kind, name, theirs!.HasCommit(id) == false ? Leftover : NotTold);
        }

        var held = present[true].ToList();
        if (there == null || held.Count == 0)
        {
            return;
        }

        var followed = Follow(store, there, held.Select(t => t.Id), !repository.IsLinked);
        found.VerifiedBytes &= followed.Problem == null;
        found.SharedFile ??= followed.SharedFile;
        var what = held.Count == 1 ? $"{held[0].Name} with all its history" : $"{held.Count:N0} branches, tags and stashes with all their history";
        if (followed.Problem != null)
        {
            found.Unknown("commits", what, followed.Problem);
        }
        else
        {
            found.Same("commits", what);
        }
    }

    /// <summary>Follows commits through the other store to every folder and file in them. What was followed before for the
    /// same two stores is not followed again.</summary>
    /// <param name="ownsStore">The store goes with the folder, so files the two stores share are one copy.</param>
    private Followed Follow(GitStore store, GitStore there, IEnumerable<GitId> tips, bool ownsStore)
    {
        const string notAll = "It does not have every object of these commits.";
        var before = _followed.GetValueOrDefault((store, there, ownsStore)) ?? new Followed();
        if (before.Problem != null)
        {
            before = new Followed(); // it stopped before the end: these commits may be whole
        }

        _followed[(store, there, ownsStore)] = before;
        before.Problem = Look();
        return before;

        string? Look()
        {
            var commits = new Stack<GitId>();
            foreach (var tip in tips)
            {
                if (Check(tip) is { } problem)
                {
                    return problem;
                }

                commits.Push(store.Peel(tip));
            }

            var folders = new Stack<GitId>();
            while (commits.TryPop(out var id))
            {
                if (!before.Seen.Add(id))
                {
                    continue;
                }

                if (Check(id) is { } problem)
                {
                    return problem;
                }

                if (store.Commit(id) is not { } commit)
                {
                    return "Not every commit could be read.";
                }

                foreach (var parent in store.ParentsOf(id))
                {
                    commits.Push(parent);
                }

                folders.Push(commit.Tree);
                while (folders.TryPop(out var folder))
                {
                    if (!before.Seen.Add(folder))
                    {
                        continue;
                    }

                    if (Check(folder) is { } gap)
                    {
                        return gap;
                    }

                    if (there.Tree(folder) is not { } entries)
                    {
                        return notAll;
                    }

                    // A submodule's commit is kept in its own repository.
                    foreach (var (mode, _, entry) in entries.Where(e => (e.Mode & 0xF000) != GitIndexEntry.Repository))
                    {
                        if ((mode & 0xF000) == GitIndexEntry.Folder)
                        {
                            folders.Push(entry);
                        }
                        else if (before.Seen.Add(entry) && Check(entry) is { } blob)
                        {
                            return blob;
                        }
                    }

                    if (before.Seen.Count > limits.Objects)
                    {
                        return "The history is too long to compare here.";
                    }
                }
            }

            return null;
        }

        string? Check(GitId id)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = there.Objects.Check(id, reader.Budget, cancellationToken);
            if (ownsStore && result != GitBytes.Missing && there.Objects.FileOf(id) is { } file && before.Files.Add(file) && store.Objects.FileOf(id) is { } own && AreOneFile(own, file))
            {
                before.SharedFile = Path.GetFileName(file);
            }

            return result switch
            {
                GitBytes.Missing => notAll,
                GitBytes.Damaged => "Part of what it holds is damaged.",
                GitBytes.NotRead => "It has these commits by name, but there is more to read than this check may read.",
                _ => null,
            };
        }
    }

    /// <summary>Whether the contents of Git LFS files that are here are in the other store too.</summary>
    private void CompareLfs(string folder, GitRepository repository, CheckoutState state, GitRepository? theirs, Findings found)
    {
        var here = Path.Combine(repository.Store.Folder, "lfs", "objects");
        var there = theirs == null ? null : Path.Combine(theirs.Store.Folder, "lfs", "objects");
        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, pointer) in state.LfsPointers)
        {
            var name = repository.Store.Objects.Read(pointer) is (GitKind.Blob, { Length: < 1024 } data) ? LfsName(Encoding.ASCII.GetString(data)) : null;
            var file = new FileInfo(Path.Combine(folder, path.Replace('/', '\\')));
            if (name == null)
            {
                found.Unknown("lfs", path, "Its Git LFS pointer could not be read.");
            }
            else if (File.Exists(LfsFile(here, name)) || (file.Exists && file.Length > 1024))
            {
                needed.Add(name); // else its contents are not here either, so nothing is lost with this copy
            }
        }

        if (!repository.IsLinked)
        {
            foreach (var file in ExactPath.Files(here).Where(f => f.Name.Length == 64))
            {
                needed.Add(file.Name.ToLowerInvariant());
            }
        }

        var (same, missing, unread) = (0, 0, 0);
        foreach (var name in needed)
        {
            var file = there == null ? null : LfsFile(there, name);
            if (file == null || !File.Exists(file))
            {
                missing++;
            }
            else if (Content(file, 20) is not { } content)
            {
                unread++;
            }
            else if (content.Sha256 != name)
            {
                missing++;
            }
            else if (!repository.IsLinked && AreOneFile(LfsFile(here, name), file))
            {
                found.SharedFile = name[..12];
            }
            else
            {
                same++;
            }
        }

        if (missing > 0)
        {
            // Whether the LFS server has them is not recorded, so they are not claimed as work that is only here.
            found.Missing("lfs", $"the contents of {missing:N0} Git LFS object(s)", isWork: false, detail: null, isUntracked: false);
        }

        if (unread > 0)
        {
            found.Unknown("lfs", $"{unread:N0} Git LFS object(s)", "They could not be read, or are more than this check may read.");
        }

        if (same > 0)
        {
            found.Same("lfs", $"{same:N0} Git LFS object(s)");
        }

        static string LfsFile(string store, string name) => Path.Combine(store, name[..2], name[2..4], name);
    }

    private static string? LfsName(string pointer)
    {
        const string prefix = "oid sha256:";
        var line = pointer.Split('\n').FirstOrDefault(l => l.StartsWith(prefix, StringComparison.Ordinal))?.Trim();
        return line?.Length == prefix.Length + 64 && line.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0 ? line[prefix.Length..] : null;
    }

    private void CompareFile(string folder, LocalDelta file, string other, GitReachable? theirs, Findings found)
    {
        var kind = ToolFolders.IsAsset(file.Path) ? "asset" : "file";
        var isUntracked = file.Kind is LocalFileKind.Untracked or LocalFileKind.Ignored;
        var place = Path.Combine(other, file.Path.Replace('/', '\\'));
        if (file.Kind == LocalFileKind.Deleted || (file.Kind == LocalFileKind.Staged && file.Staged == null))
        {
            Tell(!File.Exists(place), "It was deleted here, and the other copy still has it.");
            return;
        }

        if (file.Staged is { } staged)
        {
            var (isHeld, why) = Holds(theirs, staged);
            Tell(isHeld == true || (File.Exists(place) && Content(place, theirs?.Store.IdSize ?? 20) is { } its && (its.Id == staged || its.UnixId == staged)) ? true : isHeld, why);
            return;
        }

        var source = Path.Combine(folder, file.Path.Replace('/', '\\'));
        if (Directory.Exists(source))
        {
            Tell(reader.Repository(source, out _)?.Head is { } mine && reader.Repository(place, out _)?.Head == mine, "The submodule is on another commit there.");
            return;
        }

        if (Content(source, theirs?.Store.IdSize ?? 20) is not { } content)
        {
            Tell(null, "It could not be read, is only in the cloud, or is more than this check may read.");
            return;
        }

        var (answer, unknown) = ((bool?)false, "A file there that may be the same could not be read.");
        foreach (var candidate in Candidates(place, Path.GetFileName(source), content.Length, other).Where(c => !SharedFile.IsAtOrInside(c, folder)))
        {
            if (Content(candidate, 20) is not { } its)
            {
                answer = null;
            }
            else if (its.Sha256 == content.Sha256)
            {
                if (AreOneFile(source, candidate))
                {
                    found.SharedFile = file.Path;
                }

                found.SameFiles++;
                return;
            }
        }

        foreach (var id in new[] { content.Id, content.UnixId }.Distinct())
        {
            var (isHeld, why) = Holds(theirs, id);
            if (isHeld == true)
            {
                found.SameFiles++;
                return;
            }

            (answer, unknown) = isHeld == null ? (null, why ?? unknown) : (answer, unknown);
        }

        Tell(answer, answer == null ? unknown : null);

        void Tell(bool? same, string? detail)
        {
            if (same == true)
            {
                found.SameFiles++;
            }
            else if (same == false)
            {
                found.Missing(kind, file.Path, isWork: true, detail, isUntracked);
            }
            else
            {
                found.Unknown(kind, file.Path, detail ?? "It could not be compared.");
            }
        }
    }

    /// <summary>Whether the content of a file is whole in a repository's history and there to stay; null with the reason
    /// when that is not certain.</summary>
    private (bool? IsHeld, string? Why) Holds(GitReachable? there, GitId id) =>
        (there?.Store.Objects.Check(id, reader.Budget, cancellationToken) ?? GitBytes.Missing) switch
        {
            GitBytes.Intact => there!.HasFile(id) switch { true => (true, null), false => (null, Leftover), null => (null, NotTold) },
            GitBytes.NotRead => (null, null),
            _ => (false, null),
        };

    private void CompareWorktrees(GitRepository repository, CheckoutState state, Findings found)
    {
        foreach (var worktree in state.Work.Attached.Where(a => a.Relation == "worktree"))
        {
            var folder = repository.Store.Worktrees.FirstOrDefault(w => w.Name == worktree.Name)?.Folder;
            if (worktree.State == "unknown" || folder == null)
            {
                found.Unknown("worktree", "worktree " + worktree.Name, worktree.Detail);
            }
            else if (worktree.State != "not_here" && reader.Read(folder).Work is var work && (work.Files.Count > 0 || work.InProgress != null || work.Attached.Any(a => a.State != "clean" && a.State != "not_here")))
            {
                // Its commits were compared with the others; its files stay behind without their repository.
                found.Missing("worktree", "worktree " + worktree.Name, isWork: true, worktree.Detail, isUntracked: false);
            }
        }
    }

    /// <summary>The same path first, then files elsewhere in the other place with the same name and length.</summary>
    private IEnumerable<string> Candidates(string place, string name, long length, string other)
    {
        var first = new FileInfo(place);
        if (first.Exists && first.Length == length)
        {
            yield return place;
        }

        if (!_listed.TryGetValue(other, out var listed))
        {
            var files = ExactPath.Files(other).Where(f => !f.FullName.Contains(@"\.git\", StringComparison.OrdinalIgnoreCase)).Take(limits.Files + 1).ToList();
            listed = files.Count > limits.Files ? null : files.GroupBy(f => (f.Name.ToUpperInvariant(), f.Length)).ToDictionary(g => g.Key, g => g.Select(f => f.FullName).ToList());
            _listed[other] = listed;
        }

        foreach (var file in listed?.GetValueOrDefault((name.ToUpperInvariant(), length)) ?? new List<string>())
        {
            if (!file.Equals(place, StringComparison.OrdinalIgnoreCase))
            {
                yield return file;
            }
        }
    }

    /// <summary>A file's hashes; null when it cannot be read, is only in the cloud, or would take more than may be read.</summary>
    private FileContent? Content(string path, int idSize)
    {
        if (_contents.TryGetValue((path, idSize), out var known))
        {
            return known;
        }

        FileContent? content = null;
        try
        {
            var file = new FileInfo(ExactPath.For(path));
            if (file.Exists && !ExactPath.IsLink(file) && !ExactPath.IsOnlineOnly(file.Attributes) && reader.Budget.Take(file.Length))
            {
                content = FileContent.Read(path, idSize, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            content = null;
        }

        return _contents[(path, idSize)] = content;
    }

    private static bool AreOneFile(string a, string b) => FileIdentity.TryGet(a) is { } identity && identity == FileIdentity.TryGet(b);

    /// <summary>Whether two Git folders are one, also when it is reached under two names (SUBST, a mounted folder).</summary>
    private static bool IsSame(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase) || AreOneFile(Path.Combine(a, "HEAD"), Path.Combine(b, "HEAD"));

    /// <summary>The objects of one store that were found whole in another.</summary>
    private sealed class Followed
    {
        public HashSet<GitId> Seen { get; } = new();

        /// <summary>Gets the packs and object files that were looked at.</summary>
        public HashSet<string> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string? SharedFile { get; set; }

        /// <summary>Gets or sets why it is not all there; null when it is.</summary>
        public string? Problem { get; set; }
    }

    /// <summary>Collects one comparison.</summary>
    private sealed class Findings
    {
        private readonly List<CoverageCheck> _checks = new();

        public int SameFiles { get; set; }

        public bool Untracked { get; private set; }

        public bool LocalDelta { get; private set; }

        public bool VerifiedBytes { get; set; } = true;

        public bool Complete { get; private set; } = true;

        /// <summary>Gets or sets a file that both places share on the disk (a hard link).</summary>
        public string? SharedFile { get; set; }

        /// <summary>Gets the local work the other place does not have.</summary>
        public List<CoverageCheck> Work { get; } = new();

        public IEnumerable<CoverageCheck> Checks => SameFiles == 0 ? _checks : _checks.Append(new CoverageCheck("file", $"{SameFiles:N0} local file(s)", "same"));

        public void Same(string kind, string name) => _checks.Add(new CoverageCheck(kind, name, "same"));

        public void Unknown(string kind, string name, string? detail)
        {
            _checks.Add(new CoverageCheck(kind, name, "unknown", detail));
            VerifiedBytes = false;
        }

        public void Missing(string kind, string name, bool isWork, string? detail, bool isUntracked)
        {
            var check = new CoverageCheck(kind, name, "missing", detail);
            _checks.Add(check);
            Complete = false;
            if (isWork)
            {
                Work.Add(check);
                Untracked |= isUntracked;
                LocalDelta |= !isUntracked;
            }
        }

        public void Add(string kind, string name, bool? same, string detail)
        {
            if (same == true)
            {
                Same(kind, name);
            }
            else if (same == false)
            {
                Missing(kind, name, isWork: true, detail, isUntracked: false);
            }
            else
            {
                Unknown(kind, name, detail);
            }
        }

        /// <summary>For a place that cannot stand in for anything: all local work counts as missing from it.</summary>
        public void AddWork(CheckoutState state)
        {
            foreach (var commits in state.Work.Unpushed)
            {
                Missing("commits", commits.Name, isWork: true, null, isUntracked: false);
            }

            for (var i = 1; i <= state.Work.Stashes; i++)
            {
                Missing("stash", $"stash {i}", isWork: true, null, isUntracked: false);
            }

            foreach (var file in state.Files)
            {
                Missing(ToolFolders.IsAsset(file.Path) ? "asset" : "file", file.Path, isWork: true, null, file.Kind is LocalFileKind.Untracked or LocalFileKind.Ignored);
            }

            foreach (var attached in state.Work.Attached.Where(a => a.State == "has_work"))
            {
                Missing(attached.Relation == "worktree" ? "worktree" : "submodule", attached.Relation == "worktree" ? "worktree " + attached.Name : attached.Name, isWork: true, attached.Detail, isUntracked: false);
            }

            Complete = false;
            VerifiedBytes = false;
        }
    }
}
