using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <param name="Relative">Relative to the project, with forward slashes.</param>
/// <param name="InCache">Whether a folder on the way is one that is usually emptied without asking.</param>
/// <param name="Generated">Whether it is in a folder the engine fills by itself.</param>
internal sealed record ProjectFile(string Relative, long Size, DateTime ModifiedUtc, bool InCache, bool Generated)
{
    public string Name => Relative[(Relative.LastIndexOf('/') + 1)..];

    public string Extension => Path.GetExtension(Relative).ToLowerInvariant();
}

/// <param name="Problem">Why the list of the project's own files is not complete; null when it is.</param>
/// <param name="CacheProblem">The same for the folders the engine fills by itself.</param>
internal sealed record ProjectListing(string Root, IReadOnlyList<ProjectFile> Files, string? Problem, string? CacheProblem)
{
    /// <summary>Gets which of the project's own files and folders are links and so were not looked into; null when none is.</summary>
    public string? Links { get; init; }
}

/// <summary>Reads a project's files. Links are not followed, cloud files are not downloaded and nothing is run.</summary>
internal static class ProjectFiles
{
    private const int MaxText = 16 * 1024 * 1024;
    private const long MaxHashed = 256L * 1024 * 1024;

    /// <summary>What the fingerprint of a very large file begins with: only its size, start and end are in it.</summary>
    public const string OfEnds = "ends-";

    /// <summary>Folders an engine or tool fills by itself, at the top of a project.</summary>
    private static readonly HashSet<string> Generated = new(StringComparer.OrdinalIgnoreCase)
    {
        "Library", "Temp", "Logs", "obj", "UserSettings", ".godot", ".import", "Intermediate", "DerivedDataCache", "Saved", "Binaries",
    };

    private static readonly HashSet<string> CacheNamed = new(StringComparer.OrdinalIgnoreCase) { "cache", ".cache", "caches", "tmp", "temp" };

    /// <summary>Other people's packages and version control: never part of the project itself.</summary>
    private static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", ".hg", ".svn", "node_modules", ".venv", "venv", "__pycache__", ".vs", ".idea", ".gradle", "$RECYCLE.BIN", "System Volume Information",
    };

    /// <summary>Whether a file, relative to the project, is in a folder the engine fills by itself.</summary>
    public static bool IsGenerated(string relative) => relative.IndexOf('/') is > 0 and var end && Generated.Contains(relative[..end]);

    /// <summary>The project's files.</summary>
    /// <param name="generated">Whether to look in the folders an engine fills by itself too.</param>
    public static ProjectListing List(string root, bool generated, CancellationToken ct, int max = 200_000)
    {
        var files = new List<ProjectFile>();
        var links = new List<string>();
        string? problem = null, cacheProblem = null;
        ProjectListing Listing() => new(root, files, problem, cacheProblem)
        {
            Links = links.Count == 0 ? null : $"{links[0]} is a link{(links.Count == 1 ? string.Empty : $", like {links.Count - 1} more")}, and links are not followed.",
        };
        var own = new Stack<(string Path, string Relative, bool Cache)>();
        var made = new Stack<(string Path, string Relative, bool Cache)>(); // after the project's own, which matter more
        own.Push((root, string.Empty, false));
        while (own.Count > 0 || made.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var generatedHere = own.Count == 0;
            var (path, relative, cache) = generatedHere ? made.Pop() : own.Pop();
            FileSystemInfo[] items;
            try
            {
                items = new DirectoryInfo(path).GetFileSystemInfos();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (relative.Length == 0)
                {
                    throw new DirectoryNotFoundException("The project folder is not there any more.", ex);
                }

                _ = generatedHere ? cacheProblem ??= $"{relative} could not be read." : problem ??= $"{relative} could not be read.";
                continue;
            }

            foreach (var item in items)
            {
                var name = relative.Length == 0 ? item.Name : relative + "/" + item.Name;
                var byEngine = generatedHere || (relative.Length == 0 && item is DirectoryInfo && Generated.Contains(item.Name));
                if (item is DirectoryInfo && Never.Contains(item.Name))
                {
                    continue;
                }

                if (item.Attributes.HasFlag(FileAttributes.ReparsePoint) && ExactPath.IsLink(item))
                {
                    if (!byEngine)
                    {
                        links.Add(name);
                    }
                    else if (generated)
                    {
                        cacheProblem ??= $"{name} is a link, and links are not followed.";
                    }

                    continue;
                }

                if (item is FileInfo file)
                {
                    if (files.Count >= max)
                    {
                        cacheProblem = $"The project has more than {max:N0} files; the rest was not looked at.";
                        problem = generatedHere ? problem : cacheProblem;
                        return Listing();
                    }

                    files.Add(new ProjectFile(name, file.Length, file.LastWriteTimeUtc, cache, generatedHere));
                }
                else if (!byEngine || generated)
                {
                    (byEngine ? made : own).Push((item.FullName, name, cache || byEngine || CacheNamed.Contains(item.Name)));
                }
            }
        }

        return Listing();
    }

    /// <summary>The start of a text file; null when it is missing, a link, online only or not readable.</summary>
    public static string? Text(string file, int max = MaxText)
    {
        try
        {
            using var stream = Open(file);
            if (stream == null)
            {
                return null;
            }

            using var reader = new StreamReader(stream);
            var buffer = new char[(int)Math.Min(stream.Length + 1, max)];
            return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The end of a log file.</summary>
    public static string? Tail(string file, int max = 2 * 1024 * 1024)
    {
        try
        {
            using var stream = Open(file);
            if (stream == null)
            {
                return null;
            }

            if (stream.Length > max)
            {
                stream.Seek(-max, SeekOrigin.End);
            }

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>A hash of a file's content (of a very large file, its size, start and end); null when it cannot be read.</summary>
    public static string? Fingerprint(string file)
    {
        try
        {
            using var stream = Open(file);
            if (stream == null)
            {
                return null;
            }

            if (stream.Length <= MaxHashed)
            {
                return Convert.ToHexString(SHA256.HashData(stream))[..20].ToLowerInvariant();
            }

            var part = new byte[4 * 1024 * 1024];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(BitConverter.GetBytes(stream.Length));
            hash.AppendData(part, 0, stream.ReadAtLeast(part, part.Length, throwOnEndOfStream: false));
            stream.Seek(-part.Length, SeekOrigin.End);
            hash.AppendData(part, 0, stream.ReadAtLeast(part, part.Length, throwOnEndOfStream: false));
            return OfEnds + Convert.ToHexString(hash.GetHashAndReset())[..20].ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The full path of a file named by the project's own data; null when that leads out of the project.</summary>
    public static string? Inside(string root, string relative)
    {
        try
        {
            var full = Path.GetFullPath(relative, root);
            return full.StartsWith(Path.TrimEndingDirectorySeparator(root) + "\\", StringComparison.OrdinalIgnoreCase) && full.IndexOf(':', 2) < 0 ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    /// <summary>Whether a path is on another PC. Such a one is never looked at: only asking for it signs the user in there.</summary>
    public static bool IsFar(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal);

    public static IReadOnlyList<string> Folders(string folder)
    {
        try
        {
            return !IsFar(folder) && Directory.Exists(folder) ? Directory.GetDirectories(folder).Order(StringComparer.OrdinalIgnoreCase).ToList() : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    public static IReadOnlyList<string> Files(string folder, string pattern)
    {
        try
        {
            return !IsFar(folder) && Directory.Exists(folder) ? Directory.GetFiles(folder, pattern).Order(StringComparer.OrdinalIgnoreCase).ToList() : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    private static FileStream? Open(string file)
    {
        var info = new FileInfo(file);
        return IsFar(file) || !info.Exists || ExactPath.IsOnlineOnly(info.Attributes) || ExactPath.IsLink(info)
            ? null
            : ReadPace.Open(file, FileShare.ReadWrite | FileShare.Delete);
    }
}
