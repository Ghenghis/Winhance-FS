using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>A part of an Ollama model: the blob it names and what it is for.</summary>
/// <param name="Role">"weights", "projector", "adapter", "template", "parameters", "system prompt", "messages", "license", "settings" or "unknown part".</param>
internal sealed record OllamaLayer(string Role, string Digest)
{
    public bool IsLarge => Role is "weights" or "projector";
}

/// <summary>One name in the store, e.g. <c>llama3:8b</c>.</summary>
/// <param name="CustomRisk">What suggests it is the user's own work.</param>
internal sealed record OllamaModel(string Name, string Revision, IReadOnlyList<OllamaLayer> Layers, List<string> CustomRisk)
{
    /// <summary>
    /// Gets a value indicating whether something shows that it was pulled: another registry in its name, or a public name
    /// with the license its publisher sent along. Ollama itself writes nowhere where a model came from.
    /// </summary>
    public bool FromRegistry { get; init; }

    public string? Architecture { get; init; }

    public string? SizeLabel { get; init; }

    public string? Quantization { get; init; }
}

/// <summary>
/// An Ollama model folder: which names use which blobs. A blob is only called free of use when every model list could be
/// read, one name alone uses it and nothing suggests that this name is the user's own work.
/// </summary>
internal sealed partial class OllamaStore
{
    /// <summary>Most model lists read; a store with more is treated as one that cannot be read in full.</summary>
    public const int MaxModels = 10_000;

    private const int MaxJson = 1 << 20;

    private readonly Dictionary<string, List<OllamaModel>> _users = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StoredFile> _blobs = new(StringComparer.Ordinal);
    private readonly List<OllamaModel> _models = new();

    private OllamaStore(string folder) => Folder = folder;

    public string Folder { get; }

    /// <summary>Gets the first model list that could not be read; null when all could.</summary>
    public string? Unreadable { get; private set; }

    public static bool IsAt(string folder) => Directory.Exists(Path.Combine(folder, "manifests")) && Directory.Exists(Path.Combine(folder, "blobs"));

    public static OllamaStore Open(string folder)
    {
        var store = new OllamaStore(folder);
        try
        {
            var lists = Path.Combine(folder, "manifests");
            var seen = 0;
            foreach (var file in Directory.EnumerateFiles(lists, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                var relative = Path.GetRelativePath(lists, file);
                if (++seen > MaxModels)
                {
                    store.Unreadable ??= relative;
                    break;
                }

                if (!store.Add(relative, file))
                {
                    store.Unreadable ??= relative;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            store.Unreadable ??= "manifests";
        }

        store.LookForOwnWork();
        return store;
    }

    /// <summary>What to type for a model; null when its name (the names of folders on the drive) is not a plain one, since the
    /// rest of it would then be a command of its own.</summary>
    public static string? Command(string verb, string model) => ModelPattern().IsMatch(model) ? $"ollama {verb} {model}" : null;

    /// <summary>Judges a file of the store and remembers what its blob takes.</summary>
    public Verdict Judge(string path, StoredFile stored, bool running)
    {
        var relative = Path.GetRelativePath(Folder, path);
        if (!relative.StartsWith("blobs\\", StringComparison.OrdinalIgnoreCase))
        {
            return new Verdict(StorageClass.Protected, relative.StartsWith("manifests\\", StringComparison.OrdinalIgnoreCase) ? "Ollama's list of models" : "Ollama's own files");
        }

        var name = Path.GetFileName(path);
        if (StorageRules.IsPartial(name))
        {
            return running
                ? new Verdict(StorageClass.Protected, "a download of Ollama, which is running")
                : new Verdict(StorageClass.Redistributable, "a download that did not finish; Ollama starts it again when the model is pulled");
        }

        var digest = Digest(name);
        if (digest == null || !_users.TryGetValue(digest, out var users))
        {
            return new Verdict(StorageClass.Protected, "an Ollama file that no model names");
        }

        _blobs[digest] = stored;
        if (!users.SelectMany(m => m.Layers).Any(l => l.Digest == digest && l.IsLarge))
        {
            return new Verdict(StorageClass.Protected, "parameters, templates and other settings of Ollama models");
        }

        if (Unreadable != null)
        {
            return new Verdict(StorageClass.Protected, "an Ollama model; not every model list could be read, so other models may use it");
        }

        if (users.Count > 1 || stored.Links > 1)
        {
            return new Verdict(StorageClass.Protected, "shared by several Ollama models");
        }

        return users[0].CustomRisk.Count > 0
            ? new Verdict(StorageClass.Protected, "an Ollama model that may be your own")
            : new Verdict(StorageClass.Redistributable, "Ollama models; they can be pulled again if they are still offered (not checked)");
    }

    /// <summary>The models as found, once every blob was measured.</summary>
    public IEnumerable<StorageModel> Describe() => _models.Select(m =>
    {
        var shared = m.Layers.Where(l => l.IsLarge).SelectMany(l => _users[l.Digest]).Where(o => !ReferenceEquals(o, m)).Select(o => o.Name).Distinct(StringComparer.Ordinal).ToList();
        var free = m.Layers.Where(l => l.IsLarge).DistinctBy(l => l.Digest).Sum(l => StorageRules.Reclaimable(
            new SpaceFacts(_blobs.GetValueOrDefault(l.Digest).Allocated, _blobs.GetValueOrDefault(l.Digest).Links == 1, VerifiedKeep: true, Custom: m.CustomRisk.Count > 0, Referenced: Unreadable != null || _users[l.Digest].Count > 1)));
        return new StorageModel(m.Name, "Ollama")
        {
            Revision = m.Revision,
            Architecture = m.Architecture,
            SizeLabel = m.SizeLabel,
            Quantization = m.Quantization,
            Bytes = m.Layers.DistinctBy(l => l.Digest).Sum(l => _blobs.GetValueOrDefault(l.Digest).Allocated),
            FreesBytes = free,
            IsComplete = m.Layers.All(l => File.Exists(BlobPath(l.Digest))),
            CustomRisk = m.CustomRisk,
            SharedWith = shared,
            Replacement = m.CustomRisk.Count > 0 ? null : Command("pull", m.Name),
            Parts = m.Layers.Select(l => new StorageModelPart(l.Role, l.Digest, _blobs.GetValueOrDefault(l.Digest).Allocated)).ToList(),
        };
    });

    /// <summary>A model is the user's own until something shows otherwise: one made here from a file on the disk looks like one
    /// that was pulled. What belongs to it alone would go with it.</summary>
    private void LookForOwnWork()
    {
        foreach (var model in _models)
        {
            if (model.CustomRisk.Count == 0 && !model.FromRegistry)
            {
                model.CustomRisk.Add("nothing shows that it came from a registry");
            }

            if (model.CustomRisk.Count > 0)
            {
                model.CustomRisk.AddRange(model.Layers.Where(l => l.Role is "template" or "parameters" && _users[l.Digest].Count == 1).Select(l => $"has its own {l.Role}").Distinct(StringComparer.Ordinal));
            }
        }
    }

    /// <summary>Reads one model list. False when it is not one.</summary>
    private bool Add(string relative, string file)
    {
        // host \ namespace \ model \ tag, as "ollama list" names them: the usual host and namespace are left out.
        var parts = relative.Split('\\');
        if (parts.Length != 4 || Json(file) is not { } json)
        {
            return false;
        }

        using (json.Document)
        {
            if (json.Document.RootElement is not { ValueKind: JsonValueKind.Object } root || !root.TryGetProperty("layers", out var list) || list.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var layers = new List<OllamaLayer>();
            var risk = new List<string>();
            var all = list.EnumerateArray().Select(l => (Layer: l, Role: (string?)null));
            if (root.TryGetProperty("config", out var config))
            {
                all = all.Prepend((config, "settings"));
            }

            foreach (var (layer, given) in all)
            {
                if (layer.ValueKind != JsonValueKind.Object || Digest(Text(layer, "digest")) is not { } digest)
                {
                    return false;
                }

                var role = given ?? RoleOf(Text(layer, "mediaType"));
                layers.Add(new OllamaLayer(role, digest));
                if (Text(layer, "from") != null)
                {
                    risk.Add("made on this PC from another model");
                }

                if (role is "adapter" or "system prompt" or "messages" or "unknown part")
                {
                    risk.Add($"has its own {role}");
                }
            }

            var known = parts[0] == "registry.ollama.ai";
            var name = $"{(known ? string.Empty : parts[0] + "/")}{(known && parts[1] == "library" ? string.Empty : parts[1] + "/")}{parts[2]}:{parts[3]}";
            var model = new OllamaModel(name, json.Hash, layers, risk.Distinct(StringComparer.Ordinal).ToList())
            {
                FromRegistry = !known || (parts[1] == "library" && layers.Exists(l => l.Role == "license")),
            };
            var settings = layers.Find(l => l.Role == "settings") is { } s ? Json(BlobPath(s.Digest)) : null;
            using (settings?.Document)
            {
                var weights = layers.Find(l => l.Role == "weights");
                var head = weights == null ? null : GgufHeader.Read(BlobPath(weights.Digest));
                var facts = settings?.Document.RootElement;
                model = model with
                {
                    Architecture = Text(facts, "model_family") ?? head?.Architecture,
                    SizeLabel = Text(facts, "model_type") ?? head?.SizeLabel,
                    Quantization = Text(facts, "file_type") ?? head?.Quantization,
                };
            }

            _models.Add(model);
            foreach (var digest in layers.Select(l => l.Digest).Distinct(StringComparer.Ordinal))
            {
                if (!_users.TryGetValue(digest, out var users))
                {
                    _users[digest] = users = new List<OllamaModel>();
                }

                users.Add(model);
            }

            return true;
        }
    }

    private string BlobPath(string digest) => Path.Combine(Folder, "blobs", digest);

    private static string RoleOf(string? mediaType) => mediaType?[(mediaType.LastIndexOf('.') + 1)..] switch
    {
        "model" => "weights",
        "projector" => "projector",
        "adapter" => "adapter",
        "template" or "prompt" => "template",
        "params" => "parameters",
        "system" => "system prompt",
        "messages" => "messages",
        "license" => "license",
        _ => "unknown part",
    };

    /// <summary>The file name of a blob (<c>sha256-...</c>), or null when the text is not a digest.</summary>
    private static string? Digest(string? text) => text != null && DigestPattern().IsMatch(text) ? "sha256-" + text[7..] : null;

    private static string? Text(JsonElement? element, string name) =>
        element is { ValueKind: JsonValueKind.Object } e && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 } text ? text : null;

    private static (JsonDocument Document, string Hash)? Json(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > MaxJson)
            {
                return null;
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return (JsonDocument.Parse(bytes), Convert.ToHexString(SHA256.HashData(bytes))[..12].ToLowerInvariant());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^[\w.][\w./:-]{0,250}\z")]
    private static partial Regex ModelPattern();

    [GeneratedRegex(@"^sha256[:-][0-9a-f]{64}\z")]
    private static partial Regex DigestPattern();
}
