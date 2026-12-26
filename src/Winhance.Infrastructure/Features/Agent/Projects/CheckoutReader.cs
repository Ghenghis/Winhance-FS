using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>A file that is only in the working folder or the index.</summary>
/// <param name="Staged">The staged content when it is not the one in the working folder; null otherwise.</param>
internal sealed record LocalDelta(string Path, LocalFileKind Kind, long Bytes, GitId? Staged = null);

/// <summary>What was read of one checkout or folder.</summary>
/// <param name="Files">Every local file, unless <paramref name="FilesCut"/>.</param>
/// <param name="Inner">The submodules and separate repositories inside it.</param>
/// <param name="LfsPointers">Its Git LFS files and the staged pointer of each.</param>
internal sealed record CheckoutState(LocalWork Work, IReadOnlyList<LocalDelta> Files, bool FilesCut, IReadOnlyList<InnerRepository> Inner, IReadOnlyList<(string Path, GitId Pointer)> LfsPointers);

/// <summary>A repository inside a checkout.</summary>
/// <param name="Name">Its path in the checkout, or the submodule's name when only its repository is here.</param>
/// <param name="Folder">Its working folder, or the repository Git keeps for it.</param>
internal sealed record InnerRepository(string Name, string Folder);

/// <summary>
/// Reads what exists only in a checkout: edits, staged and untracked files, ignored files, stashes, commits no remote
/// has, and the same for its worktrees and submodules (agent contract WF-14). Files that Git's own notes prove
/// unchanged are not read; all others are compared by content. What cannot be told goes to
/// <see cref="LocalWork.Unknown"/>. Each folder is read once per reader. For one thread.
/// </summary>
/// <param name="mayRead">Whether a folder that Git's records name may be looked into.</param>
/// <param name="alive">Throws when the drive was taken away.</param>
internal sealed class CheckoutReader(ReadLimits limits, ReadBudget budget, Func<string, bool> mayRead, Action alive, CancellationToken cancellationToken) : IDisposable
{
    private const int MostShown = 200;
    private const int MostDepth = 6;

    /// <summary>How many patterns of .gitignore and .gitattributes files are used in one checkout: preparing one takes about a
    /// millisecond, and a file of a few hundred KB can hold more than anyone would wait for.</summary>
    private const int MostWildRules = 20_000;

    /// <summary>How many repositories stay open at once: the indexes of large ones take much memory.</summary>
    private const int MostOpen = 8;

    private static readonly EnumerationOptions Everything = new() { AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false };

    private readonly Dictionary<string, (GitRepository? Repository, string? Problem)> _repositories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GitStore> _stores = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<GitStore> _open = new();
    private readonly Dictionary<string, CheckoutState> _states = new(StringComparer.OrdinalIgnoreCase);

    public ReadBudget Budget => budget;

    /// <summary>The repository at a folder; null when it is none or <paramref name="problem"/> says why it cannot be read.</summary>
    public GitRepository? Repository(string folder, out string? problem)
    {
        if (!_repositories.TryGetValue(folder, out var opened))
        {
            opened = (GitRepository.Open(folder, StoreOf, out var why), why);
            _repositories[folder] = opened;
        }

        if (opened.Repository is { Store: var store } && (_open.Count == 0 || _open[0] != store))
        {
            _open.Remove(store);
            _open.Insert(0, store);
            if (_open.Count > MostOpen)
            {
                _open[^1].Close();
                _open.RemoveAt(_open.Count - 1);
            }
        }

        problem = opened.Problem;
        return opened.Repository;
    }

    /// <summary>What is only at a folder. Without Git, that is every file no tool wrote.</summary>
    public CheckoutState Read(string folder) => Read(folder, 0);

    public void Dispose()
    {
        foreach (var store in _stores.Values)
        {
            store.Close();
        }
    }

    private GitStore StoreOf(string folder) => _stores.TryGetValue(folder, out var store) ? store : _stores[folder] = new GitStore(folder, limits.Commits);

    private CheckoutState Read(string folder, int depth)
    {
        if (_states.TryGetValue(folder, out var known))
        {
            return known;
        }

        alive();
        var tally = new Tally(folder, limits.LocalFiles);
        var repository = Repository(folder, out var problem);
        if (problem != null)
        {
            tally.Unknown.Add(problem);
        }

        if (repository == null)
        {
            tally.CommitsRead = false;
            Walk(tally, null, null, depth);
        }
        else
        {
            tally.Unknown.AddRange(repository.Store.Problems);
            if (repository.Problem != null)
            {
                tally.Unknown.Add(repository.Problem);
            }

            tally.CommitsRead = repository.Store.RefsRead;
            tally.InProgress = InProgress(repository.GitFolder);
            ReadFiles(repository, tally, depth);
            ReadCommits(repository, tally, depth);
            ReadSubmodulesWithoutFiles(repository, tally, depth);
        }

        return _states[folder] = tally.Done();
    }

    private void ReadFiles(GitRepository repository, Tally tally, int depth)
    {
        var file = Path.Combine(repository.GitFolder, "index");
        GitIndexFile? index = null;
        if (File.Exists(file))
        {
            index = GitIndexFile.Read(file, repository.Store.IdSize, out var problem);
            if (index == null)
            {
                tally.FilesRead = false;
                tally.Unknown.Add(problem!);
                return;
            }
        }
        else if (!repository.IsBare && (repository.Head != null || repository.Store.Problems.Count > 0))
        {
            tally.FilesRead = false;
            tally.Unknown.Add("Its list of tracked files (the Git index) is missing, so changes cannot be told.");
            return;
        }

        if (index != null)
        {
            CompareWithCommit(repository, index, tally);
        }

        if (!repository.IsBare)
        {
            Walk(tally, repository, index, depth);
        }
    }

    /// <summary>Counts what is staged: how the index differs from the commit checked out.</summary>
    private void CompareWithCommit(GitRepository repository, GitIndexFile index, Tally tally)
    {
        if (repository.Head == null && repository.Store.Problems.Count > 0)
        {
            tally.StagedRead = false;
            tally.Unknown.Add("The commit it is on could not be read, so what is staged cannot be told.");
            return;
        }

        var staged = new Dictionary<string, GitIndexEntry>(StringComparer.Ordinal);
        foreach (var entry in index.Entries.Where(e => e.Stage == 0 && !e.OnlyAnnounced))
        {
            staged[entry.Path] = entry;
        }

        if (repository.Head is { } head)
        {
            if (repository.Store.Commit(head) is not { } commit)
            {
                tally.StagedRead = false;
                tally.Unknown.Add("The commit it is on is not here, so what is staged cannot be told.");
                return;
            }

            if (index.RootTree == commit.Tree)
            {
                return;
            }

            var conflicts = index.Entries.Where(e => e.Stage > 0).Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
            var folders = new Stack<(string Prefix, GitId Id)>();
            folders.Push((string.Empty, commit.Tree));
            while (folders.TryPop(out var folder))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (repository.Store.Tree(folder.Id) is not { } entries)
                {
                    tally.StagedRead = false;
                    tally.Unknown.Add("Part of the commit it is on is not here, so what is staged cannot be told.");
                    return;
                }

                foreach (var (mode, name, id) in entries)
                {
                    var path = folder.Prefix + name;
                    var isFolder = (mode & 0xF000) == GitIndexEntry.Folder;
                    if (staged.Remove(isFolder ? path + "/" : path, out var entry))
                    {
                        if (entry.Id != id || entry.Mode != (mode & 0xF000))
                        {
                            tally.Add(new LocalDelta(path, LocalFileKind.Staged, entry.Size, entry.Id));
                        }
                    }
                    else if (isFolder)
                    {
                        folders.Push((path + "/", id));
                    }
                    else if (!conflicts.Contains(path))
                    {
                        tally.Add(new LocalDelta(path, LocalFileKind.Staged, 0)); // staged as deleted
                    }
                }
            }
        }

        foreach (var entry in staged.Values)
        {
            tally.Add(new LocalDelta(entry.Path, LocalFileKind.Staged, entry.Size, entry.Id));
        }
    }

    /// <summary>Lists the working folder and compares it with the index. Links are not followed.</summary>
    private void Walk(Tally tally, GitRepository? repository, GitIndexFile? index, int depth)
    {
        var tracked = new Dictionary<string, GitIndexEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in index?.Entries ?? Enumerable.Empty<GitIndexEntry>())
        {
            if (!tracked.TryAdd(entry.Path, entry) && tracked[entry.Path].Path != entry.Path)
            {
                tally.Unknown.Add("It tracks files whose names differ only in capitals, which Windows keeps as one.");
            }
        }

        var wild = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var exclude = repository == null ? null : Rules(Path.Combine(repository.Store.Folder, "info", "exclude"), "info/exclude");
        var folders = new Stack<Place>();
        folders.Push(new Place(tally.Folder, string.Empty, exclude == null ? null : new GitIgnoreRules(null, string.Empty, exclude), null, false, false));
        var (files, unread, complete) = (0, 0, true);
        while (complete && folders.TryPop(out var at))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileSystemInfo[] items;
            try
            {
                items = new DirectoryInfo(ExactPath.For(at.Folder)).EnumerateFileSystemInfos("*", Everything).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                alive();
                unread++;
                continue;
            }

            var names = items.Select(i => i.Name).ToList();
            if (at.Prefix.Length > 0 && names.Contains(".git", StringComparer.OrdinalIgnoreCase))
            {
                Attach(tally, repository, at.Folder, at.Prefix.TrimEnd('/'), "nested", depth);
                continue;
            }

            var ignore = repository != null && !at.Ignored && Own(".gitignore") is { } rules ? new GitIgnoreRules(at.Ignore, at.Prefix, rules) : at.Ignore;
            var attributes = repository == null ? null : GitAttributeRules.Below(at.Attributes, at.Prefix, Own(".gitattributes"));
            foreach (var item in items)
            {
                var path = at.Prefix + item.Name;
                tracked.TryGetValue(path, out var entry);
                if (item is DirectoryInfo)
                {
                    if (at.Prefix.Length == 0 && item.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (ExactPath.IsLink(item))
                    {
                        if (entry != null)
                        {
                            seen.Add(path);
                            CompareLink(tally, repository!, entry, item, path);
                        }

                        continue;
                    }

                    if (entry?.Mode == GitIndexEntry.Repository)
                    {
                        seen.Add(path);
                        ReadSubmodule(tally, repository!, entry, Path.Combine(at.Folder, item.Name), depth);
                        continue;
                    }

                    folders.Push(new Place(Path.Combine(at.Folder, item.Name), path + "/", ignore, attributes, at.Ignored || ignore?.Ignores(path, true) == true, at.Tool || ToolFolders.IsToolFolder(item.Name, names)));
                    continue;
                }

                if (++files > limits.Files)
                {
                    tally.Unknown.Add($"It has more than {limits.Files:N0} files; the rest was not looked at.");
                    complete = false;
                    break;
                }

                var file = (FileInfo)item;
                if (entry != null)
                {
                    if (seen.Add(path))
                    {
                        Compare(tally, repository!, index!, entry, file, path, attributes?.FilterOf(path) ?? string.Empty);
                    }
                }
                else if (at.Prefix.Length == 0 && item.Name == ".git")
                {
                    continue; // the file that names a linked worktree's repository
                }
                else if (ExactPath.IsLink(file))
                {
                    continue; // it holds nothing itself
                }
                else
                {
                    // What Git does not ignore is work, whatever the folder is called.
                    var ignored = repository != null && (at.Ignored || ignore?.Ignores(path, false) == true);
                    if ((ignored || repository == null) && !ToolFolders.IsOriginal(file.Name) && (at.Tool || ToolFolders.IsToolFile(file.Name, names)))
                    {
                        tally.ToolFiles++;
                        tally.ToolBytes += file.Length;
                    }
                    else
                    {
                        tally.Add(new LocalDelta(path, ignored ? LocalFileKind.Ignored : LocalFileKind.Untracked, file.Length));
                    }
                }
            }

            string? Own(string name) => names.Contains(name, StringComparer.OrdinalIgnoreCase) ? Rules(Path.Combine(at.Folder, name), at.Prefix + name) : null;
        }

        if (unread > 0)
        {
            tally.Unknown.Add(unread == 1 ? "One folder in it could not be read." : $"{unread:N0} folders in it could not be read.");
        }

        if (repository == null && tally.ToolFiles > 0)
        {
            tally.Unknown.Add($"{tally.ToolFiles:N0} files that tools may have written were not compared. Without Git, nothing shows that they can be made again.");
        }

        if (index == null || !complete || unread > 0)
        {
            return;
        }

        foreach (var entry in tracked.Values.Where(e => !e.MayBeAbsent && e.Mode != GitIndexEntry.Folder && !seen.Contains(e.Path)))
        {
            if (entry.Mode == GitIndexEntry.Repository)
            {
                tally.WithoutFiles.Add((entry.Path, "Its folder is not here."));
            }
            else
            {
                tally.Add(new LocalDelta(entry.Path, entry.Stage > 0 ? LocalFileKind.Conflict : LocalFileKind.Deleted, 0));
            }
        }

        string? Rules(string file, string name)
        {
            var text = SharedFile.Text(file, out var isUnread, 1 << 20);
            foreach (var line in text.AsSpan().EnumerateLines())
            {
                wild += GitPattern.IsWild(line) ? 1 : 0;
            }

            if (wild > MostWildRules)
            {
                (text, isUnread) = (null, true);
            }

            if (isUnread)
            {
                tally.Unknown.Add($"{name} could not be read, so what Git ignores or changes there cannot be told.");
            }

            return text;
        }
    }

    private void Compare(Tally tally, GitRepository repository, GitIndexFile index, GitIndexEntry entry, FileInfo file, string path, string filter)
    {
        if (entry.Stage > 0)
        {
            tally.Add(new LocalDelta(path, LocalFileKind.Conflict, file.Length));
            return;
        }

        if (ExactPath.IsLink(file))
        {
            CompareLink(tally, repository, entry, file, path);
            return;
        }

        var isLfs = filter == "lfs";
        if (isLfs)
        {
            tally.LfsPointers.Add((path, entry.Id));
        }

        var written = file.LastWriteTimeUtc;
        var ticks = (written - DateTime.UnixEpoch).Ticks;
        var untouched = (uint)file.Length == entry.Size && (uint)(ticks / TimeSpan.TicksPerSecond) == entry.Seconds
            && (uint)(ticks % TimeSpan.TicksPerSecond * 100) == entry.Nanoseconds && written < index.WrittenUtc;
        var online = ExactPath.IsOnlineOnly(file.Attributes);
        if (untouched && (!isLfs || online || file.Length > 1024))
        {
            return;
        }

        if (online || !budget.Take(file.Length))
        {
            tally.NotCompared++;
            return;
        }

        try
        {
            var content = FileContent.Read(file.FullName, repository.Store.IdSize, cancellationToken);
            if (isLfs && content.Id == entry.Id)
            {
                tally.LfsNotHere++;
            }
            else if (content.Id != entry.Id && content.UnixId != entry.Id && !(isLfs && content.PointerId == entry.Id))
            {
                if (filter.Length > 0 && !isLfs)
                {
                    tally.Filtered++; // only the filter's own program could tell, and it is not run
                }
                else
                {
                    tally.Add(new LocalDelta(path, LocalFileKind.Changed, file.Length));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            alive();
            tally.NotCompared++;
        }
    }

    private static void CompareLink(Tally tally, GitRepository repository, GitIndexEntry entry, FileSystemInfo link, string path)
    {
        var target = Encoding.UTF8.GetBytes((link.LinkTarget ?? string.Empty).Replace('\\', '/'));
        using var hash = GitObjects.StartId(repository.Store.IdSize, GitKind.Blob, target.Length);
        hash.AppendData(target);
        if (entry.Mode != GitIndexEntry.Link || GitId.From(hash.GetHashAndReset()) != entry.Id)
        {
            tally.Add(new LocalDelta(path, LocalFileKind.Changed, 0));
        }
    }

    private void ReadSubmodule(Tally tally, GitRepository repository, GitIndexEntry entry, string folder, int depth)
    {
        if (!File.Exists(Path.Combine(folder, ".git")) && !Directory.Exists(Path.Combine(folder, ".git")))
        {
            tally.WithoutFiles.Add((entry.Path, "It was not downloaded."));
            return;
        }

        Attach(tally, repository, folder, entry.Path, "submodule", depth);
        if (Repository(folder, out _)?.Head is { } head && head != entry.Id)
        {
            tally.Add(new LocalDelta(entry.Path, LocalFileKind.Changed, 0));
        }
    }

    /// <summary>Submodules whose files are not here: those Git still keeps a repository for (after <c>git submodule
    /// deinit</c>, or on a branch without them) are read like the others, for commits may be only there.</summary>
    private void ReadSubmodulesWithoutFiles(GitRepository repository, Tally tally, int depth)
    {
        var kept = ReadKept(tally, repository.GitFolder, string.Empty, depth);
        if (tally.WithoutFiles.Count == 0)
        {
            return;
        }

        var modules = GitConfigFile.Parse(SharedFile.Text(Path.Combine(tally.Folder, ".gitmodules")) ?? string.Empty);
        foreach (var (path, detail) in tally.WithoutFiles)
        {
            if (!kept.Contains(modules.Names("submodule").FirstOrDefault(n => modules.Get("submodule", "path", n) == path) ?? path))
            {
                tally.Attached.Add(new AttachedCheckout(path, "submodule", "not_here", detail));
            }
        }
    }

    /// <summary>Reads the repositories below <c>modules</c> in a Git folder that no working folder led to.</summary>
    /// <param name="prefix">Goes before each name.</param>
    /// <returns>The names of all that are there.</returns>
    private HashSet<string> ReadKept(Tally tally, string gitFolder, string prefix, int depth)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var top = Path.Combine(gitFolder, "modules");
        var folders = new Stack<string>();
        if (Directory.Exists(top))
        {
            folders.Push(top);
        }

        while (folders.TryPop(out var at))
        {
            if (ExactPath.IsLink(new DirectoryInfo(at)))
            {
                tally.Unknown.Add("A repository Git keeps for a submodule is a link to another place, which is not followed.");
                continue;
            }

            DirectoryInfo[] inside;
            try
            {
                inside = new DirectoryInfo(at).GetDirectories();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                alive();
                tally.Unknown.Add("Part of the repositories Git keeps for submodules could not be read.");
                continue;
            }

            // A submodule's name may have slashes, so its repository can lie further in.
            if (at == top || !(File.Exists(Path.Combine(at, "HEAD")) || inside.Any(d => d.Name == "objects")))
            {
                foreach (var folder in inside)
                {
                    folders.Push(folder.FullName);
                }

                continue;
            }

            var name = Path.GetRelativePath(top, at).Replace('\\', '/');
            names.Add(name);
            if (tally.GitFolders.Contains(at))
            {
                continue; // read with its files
            }

            if (Repository(at, out _) == null)
            {
                tally.Attached.Add(new AttachedCheckout(prefix + name, "submodule", "unknown", "The repository Git keeps for it could not be read."));
            }
            else
            {
                Attach(tally, null, at, prefix + name, "submodule", depth, "Git still keeps its repository, without its files. ");
            }
        }

        return names;
    }

    /// <param name="before">A sentence to tell first.</param>
    private void Attach(Tally tally, GitRepository? repository, string folder, string name, string relation, int depth, string before = "")
    {
        if (relation == "nested" && repository?.Store.Worktrees.Any(w => w.Folder?.Equals(folder, StringComparison.OrdinalIgnoreCase) == true) == true)
        {
            return; // told with the worktrees
        }

        if (depth >= MostDepth)
        {
            tally.Attached.Add(new AttachedCheckout(name, relation, "unknown", "It lies too deep to be read."));
            return;
        }

        tally.Inner.Add(new InnerRepository(name, folder));
        var work = Read(folder, depth + 1).Work;
        var inner = Repository(folder, out _);
        if (inner != null)
        {
            tally.GitFolders.Add(inner.GitFolder);
        }

        tally.Attached.Add(new AttachedCheckout(name, relation, work.State, before + Sentence(work)) { Branch = inner?.Branch });
    }

    /// <summary>Commits and stashes that no remote has. A linked worktree only answers for the branch it is on.</summary>
    private void ReadCommits(GitRepository repository, Tally tally, int depth)
    {
        var store = repository.Store;
        var (pushed, allPushed) = store.Pushed(cancellationToken);
        if (!allPushed)
        {
            tally.Unknown.Add("Its history is not all here or is very long, so commits may be listed as not pushed that are.");
        }

        var local = new HashSet<GitId>(pushed);
        foreach (var (name, id) in store.Refs.OrderBy(r => r.Key, StringComparer.Ordinal))
        {
            const string branches = "refs/heads/";
            if (name.StartsWith(branches, StringComparison.Ordinal) && (!repository.IsLinked || name[branches.Length..] == repository.Branch))
            {
                Count(name[branches.Length..], id, pushed);
            }
        }

        if (repository.Branch == null && repository.Head is { } head)
        {
            Count("detached HEAD", head, local);
        }

        if (!repository.IsLinked)
        {
            foreach (var worktree in store.Worktrees)
            {
                if (worktree.Branch == null && worktree.Head is { } its)
                {
                    Count("detached HEAD of " + worktree.Name, its, local);
                }

                ReadWorktree(tally, store, worktree, depth);
            }

            tally.Stashes = store.Stashes.Count;
            var others = store.OtherRefs.Count(r => !local.Contains(r.Value) && !local.Contains(store.Peel(r.Value)));
            if (others > 0)
            {
                tally.Unknown.Add($"{others:N0} tag(s) or notes are on commits that no branch has; whether they were pushed is not recorded.");
            }
        }

        tally.NotPushed = local.Count - pushed.Count;

        void Count(string name, GitId id, HashSet<GitId> known)
        {
            var (commits, all) = store.Reach(new[] { id }, known, cancellationToken);
            if (!all)
            {
                tally.Unknown.Add($"Part of the history of {name} is not here.");
            }

            if (commits.Count > 0)
            {
                tally.Unpushed.Add(new UnpushedCommits(name, commits.Count));
                local.UnionWith(commits);
            }
        }
    }

    private void ReadWorktree(Tally tally, GitStore store, GitWorktree worktree, int depth)
    {
        if (worktree.Folder is not { } folder || !Directory.Exists(folder))
        {
            var gone = worktree.Folder is { } place && Directory.Exists(Path.GetPathRoot(place));
            tally.Attached.Add(new AttachedCheckout(worktree.Name, "worktree", gone ? "not_here" : "unknown", gone ? "Its folder is gone." : "It is on a drive that is not connected.") { Branch = worktree.Branch });
            ReadKept(tally, Path.Combine(store.Folder, "worktrees", worktree.Name), worktree.Name + "/", depth);
        }
        else if (depth >= MostDepth || !mayRead(folder))
        {
            tally.Attached.Add(new AttachedCheckout(worktree.Name, "worktree", "unknown", "It lies outside the folder that was looked through.") { Branch = worktree.Branch });
        }
        else
        {
            var work = Read(folder, depth + 1).Work;
            tally.Attached.Add(new AttachedCheckout(worktree.Name, "worktree", work.State, Sentence(work)) { Branch = worktree.Branch });
        }
    }

    /// <summary>What a checkout holds, in a few words: "3 changed, 1 untracked file, 2 commits not pushed".</summary>
    internal static string Sentence(LocalWork work)
    {
        var parts = new[]
        {
            (work.Changed, "changed"), (work.Deleted, "deleted"), (work.Staged, "staged"), (work.Conflicts, "in conflict"), (work.Untracked, work.Untracked == 1 ? "untracked file" : "untracked files"),
            (work.Ignored, "ignored by Git"), (work.Stashes, work.Stashes == 1 ? "stash" : "stashes"), (work.NotPushed, work.NotPushed == 1 ? "commit not pushed" : "commits not pushed"),
        }.Where(p => p.Item1 > 0).Select(p => $"{p.Item1:N0} {p.Item2}").ToList();
        parts.AddRange(work.Attached.Where(a => a.State == "has_work").Select(a => $"work in the {(a.Relation == "nested" ? "repository" : a.Relation)} {a.Name}"));
        if (work.InProgress != null)
        {
            parts.Add($"a {work.InProgress} is not finished");
        }

        return parts.Count > 0 ? string.Join(", ", parts)
            : work.Unknown.Count > 0 ? work.Unknown[0]
            : work.Attached.FirstOrDefault(a => a.State == "unknown") is { } unknown ? $"The {unknown.Relation} {unknown.Name}: {unknown.Detail}"
            : "Nothing of its own";
    }

    private static string? InProgress(string git) =>
        File.Exists(Path.Combine(git, "MERGE_HEAD")) ? "merge"
        : Directory.Exists(Path.Combine(git, "rebase-merge")) || Directory.Exists(Path.Combine(git, "rebase-apply")) ? "rebase"
        : File.Exists(Path.Combine(git, "CHERRY_PICK_HEAD")) ? "cherry-pick"
        : File.Exists(Path.Combine(git, "REVERT_HEAD")) ? "revert"
        : null;

    /// <param name="Prefix">The folder in the checkout with a final slash; empty for the checkout itself.</param>
    private readonly record struct Place(string Folder, string Prefix, GitIgnoreRules? Ignore, GitAttributeRules? Attributes, bool Ignored, bool Tool);

    /// <summary>Counts one checkout's local work.</summary>
    private sealed class Tally(string folder, int mostFiles)
    {
        private readonly int[] _counts = new int[Enum.GetValues<LocalFileKind>().Length];
        private readonly List<LocalDelta> _files = new();
        private bool _cut;

        public string Folder { get; } = folder;

        public List<string> Unknown { get; } = new();

        public List<AttachedCheckout> Attached { get; } = new();

        public List<UnpushedCommits> Unpushed { get; } = new();

        public List<InnerRepository> Inner { get; } = new();

        /// <summary>Gets Git's own folders of the repositories inside it that were read.</summary>
        public HashSet<string> GitFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Gets the submodules without files here, by path, and what to say when their repository is not here either.</summary>
        public List<(string Path, string Detail)> WithoutFiles { get; } = new();

        public List<(string Path, GitId Pointer)> LfsPointers { get; } = new();

        public bool FilesRead { get; set; } = true;

        public bool StagedRead { get; set; } = true;

        public bool CommitsRead { get; set; } = true;

        public int ToolFiles { get; set; }

        public long ToolBytes { get; set; }

        public int Stashes { get; set; }

        public int NotPushed { get; set; }

        public int LfsNotHere { get; set; }

        public string? InProgress { get; set; }

        /// <summary>Gets or sets how many tracked files could not be read, are only in the cloud, or were too much to read.</summary>
        public int NotCompared { get; set; }

        public int Filtered { get; set; }

        public void Add(LocalDelta file)
        {
            _counts[(int)file.Kind]++;
            if (_files.Count < mostFiles)
            {
                _files.Add(file);
            }
            else
            {
                _cut = true;
            }
        }

        public CheckoutState Done()
        {
            if (NotCompared > 0)
            {
                Unknown.Add($"{NotCompared:N0} tracked file(s) could not be compared: in use, only in the cloud, or too much to read.");
            }

            if (Filtered > 0)
            {
                Unknown.Add($"{Filtered:N0} file(s) pass through a Git filter program, which is not run, so changes cannot be told.");
            }

            return new CheckoutState(
                new LocalWork
                {
                    FilesRead = FilesRead,
                    StagedRead = FilesRead && StagedRead,
                    CommitsRead = CommitsRead,
                    Changed = _counts[(int)LocalFileKind.Changed],
                    Deleted = _counts[(int)LocalFileKind.Deleted],
                    Staged = _counts[(int)LocalFileKind.Staged],
                    Conflicts = _counts[(int)LocalFileKind.Conflict],
                    Untracked = _counts[(int)LocalFileKind.Untracked],
                    Ignored = _counts[(int)LocalFileKind.Ignored],
                    ToolFiles = ToolFiles,
                    ToolBytes = ToolBytes,
                    Stashes = Stashes,
                    InProgress = InProgress,
                    LfsNotHere = LfsNotHere,
                    Unpushed = Unpushed,
                    NotPushed = NotPushed,
                    Attached = Attached,
                    Files = _files.OrderByDescending(f => ToolFolders.IsOriginal(f.Path)).ThenByDescending(f => ToolFolders.IsAsset(f.Path)).ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                        .Take(MostShown).Select(f => new LocalFile(f.Path, f.Kind, f.Bytes)).ToList(),
                    Unknown = Unknown,
                },
                _files,
                _cut,
                Inner,
                LfsPointers);
        }
    }
}
