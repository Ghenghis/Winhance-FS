using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// 2.0 (plan B12): Windows strips a trailing dot or space from every part of a normal path, so a file named
/// "notes." (made by Linux, WSL, a camera or an archive) cannot be opened by its own name. The \?\ form is used
/// as-is; this returns it for such paths only, so the names shown and stored stay the normal ones.
/// </summary>
internal static class ExactPath
{
    /// <summary>Gets the online-only attributes of cloud files (OneDrive and others): reading them downloads them.</summary>
    internal const FileAttributes OnlineOnly = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    /// <summary>Returns <paramref name="path"/> in the \\?\ form when a part of it ends in a dot or a space.</summary>
    internal static string For(string path)
    {
        if (string.IsNullOrEmpty(path) || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal)
            || !Path.IsPathFullyQualified(path) || !HasOddPart(path))
        {
            return path;
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    /// <summary>
    /// Returns the form to hand to a Windows function directly: the \\?\ form also for paths of 248 characters or
    /// more, which Windows refuses unless long paths are turned on (.NET's own file calls handle those by themselves).
    /// </summary>
    internal static string ForNative(string path)
    {
        var exact = For(path);
        if (!ReferenceEquals(exact, path) || path.Length < 248 || !Path.IsPathFullyQualified(path)
            || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return exact;
        }

        var full = Path.GetFullPath(path); // the \\?\ form is taken literally: no "." or ".." parts
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>Gets a value indicating whether reading the file would download it from the cloud first.</summary>
    internal static bool IsOnlineOnly(FileAttributes attributes) => (int)attributes != -1 && (attributes & OnlineOnly) != 0;

    /// <summary>Returns the normal form of a path that may be in the \\?\ form (for showing and storing).</summary>
    internal static string Normal(string path) =>
        path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
        : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..]
        : path;

    /// <summary>Gets a value indicating whether the item is a junction or symbolic link (cloud folders are not).</summary>
    internal static bool IsLink(FileSystemInfo item) =>
        item.Attributes.HasFlag(FileAttributes.ReparsePoint) && item.LinkTarget != null;

    /// <summary>
    /// Lists files below <paramref name="root"/> the way every walk should: names ending in a dot or a space kept,
    /// junctions and links never followed (a junction to a parent would loop), folders that cannot be read or that
    /// disappear during the walk skipped.
    /// </summary>
    internal static IEnumerable<FileInfo> Files(string root, string pattern = "*", bool recursive = true)
    {
        foreach (var folder in recursive ? Walk(root, recursive: true) : new[] { new DirectoryInfo(root) })
        {
            FileInfo[] files;
            try
            {
                files = folder.GetFiles(pattern, Options);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            foreach (var file in files)
            {
                yield return file;
            }
        }
    }

    /// <summary>Lists the folders below <paramref name="root"/> (not itself), without following junctions or links.</summary>
    internal static IEnumerable<DirectoryInfo> Folders(string root, bool recursive = true) => Walk(root, recursive).Skip(1);

    private static readonly EnumerationOptions Options = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        MatchType = MatchType.Win32,
        ReturnSpecialDirectories = false,
    };

    /// <summary>The root, then every folder below it that is not a link (depth-first).</summary>
    private static IEnumerable<DirectoryInfo> Walk(string root, bool recursive)
    {
        var start = new DirectoryInfo(root);
        yield return start;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(start);
        while (pending.Count > 0)
        {
            DirectoryInfo[] children;
            try
            {
                children = pending.Pop().GetDirectories("*", Options);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue; // unreadable, or removed during the walk (a drive taken away)
            }

            foreach (var child in children)
            {
                if (IsLink(child))
                {
                    continue;
                }

                yield return child;
                if (recursive)
                {
                    pending.Push(child);
                }
            }
        }
    }

    private static bool HasOddPart(string path)
    {
        foreach (var part in path.Split('\\', '/'))
        {
            if (part.Length > 0 && part != "." && part != ".." && (part[^1] == '.' || part[^1] == ' '))
            {
                return true;
            }
        }

        return false;
    }
}
