using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// The problem finders of plan H10 for a folder the search index does not hold: the same findings as the engine's
/// <c>nexus_index_problems</c>, by walking the folder (junctions and links are not followed). The rules (what is left
/// alone, which empty files are markers) are the engine's.
/// </summary>
public static class ProblemWalker
{
    /// <summary>A modified date more than this far ahead is "in the future".</summary>
    public static readonly TimeSpan FutureSlack = TimeSpan.FromDays(1);

    /// <summary>Folders whose empty subfolders and empty files belong to Windows or to programs.</summary>
    private static readonly string[] LeaveAlone =
    {
        @"\windows\", @"\program files\", @"\program files (x86)\", @"\programdata\", @"\$recycle.bin\",
        @"\system volume information\", @"\appdata\", @"\windowsapps\", @"\.git\", @"\node_modules\",
    };

    /// <summary>Empty files that are empty on purpose.</summary>
    private static readonly string[] Markers = { ".gitkeep", ".keep", ".nomedia", "__init__.py", "py.typed", ".placeholder" };

    /// <summary>Whether a path below the folder looked at (lower case, starting with <c>\</c>) is in a place Windows
    /// or a program keeps for itself.</summary>
    public static bool LeftAlone(string relativeLower)
    {
        var probe = relativeLower + "\\";
        return LeaveAlone.Any(p => probe.Contains(p, StringComparison.Ordinal));
    }

    /// <summary>Whether an empty file is empty on purpose.</summary>
    public static bool IsMarker(string name)
    {
        var lower = name.ToLowerInvariant();
        return Markers.Contains(lower) || lower.EndsWith(".lock", StringComparison.Ordinal) || lower == "lock";
    }

    /// <summary>Names that differ only by case, grouped (each group sorted ordinally).</summary>
    public static IReadOnlyList<IReadOnlyList<string>> CaseClashes(IEnumerable<string> names) =>
        names.GroupBy(n => n.ToLowerInvariant(), StringComparer.Ordinal)
            .Select(g => g.Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList())
            .Where(g => g.Count > 1)
            .Select(g => (IReadOnlyList<string>)g)
            .ToList();

    /// <summary>Walks <paramref name="folder"/> and returns the engine's report shape.</summary>
    public static NexusProblemReport Walk(string folder, NexusProblemOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var started = Environment.TickCount64;
        var root = Path.GetFullPath(folder);
        var w = new Walker(root, options, cancellationToken);
        var top = new DirectoryInfo(root);
        var stats = w.Visit(top, isTop: true);
        w.ReportEmptyChildren(stats, parentIsTopOrHasFiles: true);
        var limit = Math.Max(1, options.Limit);
        NexusProblemList List(string kind, List<NexusProblemItem> items) => new(kind, items.Count, items.Take(kind == "shortcuts" ? Math.Max(limit, 5000) : limit).ToList());
        return new NexusProblemReport(
            root,
            new[]
            {
                List("longPaths", w.LongPaths.OrderByDescending(i => i.Size).ThenByDescending(i => i.Count).ToList()),
                List("caseClashes", w.Clashes),
                List("emptyFolders", w.Empty.OrderByDescending(i => i.Count).ToList()),
                List("shortcuts", w.Shortcuts),
                List("futureDates", w.Future.OrderByDescending(i => i.ModifiedUtc).ToList()),
                List("zeroByte", w.Zero),
                List("crowded", w.Crowded.OrderByDescending(i => i.Count).ToList()),
            },
            true,
            Environment.TickCount64 - started);
    }

    private sealed class Stats
    {
        public string Path = string.Empty;
        public bool Skip;
        public long Files;
        public long Folders = 1;
        public long Entries = 1;
        public List<Stats> Children { get; } = new();
    }

    private sealed class Walker(string root, NexusProblemOptions options, CancellationToken ct)
    {
        private static readonly EnumerationOptions Listing = new()
        {
            IgnoreInaccessible = true,
            RecurseSubdirectories = false,
            ReturnSpecialDirectories = false,
            AttributesToSkip = 0,
        };

        private readonly DateTime _future = options.NowUtc + FutureSlack;

        public List<NexusProblemItem> LongPaths { get; } = new();

        public List<NexusProblemItem> Clashes { get; } = new();

        public List<NexusProblemItem> Empty { get; } = new();

        public List<NexusProblemItem> Shortcuts { get; } = new();

        public List<NexusProblemItem> Future { get; } = new();

        public List<NexusProblemItem> Zero { get; } = new();

        public List<NexusProblemItem> Crowded { get; } = new();

        public Stats Visit(DirectoryInfo dir, bool isTop)
        {
            ct.ThrowIfCancellationRequested();
            var stats = new Stats
            {
                Path = dir.FullName,
                Skip = !isTop && ((dir.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || LeftAlone(Relative(dir.FullName))),
            };
            var isLong = dir.FullName.Length >= options.LongPath;
            var names = new List<string>();
            long directFiles = 0;
            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = dir.EnumerateFileSystemInfos("*", Listing).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                entries = Array.Empty<FileSystemInfo>();
            }

            var longChildren = new List<(FileSystemInfo Item, Stats? Sub)>();
            foreach (var entry in entries)
            {
                names.Add(entry.Name);
                if (entry is DirectoryInfo sub)
                {
                    if ((sub.Attributes & FileAttributes.ReparsePoint) != 0)
                    {
                        // A junction or link: counted as an entry, not followed (its target is elsewhere).
                        stats.Entries++;
                        stats.Files++; // never call a folder holding a link empty
                        continue;
                    }

                    var child = Visit(sub, isTop: false);
                    stats.Children.Add(child);
                    stats.Files += child.Files;
                    stats.Folders += child.Folders;
                    stats.Entries += child.Entries;
                    if (!isLong && sub.FullName.Length >= options.LongPath)
                    {
                        longChildren.Add((sub, child));
                    }

                    continue;
                }

                var file = (FileInfo)entry;
                directFiles++;
                stats.Files++;
                stats.Entries++;
                if (!isLong && file.FullName.Length >= options.LongPath)
                {
                    longChildren.Add((file, null));
                }

                if (file.Extension.Equals(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    Shortcuts.Add(Item(file.FullName, file.Length, 0, null));
                }

                if (file.LastWriteTimeUtc > _future)
                {
                    Future.Add(Item(file.FullName, file.Length, 0, file.LastWriteTimeUtc));
                }

                if (file.Length == 0
                    && (file.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0
                    && !IsMarker(file.Name)
                    && !LeftAlone(Relative(file.FullName)))
                {
                    Zero.Add(Item(file.FullName, 0, 0, null));
                }
            }

            foreach (var (item, sub) in longChildren)
            {
                LongPaths.Add(Item(item.FullName, item.FullName.Length, sub?.Entries ?? 1, null));
            }

            if (isTop && isLong)
            {
                LongPaths.Add(Item(dir.FullName, dir.FullName.Length, stats.Entries, null));
            }

            foreach (var group in CaseClashes(names))
            {
                Clashes.Add(new NexusProblemItem(dir.FullName, 0, group.Count, null, group));
            }

            if (directFiles > options.Crowded)
            {
                Crowded.Add(Item(dir.FullName, 0, directFiles, null));
            }

            // Empty trees: named at the outermost empty folder, so a folder decides for its children once its own
            // total is known.
            if (!isTop)
            {
                ReportEmptyChildren(stats, parentIsTopOrHasFiles: stats.Files > 0);
            }

            return stats;
        }

        public void ReportEmptyChildren(Stats parent, bool parentIsTopOrHasFiles)
        {
            if (!parentIsTopOrHasFiles)
            {
                return;
            }

            foreach (var child in parent.Children.Where(c => c.Files == 0 && !c.Skip))
            {
                Empty.Add(Item(child.Path, 0, child.Folders, null));
            }
        }

        private string Relative(string path) =>
            "\\" + path[Math.Min(root.Length, path.Length)..].TrimStart('\\').ToLowerInvariant();

        private static NexusProblemItem Item(string path, long size, long count, DateTime? modified) =>
            new(path, size, count, modified, Array.Empty<string>());
    }
}
