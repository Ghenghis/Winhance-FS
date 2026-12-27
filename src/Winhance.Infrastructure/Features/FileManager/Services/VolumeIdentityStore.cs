using System;
using System.Collections.Generic;
using System.IO;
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
            if (!File.Exists(file) || JsonSerializer.Deserialize<SavedVolumes>(File.ReadAllText(file), Json) is not { Volumes: not null, Projects: not null } saved || !WholeValue.Is(saved))
            {
                return null;
            }

            _newer |= saved.Version > Version; // a later Winhance-FS wrote it: read what is known, never write over it
            return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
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

            File.Move(tmp, FilePath, overwrite: true);
        }
        finally
        {
            File.Delete(tmp);
        }
    }
}
