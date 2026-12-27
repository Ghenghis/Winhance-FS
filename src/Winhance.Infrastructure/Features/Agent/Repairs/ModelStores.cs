using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>
/// The model folders of Ollama and LM Studio, read as files: neither app is started or asked. An Ollama model is a
/// manifest that names its parts by their SHA-256, and models share parts; an LM Studio model is a folder.
/// </summary>
public static partial class ModelStores
{
    public const string Ollama = "ollama", LmStudio = "lmstudio";

    /// <summary>Where the apps keep their models on this PC, only the folders that exist.</summary>
    public static IReadOnlyList<string> KnownFolders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Present(new[] { Environment.GetEnvironmentVariable("OLLAMA_MODELS"), Path.Combine(home, ".ollama", "models") }.Concat(LmStudioFolders(home)));
    }

    /// <summary>LM Studio's model folders, the one the user chose in it first.</summary>
    /// <param name="home">The user's folder; null for this user's.</param>
    public static IReadOnlyList<string> LmStudioFolders(string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var studio = new[] { Path.Combine(home, ".lmstudio"), Path.Combine(home, ".cache", "lm-studio") };
        return Present(studio.Select(DownloadsFolder).Concat(studio.Select(s => Path.Combine(s, "models"))));
    }

    public static ModelStore? Read(string folder)
    {
        try
        {
            return Directory.Exists(Path.Combine(folder, "manifests")) && Directory.Exists(Path.Combine(folder, "blobs")) ? ReadOllama(folder)
                : Directory.Exists(folder) ? ReadLmStudio(folder)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a model would load, as far as its files tell: every part is there with the content its name promises and
    /// weights start as their format does. The app that uses it is not started.
    /// </summary>
    /// <param name="hashes">SHA-256 of files that are not named by it, by path below the folder.</param>
    public static string? LoadProblem(string folder, string model, IReadOnlyDictionary<string, string> hashes, Action<long>? read, CancellationToken cancellationToken)
    {
        if (Read(folder) is not { } store || store.Models.FirstOrDefault(m => m.Name == model) is not { } found)
        {
            return $"{model} is not there.";
        }

        if (found.Problem != null)
        {
            return $"{model}: {found.Problem}";
        }

        var weights = store.Kind == Ollama ? OllamaWeights(folder, found) : found.Files.Where(f => f.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in found.Files)
        {
            var path = Path.Combine(folder, file);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            var expected = HashInName(file) ?? hashes.GetValueOrDefault(file);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 20];
            var first = true;
            int n;
            while ((n = stream.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (first && weights.Contains(file) && !buffer.AsSpan(0, Math.Min(n, 4)).SequenceEqual("GGUF"u8))
                {
                    return $"{model}: {Path.GetFileName(file)} is not a model file.";
                }

                first = false;
                hash.AppendData(buffer, 0, n);
                read?.Invoke(n);
            }

            if (expected != null && !Convert.ToHexString(hash.GetHashAndReset()).Equals(expected, StringComparison.OrdinalIgnoreCase))
            {
                return $"{model}: the content of {Path.GetFileName(file)} is not what it should be.";
            }
        }

        return null;
    }

    /// <summary>The SHA-256 a part is named by (<c>blobs\sha256-...</c>), or null.</summary>
    public static string? HashInName(string file) => BlobPattern().Match(file) is { Success: true } m ? m.Groups[1].Value : null;

    private static ModelStore ReadOllama(string folder)
    {
        var models = new List<StoredModel>();
        string? unread = null;
        var root = Path.Combine(folder, "manifests");
        foreach (var file in ExactPath.Files(root))
        {
            // registry/namespace/model/tag; anything else in there (an editor's settings) is not a model. As Ollama does,
            // the name leaves out only its own registry and that one's "library": no two manifests have the same name.
            var relative = Path.GetRelativePath(root, file.FullName);
            var parts = relative.Split('\\');
            if (parts.Length != 4)
            {
                unread ??= Parts(file.FullName) == null ? null : $"{relative} names model parts in a way that is not known";
                continue;
            }

            var place = parts[0] != "registry.ollama.ai" ? parts[0] + "/" + parts[1] + "/" : parts[1] == "library" ? string.Empty : parts[1] + "/";
            var name = place + parts[2] + ":" + parts[3];
            if (Parts(file.FullName) is not { } layers)
            {
                unread ??= $"the manifest of {name} cannot be read";
                models.Add(new StoredModel(name, 0, new[] { "manifests\\" + relative }, "its manifest cannot be read"));
                continue;
            }

            var blobs = layers.Select(l => (File: "blobs\\sha256-" + l.Hash, l.Size)).DistinctBy(b => b.File).ToList();
            var missing = blobs.Count(b => new FileInfo(Path.Combine(folder, b.File)) is not { Exists: true } i || i.Length != b.Size);
            models.Add(new StoredModel(name, blobs.Sum(b => b.Size) + file.Length, blobs.Select(b => b.File).Append("manifests\\" + relative).ToList(),
                missing == 0 ? null : $"{CopyManifests.Count(missing, "part")} of it is missing or incomplete"));
        }

        return new ModelStore(Ollama, folder, models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList(), unread);
    }

    private static HashSet<string> OllamaWeights(string folder, StoredModel model) =>
        Parts(Path.Combine(folder, model.Files[^1]))!.Where(p => p.Type.EndsWith("image.model", StringComparison.Ordinal)).Select(p => "blobs\\sha256-" + p.Hash).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>What a manifest names. A name that is not a plain hash makes it unreadable: it could lead anywhere.</summary>
    private static List<(string Hash, long Size, string Type)>? Parts(string manifest)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(manifest));
            var layers = json.RootElement.GetProperty("layers").EnumerateArray().ToList();
            if (json.RootElement.TryGetProperty("config", out var config))
            {
                layers.Add(config);
            }

            var parts = new List<(string, long, string)>();
            foreach (var layer in layers)
            {
                if (DigestPattern().Match(layer.GetProperty("digest").GetString() ?? string.Empty) is not { Success: true } digest)
                {
                    return null;
                }

                parts.Add((digest.Groups[1].Value, layer.GetProperty("size").GetInt64(), layer.TryGetProperty("mediaType", out var type) ? type.GetString() ?? string.Empty : string.Empty));
            }

            return parts.Count == 0 ? null : parts;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static ModelStore? ReadLmStudio(string folder)
    {
        var models = new List<StoredModel>();
        foreach (var publisher in ExactPath.Folders(folder, recursive: false))
        {
            foreach (var model in ExactPath.Folders(publisher.FullName, recursive: false))
            {
                var all = ExactPath.Files(model.FullName).ToList();
                var files = all.Where(f => !IsPartial(f.Name)).ToList();
                if (!files.Any(f => f.Extension.Equals(".gguf", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".safetensors", StringComparison.OrdinalIgnoreCase)))
                {
                    continue; // not a model: a script, a config, notes
                }

                var missing = files.Select(f => ShardPattern().Match(f.Name)).Where(m => m.Success)
                    .GroupBy(m => (m.Groups[1].Value, Total: int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture)))
                    .Sum(g => Math.Max(0, g.Key.Total - g.Count()));
                models.Add(new StoredModel(
                    publisher.Name + "/" + model.Name,
                    files.Sum(f => f.Length),
                    files.Select(f => Path.GetRelativePath(folder, f.FullName)).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList(),
                    missing > 0 ? $"{CopyManifests.Count(missing, "part")} of it is missing" : files.Count < all.Count ? "a download of it is not finished" : null));
            }
        }

        return models.Count == 0 ? null : new ModelStore(LmStudio, folder, models.OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList(), null);
    }

    private static bool IsPartial(string name) => name.StartsWith("downloading_", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".part", StringComparison.OrdinalIgnoreCase);

    private static List<string> Present(IEnumerable<string?> folders) => folders
        .Where(f => !string.IsNullOrWhiteSpace(f) && !ProjectFiles.IsFar(f) && Directory.Exists(f))
        .Select(f => Path.TrimEndingDirectorySeparator(Path.GetFullPath(f!)))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>The model folder the user chose in LM Studio.</summary>
    private static string? DownloadsFolder(string home)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(home, "settings.json")));
            return json.RootElement.TryGetProperty("downloadsFolder", out var folder) && folder.GetString() is { } path && Path.IsPathFullyQualified(path) ? path : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^sha256:([0-9a-f]{64})\z")]
    private static partial Regex DigestPattern();

    [GeneratedRegex(@"^blobs\\sha256-([0-9a-f]{64})\z")]
    private static partial Regex BlobPattern();

    [GeneratedRegex(@"^(.*)-\d{5}-of-(\d{5})\.gguf\z", RegexOptions.IgnoreCase)]
    private static partial Regex ShardPattern();
}
