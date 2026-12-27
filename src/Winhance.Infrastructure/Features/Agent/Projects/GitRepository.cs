using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <param name="Utc">When it was committed.</param>
internal sealed record GitCommit(GitId Tree, IReadOnlyList<GitId> Parents, DateTime Utc);

/// <summary>A linked worktree as its repository records it.</summary>
/// <param name="Folder">Null when the record does not name a folder on this PC.</param>
internal sealed record GitWorktree(string Name, string? Folder, string? Branch, GitId? Head);

/// <summary>
/// What a repository keeps once for all its worktrees: configuration, branches, commits and objects. Problems say what
/// could not be told; nothing is guessed. For one thread.
/// </summary>
internal sealed class GitStore
{
    private readonly Dictionary<GitId, GitCommit?> _commits = new();
    private readonly HashSet<GitId> _shallow;
    private readonly int _mostCommits;
    private (HashSet<GitId> Commits, bool All)? _pushed;

    /// <param name="folder">Git's own folder (the common one of a worktree).</param>
    public GitStore(string folder, int mostCommits)
    {
        Folder = folder;
        _mostCommits = mostCommits;
        Config = GitConfigFile.Parse(Text("config") ?? string.Empty);
        IdSize = Config.Get("extensions", "objectformat") == "sha256" ? 32 : 20;
        Objects = new GitObjects(Path.Combine(folder, "objects"), IdSize);
        _shallow = Lines("shallow").Select(l => GitId.Parse(l.Trim(), IdSize)).OfType<GitId>().ToHashSet();
        if (Objects.Borrows)
        {
            Problems.Add("Part of its history is kept in another repository (alternates), which is not read.");
        }

        if (Config.Get("extensions", "refstorage") is { } storage && storage != "files")
        {
            RefsRead = false;
            Problems.Add($"Its branches are stored in a form Winhance does not read ({storage}).");
        }

        ReadRefs();
        Worktrees = ReadWorktrees();
        Stashes = ReadStashes();
    }

    public string Folder { get; }

    public GitConfigFile Config { get; }

    public int IdSize { get; }

    public GitObjects Objects { get; }

    /// <summary>Gets a value indicating whether branches and stashes could be read, and are stored in a form that is read here.</summary>
    public bool RefsRead { get; private set; } = true;

    /// <summary>Gets every branch, tag and remote branch by its full name.</summary>
    public Dictionary<string, GitId> Refs { get; } = new(StringComparer.Ordinal);

    /// <summary>Gets the tags, notes and others that are neither branches, remote branches nor stashes.</summary>
    public IEnumerable<KeyValuePair<string, GitId>> OtherRefs => Refs.Where(r => r.Key != "refs/stash" && !r.Key.StartsWith("refs/heads/", StringComparison.Ordinal) && !r.Key.StartsWith("refs/remotes/", StringComparison.Ordinal));

    public IReadOnlyList<GitWorktree> Worktrees { get; }

    /// <summary>Gets the stashed commits.</summary>
    public IReadOnlyList<GitId> Stashes { get; }

    public List<string> Problems { get; } = new();

    /// <summary>Gets the address of origin, else of the first remote.</summary>
    public string? Remote => Config.Get("remote", "url", "origin") ?? Config.Names("remote").Select(n => Config.Get("remote", "url", n)).FirstOrDefault(u => u != null);

    /// <summary>A commit; null when it is not here, is damaged, or too many were read already.</summary>
    public GitCommit? Commit(GitId id)
    {
        if (_commits.TryGetValue(id, out var known))
        {
            return known;
        }

        return _commits.Count >= _mostCommits ? null : _commits[id] = Parse(id);
    }

    /// <summary>What Git keeps objects for: what is checked out, branches, remote branches, tags and stashes. Whatever none
    /// of them leads to is deleted some day.</summary>
    /// <param name="without">The Git folder of a linked worktree that does not count; null when all do.</param>
    public IEnumerable<GitId> Kept(string? without) =>
        Worktrees.Where(w => without == null || w.Name != Path.GetFileName(without)).Select(w => w.Head).Prepend(ReadHead(Folder, out _).Head).OfType<GitId>().Concat(Refs.Values).Concat(Stashes);

    /// <summary>Every commit a remote branch had at the last fetch or push.</summary>
    public (HashSet<GitId> Commits, bool All) Pushed(CancellationToken cancellationToken) =>
        _pushed ??= Reach(Refs.Where(r => r.Key.StartsWith("refs/remotes/", StringComparison.Ordinal)).Select(r => r.Value), null, cancellationToken);

    /// <summary>Every commit that leads to the given ones, without those in <paramref name="known"/> and what is before them.</summary>
    /// <returns>All is false when part of that history is not here or too long, so there may be more.</returns>
    public (HashSet<GitId> Commits, bool All) Reach(IEnumerable<GitId> tips, IReadOnlySet<GitId>? known, CancellationToken cancellationToken)
    {
        var (found, all) = (new HashSet<GitId>(), true);
        var next = new Stack<GitId>(tips);
        while (next.TryPop(out var id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (known?.Contains(id) == true || found.Contains(id))
            {
                continue;
            }

            if (Commit(id) == null)
            {
                all = false;
                continue;
            }

            found.Add(id);
            foreach (var parent in ParentsOf(id))
            {
                next.Push(parent);
            }
        }

        return (found, all);
    }

    /// <summary>The first commit of the history that leads to a commit; null when it is not all here.</summary>
    public GitId? First(GitId id, CancellationToken cancellationToken)
    {
        // Bounded: in a damaged or made-up repository a commit can be its own ancestor.
        for (var n = 0; n <= _mostCommits; n++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_shallow.Contains(id) || Commit(id) is not { } commit)
            {
                return null;
            }

            if (commit.Parents.Count == 0)
            {
                return id;
            }

            id = commit.Parents[0];
        }

        return null;
    }

    /// <summary>A commit's parents, except where a shallow clone was cut off.</summary>
    public IReadOnlyList<GitId> ParentsOf(GitId id) => _shallow.Contains(id) ? Array.Empty<GitId>() : Commit(id)?.Parents ?? Array.Empty<GitId>();

    /// <summary>The entries of a folder in a commit; null when it is not here.</summary>
    public IReadOnlyList<(int Mode, string Name, GitId Id)>? Tree(GitId id)
    {
        if (Objects.Read(id) is not (GitKind.Tree, { } data))
        {
            return null;
        }

        var entries = new List<(int, string, GitId)>();
        var at = 0;
        while (at < data.Length)
        {
            var space = Array.IndexOf(data, (byte)' ', at);
            var zero = space < 0 ? -1 : Array.IndexOf(data, (byte)0, space);
            if (zero < 0 || zero + 1 + IdSize > data.Length)
            {
                return null;
            }

            var mode = 0;
            for (var i = at; i < space; i++)
            {
                mode = (mode * 8) + (data[i] - '0');
            }

            entries.Add((mode, Encoding.UTF8.GetString(data, space + 1, zero - space - 1), GitId.From(data.AsSpan(zero + 1, IdSize))));
            at = zero + 1 + IdSize;
        }

        return entries;
    }

    /// <summary>The commit a tag stands for, or the id itself.</summary>
    public GitId Peel(GitId id)
    {
        for (var i = 0; i < 10 && Objects.Read(id) is (GitKind.Tag, { } data); i++)
        {
            if (GitId.Parse(Header(data, "object ").FirstOrDefault(), IdSize) is not { } target)
            {
                break;
            }

            id = target;
        }

        return id;
    }

    /// <summary>What a HEAD file names: a branch, or a commit by itself. <paramref name="isRead"/> is false when neither.</summary>
    public (string? Branch, GitId? Head) ReadHead(string gitFolder, out bool isRead)
    {
        var text = SharedFile.Text(Path.Combine(gitFolder, "HEAD"), 64 * 1024)?.Trim();
        const string prefix = "ref:";
        if (text?.StartsWith(prefix, StringComparison.Ordinal) == true)
        {
            isRead = true;
            var name = text[prefix.Length..].Trim();
            return (OutsideText.Short(Short(name), 250), Refs.TryGetValue(name, out var id) ? id : null);
        }

        var head = GitId.Parse(text, IdSize);
        isRead = head != null;
        return (null, head);
    }

    /// <summary>Lets go of files and memory; what is needed again is read again.</summary>
    public void Close()
    {
        Objects.Close();
        _commits.Clear();
        _pushed = null;
    }

    private GitCommit? Parse(GitId id)
    {
        if (Objects.Read(id) is not (GitKind.Commit, { } data) || GitId.Parse(Header(data, "tree ").FirstOrDefault(), IdSize) is not { } tree)
        {
            return null;
        }

        var parents = Header(data, "parent ").Select(p => GitId.Parse(p, IdSize)).OfType<GitId>().ToList();
        var committer = Header(data, "committer ").FirstOrDefault()?.Split(' ');
        var seconds = committer?.Length > 2 && long.TryParse(committer[^2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? Math.Clamp(s, 0, 253402300799) : 0;
        return new GitCommit(tree, parents, DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime);
    }

    /// <summary>The values of a header line in a commit or tag, up to the empty line before its message.</summary>
    private static IEnumerable<string> Header(byte[] data, string name)
    {
        var end = data.AsSpan().IndexOf("\n\n"u8);
        return Encoding.UTF8.GetString(data, 0, end < 0 ? data.Length : end).Split('\n').Where(l => l.StartsWith(name, StringComparison.Ordinal)).Select(l => l[name.Length..].Trim());
    }

    private void ReadRefs()
    {
        foreach (var line in Lines("packed-refs"))
        {
            var parts = line.TrimEnd().Split(' ', 2);
            if (parts.Length == 2 && GitId.Parse(parts[0], IdSize) is { } id)
            {
                Refs[parts[1]] = id;
            }
        }

        foreach (var file in RefFiles().Where(f => !f.Name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)))
        {
            var name = Path.GetRelativePath(Folder, file.FullName).Replace('\\', '/');
            var text = SharedFile.Text(file.FullName, 64 * 1024)?.Trim();
            if (GitId.Parse(text, IdSize) is { } id)
            {
                Refs[name] = id;
            }
            else if (text?.StartsWith("ref:", StringComparison.Ordinal) != true)
            {
                Problems.Add($"{Short(name)} could not be read.");
            }
        }
    }

    /// <summary>The files below refs. A folder that cannot be listed may hold branches, so they are then unknown.</summary>
    private List<FileInfo> RefFiles()
    {
        var files = new List<FileInfo>();
        var folders = new Stack<DirectoryInfo>();
        folders.Push(new DirectoryInfo(Path.Combine(Folder, "refs")));
        while (folders.TryPop(out var folder))
        {
            try
            {
                files.AddRange(folder.GetFiles());
                foreach (var inner in folder.GetDirectories().Where(d => !ExactPath.IsLink(d)))
                {
                    folders.Push(inner);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RefsRead = false;
                Problems.Add("Part of its branches could not be read.");
            }
        }

        return files;
    }

    private List<GitWorktree> ReadWorktrees()
    {
        var folder = Path.Combine(Folder, "worktrees");
        return !Directory.Exists(folder) ? new List<GitWorktree>() : Directory.EnumerateDirectories(folder).Order(StringComparer.OrdinalIgnoreCase).Select(entry =>
        {
            var file = SharedFile.Text(Path.Combine(entry, "gitdir"), 64 * 1024)?.Trim();
            var place = file is { Length: > 0 } && SharedFile.FullPath(file, entry) is { } dot ? Path.GetDirectoryName(dot) : null;
            var (branch, head) = ReadHead(entry, out var isRead);
            if (!isRead)
            {
                Problems.Add($"Which commit the worktree {Path.GetFileName(entry)} is on could not be read.");
            }

            return new GitWorktree(Path.GetFileName(entry), place, branch, head);
        }).ToList();
    }

    private List<GitId> ReadStashes()
    {
        if (!Refs.TryGetValue("refs/stash", out var last))
        {
            return new List<GitId>();
        }

        var log = Lines("logs/refs/stash").Select(l => l.Split(' ')).Where(p => p.Length > 1).Select(p => GitId.Parse(p[1], IdSize)).OfType<GitId>().Distinct().ToList();
        return log.Contains(last) ? log : log.Append(last).ToList();
    }

    private static string Short(string name) =>
        name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name["refs/heads/".Length..] : name.StartsWith("refs/", StringComparison.Ordinal) ? name["refs/".Length..] : name;

    private string[] Lines(string name) => Text(name)?.Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();

    /// <summary>One of Git's own files; null when there is none. When it is there and cannot be read, branches and stashes
    /// are unknown instead of none.</summary>
    private string? Text(string name)
    {
        var text = SharedFile.Text(Path.Combine(Folder, name), out var isUnread, 64 << 20);
        if (isUnread)
        {
            RefsRead = false;
            Problems.Add($"Git's own file {name} could not be read, so its branches and stashes cannot be told.");
        }

        return text;
    }
}

/// <summary>
/// A Git checkout or bare repository. For a linked worktree or a submodule, Git's own folder is read where the checkout
/// says it is, on this PC only.
/// </summary>
internal sealed class GitRepository
{
    private GitRepository(string folder, string gitFolder, GitStore store, bool isBare)
    {
        Folder = folder;
        GitFolder = gitFolder;
        Store = store;
        IsBare = isBare;
        (Branch, Head) = store.ReadHead(gitFolder, out var isRead);
        Problem = isRead ? null : "Which commit is checked out could not be read.";
    }

    /// <summary>Gets the working folder, or the repository itself when it is bare.</summary>
    public string Folder { get; }

    public string GitFolder { get; }

    public GitStore Store { get; }

    public bool IsBare { get; }

    /// <summary>Gets a value indicating whether another checkout holds its commits.</summary>
    public bool IsLinked => !GitFolder.Equals(Store.Folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gets a value indicating whether its Git folder is kept inside the repository of the project around it.</summary>
    public bool IsSubmodule => Store.Folder.IndexOf(@"\.git\", StringComparison.OrdinalIgnoreCase) is >= 0 and var at && Store.Folder.IndexOf(@"\modules\", at, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>Gets the branch checked out; null when a commit is checked out by itself.</summary>
    public string? Branch { get; }

    /// <summary>Gets the commit checked out; null before the first commit, or when it cannot be told.</summary>
    public GitId? Head { get; }

    public string? Problem { get; }

    /// <summary>Opens the checkout at a folder, or a bare repository; null when it is neither.</summary>
    /// <param name="storeOf">Gives the store of a Git folder; the caller shares and closes them.</param>
    /// <param name="problem">Why a folder that looks like a checkout could not be opened.</param>
    public static GitRepository? Open(string folder, Func<string, GitStore> storeOf, out string? problem)
    {
        problem = null;
        try
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            var dot = Path.Combine(full, ".git");
            var bare = false;
            string? git;
            if (Directory.Exists(dot))
            {
                git = dot;
                if (new DirectoryInfo(dot).LinkTarget != null)
                {
                    problem = "Its .git folder is a link to another place, which is not followed.";
                    return null;
                }
            }
            else if (File.Exists(dot))
            {
                const string prefix = "gitdir:";
                var line = SharedFile.Text(dot, 64 * 1024)?.Trim();
                git = line?.StartsWith(prefix, StringComparison.Ordinal) == true ? SharedFile.FullPath(line[prefix.Length..].Trim(), full) : null;
                if (git == null || !File.Exists(Path.Combine(git, "HEAD")))
                {
                    problem = "Its .git file names a repository that is not here.";
                    return null;
                }
            }
            else if (IsRepository(full))
            {
                (git, bare) = (full, true);
            }
            else
            {
                return null;
            }

            var common = SharedFile.Text(Path.Combine(git, "commondir"), 64 * 1024)?.Trim() is { Length: > 0 } other ? SharedFile.FullPath(other, git) : git;
            if (common == null || !IsRepository(common))
            {
                problem = "Its repository is not complete or not here.";
                return null;
            }

            return new GitRepository(full, git, storeOf(common), bare);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problem = "Its Git folder could not be read.";
            return null;
        }
    }

    private static bool IsRepository(string folder) =>
        File.Exists(Path.Combine(folder, "HEAD")) && Directory.Exists(Path.Combine(folder, "objects")) && Directory.Exists(Path.Combine(folder, "refs"));
}
