using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>What the drive library file holds.</summary>
public sealed record SavedVolumes(int Version, int Generation, IReadOnlyList<KnownVolume> Volumes, IReadOnlyList<KnownProject> Projects);

/// <summary>
/// The drive library file (<c>%LOCALAPPDATA%\Winhance-FS\drives\library.json</c>, or the folder in
/// <c>WINHANCE_FS_DRIVES</c>), apart from the catalogs. Written whole, and the last good copy is kept beside it.
/// </summary>
public sealed class VolumeIdentityStore
{
    public const int Version = 1;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        IgnoreReadOnlyProperties = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private bool _newer;

    public VolumeIdentityStore(string? folder = null)
    {
        Folder = Path.GetFullPath(folder ?? DefaultFolder());
    }

    public string Folder { get; }

    public string FilePath => Path.Combine(Folder, "library.json");

    public string BackupPath => FilePath + ".bak";

    public static string DefaultFolder() =>
        Environment.GetEnvironmentVariable("WINHANCE_FS_DRIVES") is { Length: > 0 } custom
            ? Environment.ExpandEnvironmentVariables(custom)
            : AppDataPaths.InFsRoot("drives");

    public DateTime FileTimeUtc() => File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;

    /// <summary>The library, the last good copy when the file is damaged, or null when there is neither.</summary>
    public SavedVolumes? Load() => Read(FilePath) ?? Read(BackupPath);

    private SavedVolumes? Read(string file)
    {
        try
        {
            if (AgentFiles.ReadText(file) is not { } text)
            {
                return null;
            }

            // Asked by itself: what a later Winhance-FS wrote is never written over, also when not all of it is known here.
            _newer |= JsonSerializer.Deserialize<SavedVersion>(text, Json)?.Version > Version;
            return JsonSerializer.Deserialize<SavedVolumes>(text, Json) is { Volumes: not null, Projects: not null } saved
                && saved.Volumes.All(v => v is { Id: not null, LastRoot: not null, PastRoots: not null, Nickname: not null })
                && saved.Projects.All(p => p is { Id: not null, VolumeId: not null, RelativePath: not null })
                    ? saved
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public void Save(SavedVolumes saved)
    {
        if (_newer)
        {
            return;
        }

        Directory.CreateDirectory(Folder);
        var tmp = FilePath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(saved, Json));
            if (Read(FilePath) != null)
            {
                File.Copy(FilePath, BackupPath, overwrite: true); // only a readable file becomes the good copy
            }

            AgentFiles.Replace(tmp, FilePath);
        }
        finally
        {
            File.Delete(tmp);
        }
    }

    private sealed record SavedVersion(int Version);
}
