using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>
/// Folders and files that engines and build tools write themselves. They are counted and never compared or called safe
/// to remove. A folder only counts as one beside the project file of its tool.
/// </summary>
internal static class ToolFolders
{
    private static readonly string[] Net = { "*.csproj", "*.vcxproj", "*.fsproj", "*.vbproj", "ProjectSettings" };
    private static readonly string[] Unity = { "ProjectSettings" };
    private static readonly string[] Unreal = { "*.uproject", "*.uplugin" };
    private static readonly string[] Godot = { "project.godot" };

    private static readonly Dictionary<string, string[]> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Library"] = Unity, ["Temp"] = Unity, ["Logs"] = Unity, ["UserSettings"] = Unity,
        [".godot"] = Godot, [".import"] = Godot,
        ["Intermediate"] = Unreal, ["DerivedDataCache"] = Unreal, ["Binaries"] = Unreal,
        ["bin"] = Net, ["obj"] = Net,
        ["node_modules"] = new[] { "package.json" },
        ["target"] = new[] { "Cargo.toml" },
        [".gradle"] = new[] { "build.gradle", "build.gradle.kts", "gradlew" },
        ["__pycache__"] = Array.Empty<string>(), [".pytest_cache"] = Array.Empty<string>(), [".mypy_cache"] = Array.Empty<string>(),
        [".venv"] = Array.Empty<string>(), [".vs"] = Array.Empty<string>(),
    };

    private static readonly string[] ToolFiles = { ".suo", ".user", ".userprefs", ".pyc", ".log", ".tmp", ".pidb" };

    // Files someone made with an authoring program, or a trained model: kept in view even inside a tool's folder.
    private static readonly HashSet<string> Originals = Set("psd psb xcf kra clip ai afdesign afphoto aseprite blend max ma mb ztl zpr spp sbs c4d hip flp als rpp aep prproj safetensors ckpt gguf pth onnx");

    private static readonly HashSet<string> Assets = Set("png jpg jpeg tga exr hdr tif tiff bmp gif webp svg dds fbx obj gltf glb usd usdz dae abc wav mp3 ogg flac aif aiff mp4 mov webm ttf otf " +
        "prefab unity asset mat anim controller shader shadergraph tscn scn tres res gd gdshader uasset umap");

    /// <param name="beside">The names of everything in the same folder.</param>
    public static bool IsToolFolder(string name, IReadOnlyCollection<string> beside) =>
        Known.TryGetValue(name, out var marks) && (marks.Length == 0 || marks.Any(m => m[0] == '*'
            ? beside.Any(b => b.EndsWith(m[1..], StringComparison.OrdinalIgnoreCase))
            : beside.Contains(m, StringComparer.OrdinalIgnoreCase)));

    /// <summary>Whether an ignored file is one a tool writes again: logs, caches, and the solution Unity makes for itself.</summary>
    public static bool IsToolFile(string name, IReadOnlyCollection<string> beside)
    {
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return ToolFiles.Contains(extension) || name is "Thumbs.db" or "desktop.ini" or ".DS_Store"
            || (extension is ".csproj" or ".sln" or ".slnx" && beside.Contains("ProjectSettings", StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Whether a file is something made by hand that no tool writes by itself.</summary>
    public static bool IsOriginal(string name) => Originals.Contains(Path.GetExtension(name).TrimStart('.'));

    /// <summary>Whether a file is art, sound, a scene or another asset.</summary>
    public static bool IsAsset(string name) => IsOriginal(name) || Assets.Contains(Path.GetExtension(name).TrimStart('.'));

    private static HashSet<string> Set(string names) => names.Split(' ').ToHashSet(StringComparer.OrdinalIgnoreCase);
}
