using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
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

    /// <summary>The value in a file, or null when it is missing, unreadable or damaged.</summary>
    public static T? Read<T>(string file)
        where T : class
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return JsonSerializer.Deserialize<T>(stream, Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static void Write<T>(string file, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var tmp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
            File.Move(tmp, file, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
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
