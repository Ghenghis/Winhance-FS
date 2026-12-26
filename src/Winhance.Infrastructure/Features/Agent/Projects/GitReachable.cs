using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>
/// Which objects of a repository are there to stay: those its branches, tags, stashes and worktrees lead to. Git deletes
/// all others by itself some day, so finding one of those proves nothing. History is followed only as far as a question
/// needs. For one thread.
/// </summary>
/// <param name="without">The Git folder of a linked worktree that does not count; null when all do.</param>
/// <param name="most">How many objects are followed at most.</param>
internal sealed class GitReachable(GitStore store, string? without, int most, CancellationToken cancellationToken)
{
    private readonly HashSet<GitId> _seen = new();
    private readonly Stack<GitId> _folders = new();
    private HashSet<GitId>? _commits;
    private Queue<GitId> _next = new();
    private bool _allCommits = true;
    private bool _allFolders = true;

    public GitStore Store => store;

    /// <summary>Whether a commit or tag is there to stay; null when that cannot be told.</summary>
    public bool? HasCommit(GitId id) => Commits().Contains(id) ? true : _allCommits ? false : null;

    /// <summary>The same for the content of a file. What is checked out is looked at first.</summary>
    public bool? HasFile(GitId id)
    {
        Commits();
        while (!_seen.Contains(id))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_seen.Count > most)
            {
                return null;
            }

            if (_folders.TryPop(out var folder))
            {
                var entries = store.Tree(folder);
                _allFolders &= entries != null;
                foreach (var (mode, _, entry) in entries ?? Enumerable.Empty<(int, string, GitId)>())
                {
                    // A submodule's commit is kept in its own repository.
                    if ((mode & 0xF000) != GitIndexEntry.Repository && _seen.Add(entry) && (mode & 0xF000) == GitIndexEntry.Folder)
                    {
                        _folders.Push(entry);
                    }
                }
            }
            else if (_next.TryDequeue(out var commit))
            {
                var tree = store.Commit(commit)?.Tree;
                _allFolders &= tree != null;
                if (tree is { } top && _seen.Add(top))
                {
                    _folders.Push(top);
                }
            }
            else
            {
                return _allCommits && _allFolders ? false : null;
            }
        }

        return true;
    }

    private HashSet<GitId> Commits()
    {
        if (_commits != null)
        {
            return _commits;
        }

        var kept = store.Kept(without).Distinct().ToList();
        var tips = kept.Select(store.Peel).Distinct().ToList();
        (_commits, var all) = store.Reach(tips, null, cancellationToken);
        _allCommits = all && store.Problems.Count == 0;
        _next = new Queue<GitId>(tips.Where(_commits.Contains).Concat(_commits));
        _commits.UnionWith(kept); // a tag is an object of its own
        return _commits;
    }
}
