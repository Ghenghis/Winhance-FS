using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Toolchain;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>What decides whether removing a file gives its space back.</summary>
/// <param name="SingleLink">Whether it has one name; removing one of several frees nothing.</param>
/// <param name="VerifiedKeep">Whether a copy with the same content is kept.</param>
/// <param name="Custom">Whether it is, or may be, the user's own work.</param>
/// <param name="Referenced">Whether something else that is kept relies on it.</param>
internal readonly record struct SpaceFacts(long Allocated, bool SingleLink, bool VerifiedKeep, bool Custom = false, bool Referenced = false);

/// <summary>A file's class and why. Two judgements with the same class and text are summed up as one reason.</summary>
internal readonly record struct Verdict(StorageClass Class, string Reason)
{
    /// <summary>Gets a value indicating whether it only works where it is (part of a program), so it cannot be moved.</summary>
    public bool Stays { get; init; }

    /// <summary>Gets a value indicating whether it is only in the cloud: copying it would fetch it.</summary>
    public bool OnlineOnly { get; init; }

    /// <summary>Gets a value indicating whether its path is not shown as an example.</summary>
    public bool Private { get; init; }
}

/// <summary>What names and places say about a file. No content is read here.</summary>
internal static partial class StorageRules
{
    public const string NoOtherCopy = "no verified copy elsewhere";
    public const string PartOfProject = "part of a project; no verified copy elsewhere";
    public const string NotFromTool = "in a folder that a tool makes again, but not known to come from that tool";

    private static readonly HashSet<string> Databases = Names(
        ".db .db3 .sqlite .sqlite3 .mdb .accdb .mdf .ldf .ndf .duckdb .realm .sdf .fdb .db-wal .db-shm .db-journal .sqlite-wal .sqlite-shm .sqlite-journal .sqlite3-wal .sqlite3-shm");

    private static readonly HashSet<string> Scripts = Names(".py .ps1 .psm1 .bat .cmd .sh .bash .sql .ipynb .rb .pl .lua .vbs .r .jl");

    private static readonly HashSet<string> Keys = Names(".pem .key .pfx .p12 .ppk .kdbx .jks .keystore");

    private static readonly HashSet<string> Documents = Names(
        ".psd .psb .ai .xcf .kra .clip .blend .max .ma .mb .ztl .zpr .spp .sbs .c4d .hip .hipnc .skp .aep .prproj .drp .als .flp .afdesign .afphoto .afpub .cdr .docx .doc .xlsx .xls .pptx .ppt .odt .ods .odp .one .pst .rtf");

    private static readonly HashSet<string> ModelFiles = Names(".gguf .ggml .safetensors .ckpt .pt .pth .onnx .tflite .mlmodel");

    private static readonly HashSet<string> Media = Names(
        ".png .jpg .jpeg .tif .tiff .tga .exr .hdr .bmp .gif .webp .svg .wav .mp3 .flac .ogg .aif .aiff .mp4 .mov .mkv .avi .webm .fbx .obj .glb .gltf .stl .usd .usdz .zip .7z .rar .pdf .md");

    private static readonly HashSet<string> Installers = Names(".exe .msi .msix .msixbundle .appx .appxbundle .iso .img .cab .msu");

    private static readonly HashSet<string> Partials = Names(".part .partial .incomplete .crdownload .download .opdownload .aria2");

    private static readonly HashSet<string> TrainingNames = Names(
        "adapter_config.json adapter_model.safetensors adapter_model.bin training_args.bin trainer_state.json optimizer.pt optimizer.bin scheduler.pt rng_state.pth pytorch_lora_weights.safetensors");

    /// <summary>What removing the file gives back: all it takes, or nothing.</summary>
    public static long Reclaimable(SpaceFacts file) =>
        file is { SingleLink: true, VerifiedKeep: true, Custom: false, Referenced: false } ? file.Allocated : 0;

    public static bool IsDatabase(string name) => Databases.Contains(Path.GetExtension(name));

    public static bool IsScript(string name) => Scripts.Contains(Path.GetExtension(name));

    public static bool IsTraining(string name) =>
        TrainingNames.Contains(name) || (IsModel(name) && LoraPattern().IsMatch(name));

    public static bool IsModel(string name) => ModelFiles.Contains(Path.GetExtension(name));

    public static bool IsInstaller(string name) => Installers.Contains(Path.GetExtension(name));

    /// <summary>A name that programs give a download while it runs. What an interrupted copy of Winhance left is none.</summary>
    public static bool IsPartial(string name) =>
        !CopyManifests.IsPart(name)
        && (Partials.Contains(Path.GetExtension(name)) || name.StartsWith("downloading_", StringComparison.OrdinalIgnoreCase)
            || (name.StartsWith("sha256-", StringComparison.Ordinal) && name.Contains("-partial", StringComparison.Ordinal)));

    /// <summary>Whether a file in a folder that a tool fills by itself was probably not made by the tool. What the asset list
    /// (WF-45) calls a model, texture, sound or animation counts: engines keep theirs in forms of their own.</summary>
    /// <param name="packages">The folder holds other people's packages, where scripts and pictures are normal.</param>
    public static bool LooksHandmade(string name, bool packages)
    {
        var extension = Path.GetExtension(name);
        return Documents.Contains(extension) || Databases.Contains(extension) || Keys.Contains(extension) || IsModel(name) || TrainingNames.Contains(name)
            || (!packages && (Scripts.Contains(extension) || Media.Contains(extension) || AssetCatalog.KindOf(extension.ToLowerInvariant()) != null));
    }

    /// <summary>Files protected for what they are, wherever they lie; null for any other.</summary>
    public static Verdict? ProtectedKind(string name)
    {
        if (IsDatabase(name))
        {
            return new Verdict(StorageClass.Protected, "a database");
        }

        if (IsScript(name))
        {
            return new Verdict(StorageClass.Protected, "a script");
        }

        if (IsTraining(name))
        {
            return new Verdict(StorageClass.Protected, "an adapter or training file");
        }

        if (Keys.Contains(Path.GetExtension(name)) || name.StartsWith(".env", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase) || name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("credentials", StringComparison.OrdinalIgnoreCase))
        {
            return new Verdict(StorageClass.Protected, "a key or password file") { Private = true };
        }

        return null;
    }

    [GeneratedRegex("(?<![A-Za-z])lora(?![A-Za-z])", RegexOptions.IgnoreCase)]
    private static partial Regex LoraPattern();

    private static HashSet<string> Names(string list) => list.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
}
