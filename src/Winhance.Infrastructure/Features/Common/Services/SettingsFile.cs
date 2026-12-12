using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// 2.0 (plan B13, Z4): settings and state files that survive a power cut and a damaged file, silently.
/// <para>Saving writes a temporary file, flushes it to disk and then replaces the old file in one step, keeping
/// the previous copy as <c>&lt;file&gt;.bak</c>. A power cut leaves either the old file or the new one, never half
/// of one.</para>
/// <para>Loading never throws on damage: an empty, cut-off or unreadable file is moved to
/// <c>&lt;file&gt;.damaged</c> (kept for a look), the last good copy (<c>.bak</c>) is restored when there is one,
/// and otherwise the caller gets null and uses its defaults. A file that is merely locked or not accessible is
/// left alone (the I/O error reaches the caller). A deleted file is not brought back from its <c>.bak</c>:
/// deleting a settings file is how people reset it.</para>
/// <para>Upgrades: the first time a new version of the app replaces a file an older version wrote, the old file is
/// kept as <c>&lt;file&gt;.before-&lt;version&gt;</c>, so going back to the older version finds its settings as it
/// left them. Which version last wrote each file is noted in <c>.settings-versions</c> in the same folder.</para>
/// </summary>
public static class SettingsFile
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static int _saves;

    private static readonly string EntryVersion =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";

    private static readonly AsyncLocal<string?> VersionOverride = new();

    /// <summary>Gets or sets the app version that writes settings now: the app's own version. Setting it changes it
    /// for the calling flow only (tests), so tests running side by side do not see each other's version.</summary>
    public static string AppVersion
    {
        get => VersionOverride.Value ?? EntryVersion;
        set => VersionOverride.Value = value;
    }

    private static readonly object VersionsGate = new();

    /// <summary>One lock per file: two saves of one file at once (several quick changes each saving on a worker thread)
    /// would otherwise race to put their copy in place, and the second fails ("Cannot create a file when that file
    /// already exists").</summary>
    private static readonly ConcurrentDictionary<string, object> FileGates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets or sets where problems are logged when a caller passes no log (the app's log service).</summary>
    public static ILogService? FallbackLog { get; set; }

    /// <summary>The value stored in <paramref name="path"/>, the last good copy when the file is damaged, or
    /// null when there is no file or nothing good is left.</summary>
    /// <param name="parse">Turns the text into a value; it may throw or return null for text it cannot use.</param>
    public static T? Load<T>(string path, Func<string, T?> parse, ILogService? log = null)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(parse);
        RemoveLeftovers(path);
        if (!File.Exists(path))
        {
            return null;
        }

        var (value, damage) = Read(path, parse);
        if (value != null)
        {
            return value;
        }

        log ??= FallbackLog;
        var name = Path.GetFileName(path);
        var movedTo = SetAside(path);
        var backup = path + ".bak";
        var good = File.Exists(backup) ? TryRead(backup, parse) : null;
        if (good != null)
        {
            try
            {
                File.Copy(backup, path, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The value is used anyway; the next save writes the file.
            }

            log?.Log(LogLevel.Warning, $"Settings file {name} was damaged ({damage}). It was moved to {Path.GetFileName(movedTo)} and the last good copy was restored.");
            return good;
        }

        log?.Log(LogLevel.Warning, $"Settings file {name} was damaged ({damage}). It was moved to {Path.GetFileName(movedTo)}; defaults are used.");
        return null;
    }

    /// <summary>Saves <paramref name="text"/> to <paramref name="path"/> safely (see the class notes).</summary>
    public static void Save(string path, string text)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(text);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = $"{path}.{Environment.ProcessId}-{Interlocked.Increment(ref _saves)}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Utf8.GetBytes(text));
                stream.Flush(flushToDisk: true);
            }

            lock (FileGates.GetOrAdd(Path.GetFullPath(path), _ => new object()))
            {
                if (!File.Exists(path))
                {
                    File.Move(temp, path);
                    NoteWrittenBy(path, keepOld: false);
                    return;
                }

                NoteWrittenBy(path, keepOld: true);
                try
                {
                    File.Replace(temp, path, path + ".bak", ignoreMetadataErrors: true);
                }
                catch (Exception ex) when (ex is IOException or PlatformNotSupportedException or UnauthorizedAccessException)
                {
                    // Some drives (FAT, some network shares) cannot replace in one step.
                    File.Copy(path, path + ".bak", overwrite: true);
                    File.Move(temp, path, overwrite: true);
                }
            }
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>
    /// Notes that this version writes <paramref name="path"/>; when an older version (or a version from before these
    /// notes) wrote it, keeps that file first as <c>.before-&lt;this version&gt;</c> (once). Never fails a save.
    /// </summary>
    private static void NoteWrittenBy(string path, bool keepOld)
    {
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            var notes = Path.Combine(dir, ".settings-versions");
            var name = Path.GetFileName(path);
            lock (VersionsGate)
            {
                var lines = File.Exists(notes) ? new List<string>(File.ReadAllLines(notes)) : new List<string>();
                var at = lines.FindIndex(l => l.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
                var before = at >= 0 ? lines[at][(name.Length + 1)..] : null;
                if (before == AppVersion)
                {
                    return;
                }

                var kept = $"{path}.before-{AppVersion}";
                if (keepOld && !File.Exists(kept))
                {
                    File.Copy(path, kept);
                    (FallbackLog)?.Log(LogLevel.Info, $"Settings file {name} was written by {before ?? "an older version"}; kept as {Path.GetFileName(kept)} before this version changes it.");
                }

                var line = $"{name}={AppVersion}";
                if (at >= 0)
                {
                    lines[at] = line;
                }
                else
                {
                    lines.Add(line);
                }

                File.WriteAllLines(notes, lines);
                File.SetAttributes(notes, File.GetAttributes(notes) | FileAttributes.Hidden);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The save itself matters more than the note.
        }
    }

    /// <summary>Saves on a worker thread; see <see cref="Save"/>.</summary>
    public static Task SaveAsync(string path, string text, CancellationToken ct = default) =>
        Task.Run(() => Save(path, text), ct);

    /// <summary>Reads the file; damage is reported, I/O errors (locked, no access) are thrown.</summary>
    private static (T? Value, string Damage) Read<T>(string path, Func<string, T?> parse)
        where T : class
    {
        var text = File.ReadAllText(path);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (null, "it is empty");
        }

        if (text.IndexOf('\0') >= 0)
        {
            return (null, "it holds zeros where text should be");
        }

        try
        {
            var value = parse(text);
            return value != null ? (value, string.Empty) : (null, "it holds no settings");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (null, ex.Message);
        }
    }

    private static T? TryRead<T>(string path, Func<string, T?> parse)
        where T : class
    {
        try
        {
            return Read(path, parse).Value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string SetAside(string path)
    {
        var to = path + ".damaged";
        try
        {
            File.Move(path, to, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in place; the next save replaces it.
        }

        return to;
    }

    /// <summary>Removes temporary files of saves that never finished (older than a minute, so a save running in
    /// another window is left alone).</summary>
    private static void RemoveLeftovers(string path)
    {
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            {
                return;
            }

            var cutoff = DateTime.UtcNow.AddMinutes(-1);
            foreach (var temp in Directory.EnumerateFiles(dir, Path.GetFileName(path) + ".*.tmp"))
            {
                if (File.GetLastWriteTimeUtc(temp) < cutoff)
                {
                    TryDelete(temp);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }
}
