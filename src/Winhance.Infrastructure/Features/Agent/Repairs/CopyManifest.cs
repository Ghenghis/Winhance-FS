using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>One file of a copy, as it was when the plan was made.</summary>
/// <param name="Path">Below the folder copied; empty when a single file is copied.</param>
/// <param name="Modified">Its last write time in UTC ticks.</param>
public sealed record CopyFile(string Path, long Size, long Modified)
{
    /// <summary>Gets the SHA-256 its own name promises (model parts are named by it); null for other files.</summary>
    public string? Sha256 { get; init; }
}

/// <summary>A link on the way to a folder or inside it.</summary>
/// <param name="At">Where the link is (see <see cref="VolumeRef"/>).</param>
/// <param name="Target">Where it points, as written in it.</param>
public sealed record CopyLink(string At, string Target);

public sealed record CopyLeftOut(string Path, string Why);

/// <summary>Everything one step of a copy_verified plan copies, and everything it does not.</summary>
/// <param name="Route">Links that lead to the source or the destination. One that changes points somewhere else, and the plan is no longer valid.</param>
/// <param name="Links">Links inside the source: never followed or copied, but they must stay as they are too.</param>
public sealed record CopyManifest(IReadOnlyList<CopyFile> Files, IReadOnlyList<string> Folders, IReadOnlyList<CopyLink> Route, IReadOnlyList<CopyLink> Links, IReadOnlyList<CopyLeftOut> LeftOut)
{
    /// <summary>Gets where the copy goes (see <see cref="VolumeRef"/>).</summary>
    public string? Target { get; init; }

    /// <summary>Gets the bytes of all files.</summary>
    public long Bytes => Files.Sum(f => f.Size);
}

/// <summary>Manifests as one file each. A step names its manifest with a digest, so the plan's digest covers every file.</summary>
public static class CopyManifests
{
    /// <summary>The keys of a copy_verified step (<c>RepairStep.Data</c>).</summary>
    public const string Source = "source", Target = "target", Manifest = "manifest", ManifestDigest = "manifestDigest", Store = "store", Model = "model", Shared = "shared";

    /// <summary>The check whose receipt says that a project was copied and came back from the copy.</summary>
    public const string RestoreCheck = "restore-check";

    /// <summary>How the files of a copy that is not finished begin. They are kept: the copy goes on from them.</summary>
    public const string Unfinished = ".wfs-";

    public static string DefaultFolder() => AgentFiles.Folder("copies");

    /// <summary>The name of an unfinished copy: beside the file it becomes, and no other program's.</summary>
    /// <param name="id">The manifest's id.</param>
    /// <param name="index">The file's place in the manifest.</param>
    public static string PartName(string id, int index) => $"{Unfinished}{id[4..12]}-{index}.part";

    /// <summary>Whether a file belongs to an unfinished copy, which goes on from there when the user says so.</summary>
    public static bool IsPart(string name) => name.StartsWith(Unfinished, StringComparison.OrdinalIgnoreCase);

    public static (string Id, string Digest) Save(string folder, CopyManifest manifest)
    {
        var id = "man-" + Guid.NewGuid().ToString("N");
        var file = FileOf(folder, id);
        AgentFiles.Write(file, manifest);
        using var stream = File.OpenRead(file);
        return (id, Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant());
    }

    /// <summary>The manifest, or null when it is gone or is not the one the plan was approved with.</summary>
    public static CopyManifest? Load(string folder, string? id, string? digest)
    {
        if (!AgentFiles.IsId(id, "man-"))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(FileOf(folder, id!));
            return Convert.ToHexString(SHA256.HashData(bytes)).Equals(digest, StringComparison.OrdinalIgnoreCase)
                   && JsonSerializer.Deserialize<CopyManifest>(bytes, AgentFiles.Json) is { Files: not null, Folders: not null, Route: not null, Links: not null, LeftOut: not null } manifest
                   && manifest.Files.All(f => VolumeRef.IsPlain(f.Path)) && manifest.Folders.All(VolumeRef.IsPlain)
                ? manifest
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>"4.2 GB".</summary>
    /// <param name="culture">How numbers are written; the user's way when null.</param>
    public static string Size(long bytes, CultureInfo? culture = null)
    {
        string[] units = { "bytes", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        for (; size >= 1024 && unit < units.Length - 1; unit++)
        {
            size /= 1024;
        }

        return size.ToString("0.##", culture ?? CultureInfo.CurrentCulture) + " " + units[unit];
    }

    /// <summary>"1 file", "3 files".</summary>
    public static string Count(int n, string one, string? many = null, CultureInfo? culture = null) => $"{n.ToString("N0", culture ?? CultureInfo.CurrentCulture)} {(n == 1 ? one : many ?? one + "s")}";

    private static string FileOf(string folder, string id) => Path.Combine(folder, id + ".json");
}
