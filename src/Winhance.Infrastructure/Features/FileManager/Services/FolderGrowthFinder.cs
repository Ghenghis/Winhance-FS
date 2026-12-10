using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Finds the files and folders that grew in a period from the Activity log (plan H11, H7). An event carries a
/// file's size after the change, not before, so a file's growth is its size now minus its size when the period
/// began: 0 for a file created in the period, its last size seen before the period when the log has one, and
/// otherwise its size at its first change in the period (a lower bound: a file that grows all day shows the growth
/// since its first change). Moves and renames carry the file along without growth; a deleted file counts as shrinkage
/// where it was.
/// </summary>
public static class FolderGrowthFinder
{
    /// <summary>A folder that grew this much in a day is "grew fast" (5 GB).</summary>
    public const long FastGrowth = 5L * 1024 * 1024 * 1024;

    /// <summary>Files named per folder.</summary>
    public const int TopFiles = 5;

    /// <summary>Growth per file since <paramref name="since"/>, largest first: files that grew, then files that shrank
    /// or were deleted in the period with what they lost as negative growth; files whose size did not change are left
    /// out.</summary>
    /// <param name="events">Activity events newest first, as the activity log gives them (its times are whole seconds:
    /// events of the same second are taken in the reverse of the order given, so the oldest comes first); events
    /// before <paramref name="since"/> give earlier sizes.</param>
    public static IReadOnlyList<GrownFile> GrownFiles(IEnumerable<NexusActivity> events, DateTime since)
    {
        var before = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var files = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in events.Where(e => !e.IsFolder && !string.IsNullOrEmpty(e.Path)).Reverse().OrderBy(e => e.Time))
        {
            if (e.Time < since)
            {
                Remember(before, e);
                continue;
            }

            switch (e.Kind)
            {
                case NexusActivityKind.Created:
                    // A file replaced in the period (deleted, then created again) grows from the size it had.
                    files[e.Path] = files.TryGetValue(e.Path, out var replaced)
                        ? new Track(replaced.Start, e.Size, replaced.Start == 0)
                        : new Track(0, e.Size, true);
                    break;
                case NexusActivityKind.Modified:
                    if (files.TryGetValue(e.Path, out var changed))
                    {
                        changed.Size = e.Size;
                    }
                    else
                    {
                        files[e.Path] = new Track(before.TryGetValue(e.Path, out var was) ? was : e.Size, e.Size, false);
                    }

                    break;
                case NexusActivityKind.Deleted:
                    if (files.TryGetValue(e.Path, out var gone))
                    {
                        gone.Size = 0;
                        gone.Deleted = true;
                    }
                    else
                    {
                        files[e.Path] = new Track(before.TryGetValue(e.Path, out var had) ? had : e.Size, 0, false) { Deleted = true };
                    }

                    break;
                case NexusActivityKind.Renamed:
                case NexusActivityKind.Moved:
                    var from = e.OldPath ?? string.Empty;
                    if (files.Remove(from, out var moved))
                    {
                        moved.Size = e.Size;
                        files[e.Path] = moved;
                    }
                    else
                    {
                        var start = before.Remove(from, out var size) ? size : e.Size;
                        files[e.Path] = new Track(start, e.Size, false);
                    }

                    break;
            }
        }

        return files
            .Where(f => !f.Value.Deleted && f.Value.Size != f.Value.Start)
            .Select(f => new GrownFile(f.Key, f.Value.Size - f.Value.Start, f.Value.Size, f.Value.IsNew))
            .Concat(files.Where(f => f.Value.Deleted && f.Value.Start > 0).Select(f => new GrownFile(f.Key, -f.Value.Start, 0, false)))
            .OrderByDescending(f => f.Grown)
            .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// The folders that grew by <paramref name="threshold"/> or more, deepest first: a folder is named when no folder
    /// inside it is, or when it grew by the threshold beyond the folders inside it that are named. Drive roots are
    /// never named (the drive forecast covers them). Growth is net: files deleted in a folder count against it.
    /// </summary>
    /// <param name="files">Per-file growth from <see cref="GrownFiles"/> (negative for deleted files).</param>
    public static IReadOnlyList<FolderGrowth> FastFolders(IReadOnlyList<GrownFile> files, long threshold = FastGrowth, int topFiles = TopFiles)
    {
        var growth = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            foreach (var folder in Ancestors(f.Path))
            {
                growth[folder] = growth.TryGetValue(folder, out var g) ? g + f.Grown : f.Grown;
            }
        }

        // Deepest first, so a folder sees which folders inside it are already named.
        var named = new List<(string Folder, long Grown)>();
        foreach (var (folder, grown) in growth.Where(g => g.Value >= threshold).OrderByDescending(g => Depth(g.Key)).ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
        {
            // Only the outermost named folders inside it: a named folder inside another named one is already in that
            // one's total.
            var within = named.Where(n => IsInside(n.Folder, folder)).ToList();
            var inside = within.Where(n => !within.Any(o => IsInside(n.Folder, o.Folder))).Sum(n => n.Grown);
            if (grown - inside >= threshold)
            {
                named.Add((folder, grown));
            }
        }

        return named
            .OrderByDescending(n => n.Grown)
            .Select(n => new FolderGrowth(
                n.Folder,
                n.Grown,
                files.Where(f => f.Grown > 0 && IsInside(f.Path, n.Folder)).Take(topFiles).ToList()))
            .ToList();
    }

    /// <summary>The folders holding a file, nearest first, without the drive root.</summary>
    internal static IEnumerable<string> Ancestors(string path)
    {
        var folder = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(folder))
        {
            var parent = Path.GetDirectoryName(folder);
            if (parent == null)
            {
                yield break; // a root
            }

            yield return folder;
            folder = parent;
        }
    }

    private static bool IsInside(string path, string folder) =>
        path.Length > folder.Length
        && path.StartsWith(folder, StringComparison.OrdinalIgnoreCase)
        && (path[folder.Length] == '\\' || folder.EndsWith('\\'));

    private static int Depth(string folder) => folder.Count(c => c == '\\');

    private static void Remember(Dictionary<string, long> sizes, NexusActivity e)
    {
        switch (e.Kind)
        {
            case NexusActivityKind.Deleted:
                sizes.Remove(e.Path);
                break;
            case NexusActivityKind.Renamed:
            case NexusActivityKind.Moved:
                if (e.OldPath != null)
                {
                    sizes.Remove(e.OldPath);
                }

                sizes[e.Path] = e.Size;
                break;
            default:
                sizes[e.Path] = e.Size;
                break;
        }
    }

    private sealed class Track(long start, long size, bool isNew)
    {
        public long Start { get; } = start;

        public long Size { get; set; } = size;

        public bool IsNew { get; } = isNew;

        public bool Deleted { get; set; }
    }
}
