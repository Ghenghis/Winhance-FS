using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace Winhance.Infrastructure.Features.Agent.Board;

/// <summary>
/// One bounded look into a HermesProof folder: which files the wanted parts of it have now, the newest first, and what is
/// in them. Only small files, never through a link. Everything that could not be read is told, by the part it belongs to.
/// </summary>
internal sealed class HermesFiles
{
    public const string Locks = "locks";
    public const string Tasks = "tasks";
    public const string Done = "tasks/done";
    public const string Inbox = "inbox";

    /// <summary>The queue folders of tasks that are not over.</summary>
    public static readonly string[] Queue = { "tasks/pending", "tasks/claimed", "tasks/blocked" };

    private const int MaxListed = 10_000;
    private const int MaxRead = 1000;
    private const int MaxInboxes = 100;
    private const int MaxFile = 1024 * 1024;
    private const long MaxBytes = 32L * 1024 * 1024;

    /// <summary>Longer than a tick of Windows' clock.</summary>
    public static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(50);

    private readonly string _folder;
    private readonly Dictionary<string, List<FileInfo>> _parts = new(StringComparer.Ordinal);
    private readonly List<(string Part, string Text)> _problems = new();
    private readonly List<string> _folders = new();
    private long _left = MaxBytes;

    public HermesFiles(string folder, IEnumerable<string> parts)
    {
        _folder = folder;
        foreach (var part in parts)
        {
            _parts[part] = List(part);
        }

        Stamp = AgentFiles.Hash(string.Join('\n', _parts.SelectMany(p => p.Value.Select(f => $"{p.Key}|{f.FullName}|{(f.Exists ? f.Length : -1)}|{(f.Exists ? f.LastWriteTimeUtc.Ticks : 0)}").Order(StringComparer.Ordinal)).Concat(_folders)));
    }

    /// <summary>Gets a hash of the names, sizes and times of the files, and of the times of their folders: the same while none
    /// was added, changed, moved or removed.</summary>
    public string Stamp { get; }

    /// <summary>Gets what was not read, a sentence each.</summary>
    public IReadOnlyList<string> Problems => _problems.Select(p => p.Text).Distinct().ToList();

    /// <summary>Gets a value indicating whether the last change is long enough ago to show in the times. Windows' clock stands
    /// still for up to 16 ms: what comes and goes within one tick leaves the same times behind.</summary>
    public bool IsSettled => _parts.Keys.Select(p => Path.Combine(_folder, p)).Append(_folder).All(f => DateTime.UtcNow - Directory.GetLastWriteTimeUtc(f) is var ago && (ago > Tick || ago < TimeSpan.Zero));

    /// <summary>What was not read of one part; null when all of it was.</summary>
    public string? ProblemOf(string part) => _problems.Where(p => p.Part == part).Select(p => p.Text).FirstOrDefault();

    /// <summary>The files of a part, the newest first.</summary>
    public IReadOnlyList<FileInfo> Of(string part) => _parts[part];

    /// <summary>What is in the files of a part.</summary>
    /// <param name="newest">Only so many are wanted; 0 for all, and then it is told when there are too many to read.</param>
    public IEnumerable<Dictionary<string, object?>> Read(string part, int newest = 0)
    {
        var files = _parts[part];
        if (newest == 0 && files.Count > MaxRead)
        {
            Say(part, $"It has more than {MaxRead} files in {part}; only the newest are read.");
        }

        return files.Take(newest == 0 ? MaxRead : newest).Select(f => Read(part, f)).OfType<Dictionary<string, object?>>();
    }

    public void Say(string part, string text) => _problems.Add((part, text));

    public static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // what cannot be looked at is not followed
        }
    }

    /// <summary>The bytes of a file that other programs may be writing; null when it is not there any more.</summary>
    /// <param name="tail">Only its last bytes when it is longer.</param>
    public static byte[]? Bytes(string path, int most, bool tail = false)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > most && !tail)
            {
                throw new IOException("The file is too large.");
            }

            stream.Position = Math.Max(0, stream.Length - most);
            var bytes = new byte[stream.Length - stream.Position];
            return bytes[..stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    private Dictionary<string, object?>? Read(string part, FileInfo file)
    {
        // HermesProof writes a file whole and then renames it, so one that is held for a moment is there the next.
        for (var again = false; ; again = true)
        {
            try
            {
                if (file.Exists && (_left -= file.Length) < 0)
                {
                    Say(part, "Its files are too large to read them all.");
                    return null;
                }

                if (file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    break;
                }

                var bytes = Bytes(file.FullName, MaxFile);
                if (bytes == null && (part != Locks || !Directory.Exists(file.DirectoryName)))
                {
                    return null; // moved or released since the list was made
                }

                if (bytes != null && HermesJson.Parse(bytes) is { } value)
                {
                    return value;
                }

                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (again)
                {
                    break;
                }

                Thread.Sleep(30);
            }
        }

        Say(part, part == Locks ? "A lock has no readable details; its agent may have stopped while it took it." : $"{OutsideText.Name(file.Name)} cannot be read.");
        return null;
    }

    private List<FileInfo> List(string part)
    {
        try
        {
            var at = _folder;
            foreach (var step in part.Split('/'))
            {
                at = Path.Combine(at, step);
                if (!Directory.Exists(at))
                {
                    return new List<FileInfo>();
                }

                if (IsLink(at))
                {
                    Say(part, $"Its folder {part} is a link to another place, so it is not read.");
                    return new List<FileInfo>();
                }
            }

            // Taken before the list: a file that moves on while the folders are listed one by one changes the time of its folder.
            _folders.Add($"{part}|{Directory.GetLastWriteTimeUtc(at).Ticks}");
            var here = new DirectoryInfo(at);
            var files = part switch
            {
                Locks => here.EnumerateDirectories("*.lockdir").Select(d => new FileInfo(Path.Combine(Real(d).FullName, "metadata.json"))),
                Inbox => here.EnumerateDirectories().Where(d => !d.Attributes.HasFlag(FileAttributes.ReparsePoint)).Take(MaxInboxes).SelectMany(d => d.EnumerateFiles("*.json")),
                _ => here.EnumerateFiles("*.json"),
            };
            var list = files.Take(MaxListed + 1).ToList();
            if (list.Count > MaxListed)
            {
                Say(part, $"It has more than {MaxListed} files in {part}; the rest is not looked at.");
            }

            return list.OrderByDescending(f => f.LastWriteTimeUtc).ThenBy(f => f.FullName, StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Say(part, $"Its {part} cannot be read.");
            return new List<FileInfo>();
        }

        static DirectoryInfo Real(DirectoryInfo folder) =>
            folder.Attributes.HasFlag(FileAttributes.ReparsePoint) ? throw new IOException("A lock is a link.") : folder;
    }
}
