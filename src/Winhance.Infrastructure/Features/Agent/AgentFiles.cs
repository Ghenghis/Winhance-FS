using System;
using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Winhance.Core.Features.Common.Helpers;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Where the agent contract keeps its files, and how: JSON written whole (a temporary file, then renamed).</summary>
public static class AgentFiles
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        IgnoreReadOnlyProperties = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>For tool results, which are often anonymous objects: read-only properties are written too.</summary>
    public static readonly JsonSerializerOptions Results = new(Json) { IgnoreReadOnlyProperties = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary><c>%LOCALAPPDATA%\Winhance-FS\agent</c>, or the folder in <c>WINHANCE_FS_AGENT_DATA</c>.</summary>
    public static string Folder(string name)
    {
        var root = Environment.GetEnvironmentVariable("WINHANCE_FS_AGENT_DATA") is { Length: > 0 } custom
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom))
            : AppDataPaths.InFsRoot("agent");
        return Path.Combine(root, name);
    }

    /// <summary>Files that are there and could not be opened the last time they were read.</summary>
    private static readonly ConcurrentDictionary<string, bool> Unread = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The value in a file, or null when it is missing, unreadable or damaged. A file that lacks a part its type
    /// always has is damaged too: nobody who reads it has to expect a hole. One that could not be opened is not written over
    /// afterwards (see <see cref="Write{T}"/>).</summary>
    public static T? Read<T>(string file)
        where T : class
    {
        try
        {
            return Open(file, s => JsonSerializer.Deserialize<T>(s, Json)) is { } value && WholeValue.Is(value) ? value : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The text of a file, or null when it is missing or cannot be read.</summary>
    public static string? ReadText(string file) => Open(file, s =>
    {
        using var reader = new StreamReader(s);
        return reader.ReadToEnd();
    });

    /// <summary>Reads a file. While another program puts a new one in its place, or a virus scanner looks at it, it cannot be
    /// opened for a moment: what is there must not look gone because of that.</summary>
    private static T? Open<T>(string file, Func<Stream, T?> read)
        where T : class
    {
        for (var i = 0; ; i++)
        {
            try
            {
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                Unread.TryRemove(file, out _);
                return read(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!File.Exists(file))
                {
                    Unread.TryRemove(file, out _);
                    return null;
                }

                if (i == (ex is IOException ? 25 : 5))
                {
                    Unread[file] = true;
                    return null;
                }

                Thread.Sleep(20);
            }
        }
    }

    /// <exception cref="IOException">The file could not be written, or is there and could not be read just before: what is changed
    /// in a list that looked empty for that reason would replace all the rest of it.</exception>
    public static void Write<T>(string file, T value)
    {
        if (Unread.TryRemove(file, out _) && File.Exists(file))
        {
            throw new IOException($"{Path.GetFileName(file)} is used by another program at the moment, so nothing was changed. Try again.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
            Replace(tmp, file);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    /// <summary>Puts a finished file in the place of another. Windows refuses that while any program has the old one open, if
    /// only to read it, so it is tried again for up to half a second.</summary>
    public static void Replace(string finished, string file)
    {
        for (var i = 0; ; i++)
        {
            try
            {
                File.Move(finished, file, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && i < 50)
            {
                Thread.Sleep(10);
            }
        }
    }

    /// <summary>Clears a file that is not needed any more. One that somebody reads now is left for the next time.</summary>
    public static void Clear(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next time clears it.
        }
    }

    /// <summary>
    /// When a file was last added to a folder, replaced or removed there; while that is the same, the folder need not be
    /// listed again. Null when it is not there, and while it changed only just now: some file systems count in steps of two
    /// seconds, so the next change could look like this one.
    /// </summary>
    public static DateTime? SettledUtc(string folder) =>
        Directory.Exists(folder) && Directory.GetLastWriteTimeUtc(folder) is var changed && DateTime.UtcNow - changed > TimeSpan.FromSeconds(4) ? changed : null;

    /// <summary>A short stable hash for ids and keys.</summary>
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20].ToLowerInvariant();

    /// <summary>Whether an id is one of ours, so that it can never name another file.</summary>
    public static bool IsId(string? id, string prefix) =>
        id != null && id.Length is > 4 and <= 80 && id.StartsWith(prefix, StringComparison.Ordinal) && id.AsSpan(prefix.Length).IndexOfAnyExceptInRange('0', 'z') < 0
        && id.AsSpan(prefix.Length).IndexOfAny(":;<=>?@[\\]^`") < 0;
}
