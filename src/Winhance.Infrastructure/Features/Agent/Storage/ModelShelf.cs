using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>A model file found outside Ollama, held back until its whole folder was seen.</summary>
/// <param name="Allocated">What it adds to the plan (nothing when it was counted under another name).</param>
/// <param name="Library">LM Studio's models folder it is in; null for a file of its own.</param>
/// <param name="Needed">Whether something may look for it right there, so it is never a spare copy.</param>
internal sealed record ShelfFile(string Path, StoredFile Stored, long Allocated, DateTime ModifiedUtc, string? Library, bool Needed, bool InDownloads)
{
    public GgufInfo? Head { get; init; }
}

/// <summary>A file with what was made of it, and the model it is part of.</summary>
internal sealed record ShelfModel(StorageModel Model, IReadOnlyList<ShelfFile> Files, Verdict Verdict);

/// <summary>
/// Model files of LM Studio and loose ones. Weights in LM Studio's publisher\model layout can be had again under that
/// name, unless something beside them looks like the user's own work. A loose model file is never judged by its name.
/// </summary>
internal sealed partial class ModelShelf
{
    /// <summary>Most model files looked into; more are simply protected.</summary>
    public const int MaxFiles = 5_000;

    public const string MayBeOwn = "a model file that may be your own";

    private readonly List<ShelfFile> _files = new();
    private readonly HashSet<string> _own = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Takes a model file. False when there are too many.</summary>
    public bool Add(ShelfFile file)
    {
        if (_files.Count >= MaxFiles)
        {
            return false;
        }

        _files.Add(file.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) ? file with { Head = GgufHeader.Read(file.Path) } : file);
        return true;
    }

    /// <summary>Judges what lies beside the weights in LM Studio's models folder. A file that did not come with a model
    /// marks its folder as the user's own.</summary>
    public Verdict Beside(string library, string path, bool running)
    {
        var name = Path.GetFileName(path);
        if (StorageRules.IsPartial(name))
        {
            return running
                ? new Verdict(StorageClass.Protected, "a download of LM Studio, which is running")
                : new Verdict(StorageClass.Redistributable, "a download that did not finish; LM Studio starts it again when the model is chosen");
        }

        if (StorageRules.ProtectedKind(name) is { } kept)
        {
            _own.Add(ModelFolder(library, path));
            return kept;
        }

        return new Verdict(StorageClass.Protected, "settings and notes of LM Studio's models");
    }

    /// <summary>The models, with a judgement for each of their files.</summary>
    public IEnumerable<ShelfModel> Describe()
    {
        foreach (var folder in _files.GroupBy(f => f.Library == null ? Path.GetDirectoryName(f.Path)! : ModelFolder(f.Library, f.Path), StringComparer.OrdinalIgnoreCase))
        {
            var projectors = folder.Where(IsProjector).ToList();
            var weights = folder.Except(projectors)
                .GroupBy(f => (Folder: Path.GetDirectoryName(f.Path)!.ToUpperInvariant(), Stem: ShardPattern().Match(Path.GetFileNameWithoutExtension(f.Path)) is { Success: true } m ? m.Groups["stem"].Value : Path.GetFileNameWithoutExtension(f.Path)))
                .ToList();
            foreach (var group in weights)
            {
                yield return Model(folder.Key, group.Key.Stem, group.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList(), weights.Count == 1 ? projectors : new List<ShelfFile>());
            }

            // A projector serves every model of its folder, so with several of them it belongs to none.
            if (weights.Count != 1)
            {
                foreach (var projector in projectors)
                {
                    var model = new StorageModel(Path.GetFileName(projector.Path), projector.Library == null ? "File" : "LM Studio")
                    {
                        Bytes = projector.Allocated,
                        Parts = new[] { new StorageModelPart("projector", Path.GetFileName(projector.Path), projector.Allocated) },
                        SharedWith = weights.Select(w => w.Key.Stem).ToList(),
                    };
                    yield return new ShelfModel(model, new[] { projector }, new Verdict(StorageClass.Protected, "a projector that several models use"));
                }
            }
        }
    }

    private ShelfModel Model(string folder, string stem, List<ShelfFile> weights, List<ShelfFile> projectors)
    {
        var first = weights[0];
        var source = first.Library == null ? null : Path.GetRelativePath(first.Library, folder).Replace('\\', '/');
        var known = source?.Count(c => c == '/') == 1;
        var risk = new List<string>();
        if (!known)
        {
            risk.Add("it is in no model library that says where it came from");
        }
        else if (source!.StartsWith("imported-models/", StringComparison.OrdinalIgnoreCase))
        {
            risk.Add("it was imported into LM Studio by hand");
        }
        else if (weights.Any(f => !f.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)))
        {
            risk.Add("LM Studio uses GGUF files here, so it may belong to another program"); // the user can have it share a folder with others
        }

        if (_own.Contains(folder))
        {
            risk.Add("scripts, adapters or training files lie beside it");
        }

        if (weights.Any(f => f.Head?.Type == "adapter" || StorageRules.IsTraining(Path.GetFileName(f.Path))))
        {
            risk.Add("it is an adapter");
        }

        var files = weights.Concat(projectors).ToList();
        var parts = weights.Select(f => ShardPattern().Match(Path.GetFileNameWithoutExtension(f.Path))).Where(m => m.Success).Select(m => int.Parse(m.Groups["of"].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
        var expected = Math.Max(parts.DefaultIfEmpty(1).Max(), weights.Max(f => f.Head?.SplitCount ?? 0));
        var custom = risk.Count > 0;
        var head = weights.Select(f => f.Head).FirstOrDefault(h => h != null);
        var model = new StorageModel(known ? $"{source}/{stem}" : stem, first.Library == null ? "File" : "LM Studio")
        {
            Architecture = head?.Architecture,
            SizeLabel = head?.SizeLabel,
            Quantization = head?.Quantization ?? (QuantizationPattern().Match(stem) is { Success: true } q ? q.Value.ToUpperInvariant() : null),
            Bytes = files.Sum(f => f.Allocated),
            FreesBytes = files.Sum(f => StorageRules.Reclaimable(new SpaceFacts(f.Allocated, f.Stored.Links == 1, VerifiedKeep: true, Custom: custom))),
            IsComplete = weights.Count >= expected,
            SharedWith = files.Any(f => f.Stored.Links > 1) ? new[] { "another name of the same file (a hard link)" } : Array.Empty<string>(),
            CustomRisk = risk,
            Replacement = custom ? null : $"Hugging Face, {source}",
            Parts = weights.Select(f => new StorageModelPart("weights", Path.GetFileName(f.Path), f.Allocated))
                .Concat(projectors.Select(f => new StorageModelPart("projector", Path.GetFileName(f.Path), f.Allocated))).ToList(),
        };
        return new ShelfModel(model, files, custom
            ? new Verdict(StorageClass.Protected, MayBeOwn)
            : new Verdict(StorageClass.Redistributable, "LM Studio models; they can be downloaded again if they are still offered (not checked)"));
    }

    private static bool IsProjector(ShelfFile file) =>
        file.Head?.Type is "projector" or "mmproj" || file.Head?.Architecture == "clip" || Path.GetFileName(file.Path).Contains("mmproj", StringComparison.OrdinalIgnoreCase);

    /// <summary>The publisher\model folder a file of the library belongs to, or its own folder when it lies higher.</summary>
    private static string ModelFolder(string library, string path)
    {
        var parts = Path.GetRelativePath(library, path).Split('\\');
        return Path.Combine(library, Path.Combine(parts[..Math.Min(parts.Length - 1, 2)]));
    }

    [GeneratedRegex(@"^(?<stem>.+)-(?<no>\d{5})-of-(?<of>\d{5})\z")]
    private static partial Regex ShardPattern();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(I?Q[1-8](_[A-Z0-9]+)*|BF16|F16|F32|FP16|FP8)(?![A-Za-z0-9])", RegexOptions.IgnoreCase)]
    private static partial Regex QuantizationPattern();
}
