using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Winhance.Infrastructure.Features.Agent.Projects;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>Who uses an asset.</summary>
internal sealed class AssetUse
{
    public const int Shown = 5;

    public List<string> Files { get; } = new();

    public int Count { get; private set; }

    /// <summary>Gets or sets the path a Godot scene names next to the UID.</summary>
    public string? NamedPath { get; set; }

    public void By(string file)
    {
        if (Files.Count > 0 && Files[^1] == file)
        {
            return;
        }

        Count++;
        if (Files.Count < Shown)
        {
            Files.Add(file);
        }
    }
}

/// <summary>
/// Which assets a Unity or Godot project has and which ones its files use, by GUID (<c>.meta</c>), UID and path (agent
/// contract WF-46). Files are only read, as text; nothing of the project or its engine is run.
/// </summary>
internal sealed partial class AssetGraph
{
    /// <summary>Most files looked at in one project; past it the graph says that it is not complete.</summary>
    public const int MaxFiles = 400_000;

    private const int MaxText = 32 * 1024 * 1024;

    private static readonly HashSet<string> UnityTexts = new(
        new[]
        {
            ".unity", ".prefab", ".asset", ".mat", ".controller", ".overridecontroller", ".anim", ".playable", ".physicmaterial", ".physicsmaterial2d",
            ".lighting", ".rendertexture", ".spriteatlas", ".spriteatlasv2", ".shadergraph", ".shadersubgraph", ".vfx", ".mask", ".flare", ".guiskin",
            ".fontsettings", ".preset", ".asmdef", ".asmref", ".uxml", ".uss", ".tss", ".terrainlayer", ".mixer", ".signal", ".cubemap",
        },
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> GodotTexts = new(new[] { ".tscn", ".tres", ".gd", ".godot" }, StringComparer.OrdinalIgnoreCase);

    private readonly string _root;
    private readonly bool _unity;
    private readonly CancellationToken _cancel;
    private readonly Action<int>? _progress;
    private readonly HashSet<string> _visited = new(StringComparer.OrdinalIgnoreCase);
    private int _files;
    private int _binary;

    private AssetGraph(string root, bool unity, Action<int>? progress, CancellationToken cancel) => (_root, _unity, _progress, _cancel) = (root, unity, progress, cancel);

    /// <summary>Gets the assets of the project: GUID or UID to its path relative to the project.</summary>
    public Dictionary<string, string> Has { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the GUIDs or UIDs used.</summary>
    public SortedDictionary<string, AssetUse> Uses { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the paths used that are not there: a <c>res://</c> file, a local package, or what a link leads to.</summary>
    public SortedDictionary<string, AssetUse> LostPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets a Godot project's files by name; null where several have that name.</summary>
    public Dictionary<string, string?> ByName { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> Scenes { get; } = new();

    /// <summary>Gets the scenes that are only Git LFS pointers.</summary>
    public List<string> SceneStubs { get; } = new();

    public int Scripts { get; private set; }

    /// <summary>Gets what was not read, in words; empty when everything was.</summary>
    public List<string> Gaps { get; } = new();

    /// <summary>Reads a whole project.</summary>
    public static AssetGraph Read(string root, bool unity, Action<int>? progress, CancellationToken cancel)
    {
        var graph = new AssetGraph(root, unity, progress, cancel);
        if (unity)
        {
            graph.Walk(Path.Combine(root, "Assets"), use: true, null);
            graph.Walk(Path.Combine(root, "Packages"), use: true, null);
            graph.Walk(Path.Combine(root, "ProjectSettings"), use: true, null);
            graph.LocalPackages();
            var cache = Path.Combine(root, "Library", "PackageCache");
            if (Directory.Exists(cache))
            {
                graph.Walk(cache, use: false, null);
            }
            else
            {
                graph.Gaps.Add("The project's packages are not downloaded here, so an asset that is in none of the pinned projects may come from one.");
            }
        }
        else
        {
            graph.Walk(root, use: true, null);
        }

        if (graph._binary > 0)
        {
            graph.Gaps.Add($"{graph._binary} scenes or prefabs are saved in Unity's binary form, so what they use is not known.");
        }

        foreach (var id in graph.Uses.Keys.Where(graph.Has.ContainsKey).ToList())
        {
            graph.Uses.Remove(id);
        }

        return graph;
    }

    /// <summary>Which of the wanted GUIDs, UIDs or relative paths another project or a folder of shared assets has.</summary>
    /// <param name="gaps">Gets what could not be read there.</param>
    public static IReadOnlyDictionary<string, string> Look(string root, bool unity, IReadOnlyCollection<string> wanted, List<string> gaps, Action<int>? progress, CancellationToken cancel)
    {
        var graph = new AssetGraph(root, unity, progress, cancel);
        var left = wanted.ToHashSet(StringComparer.OrdinalIgnoreCase);
        graph.Walk(root, use: false, left);
        gaps.AddRange(graph.Gaps);
        var found = wanted.Where(graph.Has.ContainsKey).ToDictionary(w => w, w => Path.Combine(root, graph.Has[w]), StringComparer.OrdinalIgnoreCase);
        foreach (var path in wanted.Where(w => w.StartsWith("res://", StringComparison.Ordinal)))
        {
            if (SharedFile.FullPath(path["res://".Length..], root) is { } file && File.Exists(file))
            {
                found[path] = file;
            }
        }

        return found;
    }

    /// <param name="use">Whether what the files use is read too, or only which assets there are.</param>
    /// <param name="left">When given, the walk ends once all of these were found.</param>
    private void Walk(string folder, bool use, HashSet<string>? left)
    {
        var folders = new Stack<string>();
        folders.Push(folder);
        _visited.Add(folder);
        while (folders.TryPop(out var at) && _files < MaxFiles && left is not { Count: 0 })
        {
            _cancel.ThrowIfCancellationRequested();
            List<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(at).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToList();
            }
            catch (DirectoryNotFoundException) when (!Directory.Exists(_root))
            {
                throw new DriveNotFoundException("The project's drive was removed during the check.");
            }
            catch (DirectoryNotFoundException)
            {
                continue; // no such part in this project, or removed meanwhile
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Gaps.Add($"{Relative(at)} could not be read.");
                continue;
            }

            foreach (var item in items)
            {
                if (item is DirectoryInfo inside)
                {
                    if (!Skipped(inside, folder) && Resolved(inside) is { } real && _visited.Add(real))
                    {
                        folders.Push(inside.FullName);
                    }
                }
                else if (++_files <= MaxFiles)
                {
                    One((FileInfo)item, use, left);
                    if (_files % 500 == 0)
                    {
                        _cancel.ThrowIfCancellationRequested();
                        _progress?.Invoke(_files);
                    }
                }
            }
        }

        if (_files >= MaxFiles && Gaps.All(g => !g.StartsWith("Only the first", StringComparison.Ordinal)))
        {
            Gaps.Add($"Only the first {MaxFiles:N0} files of {Path.GetFileName(_root)} were read.");
        }
    }

    /// <summary>Folders the engines ignore or make themselves.</summary>
    private bool Skipped(DirectoryInfo folder, string top) =>
        folder.Name.StartsWith('.') || folder.Name.EndsWith('~') || folder.Name.Equals("node_modules", StringComparison.OrdinalIgnoreCase)
        || (_unity && top == _root && folder.Parent!.FullName == _root && folder.Name is "Library" or "Temp" or "Logs" or "obj")
        || (!_unity && File.Exists(Path.Combine(folder.FullName, ".gdignore")));

    /// <summary>The folder itself, or where a link leads; null when that is gone (which is noted).</summary>
    private string? Resolved(DirectoryInfo folder)
    {
        if (folder.LinkTarget is not { } target)
        {
            return folder.FullName;
        }

        // A link to another PC is not followed.
        if (!(target.StartsWith(@"\\", StringComparison.Ordinal) && !target.StartsWith(@"\\?\", StringComparison.Ordinal)) && folder.ResolveLinkTarget(returnFinalTarget: true) is { Exists: true } real)
        {
            return real.FullName;
        }

        Use(LostPaths, target, Relative(folder.FullName));
        return null;
    }

    private void One(FileInfo file, bool use, HashSet<string>? left)
    {
        var name = Relative(file.FullName);
        if (_unity)
        {
            if (file.Extension.Equals(".meta", StringComparison.OrdinalIgnoreCase))
            {
                if (Text(file, 4096) is { } meta && UnityGuid().Match(meta) is { Success: true } m)
                {
                    Add(m.Groups[1].Value, name[..^".meta".Length], left);
                }
            }
            else if (use && file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase))
            {
                Scripts++;
            }
            else if (use && UnityTexts.Contains(file.Extension))
            {
                UnityUses(file, name);
            }

            return;
        }

        if (use && !ByName.TryAdd(file.Name, name))
        {
            ByName[file.Name] = null;
        }

        // Godot: an asset's UID is in the file beside it (.import, .uid) or in its own first line.
        if (file.Extension is ".import" or ".uid")
        {
            if (Text(file, 16 * 1024) is { } beside && Uid().Match(beside) is { Success: true } m)
            {
                Add(m.Value, name[..^file.Extension.Length], left);
            }
        }
        else if (GodotTexts.Contains(file.Extension) && Text(file, use ? MaxText : 4096) is { } text)
        {
            if (GodotHeader().Match(text) is { Success: true } header)
            {
                Add(header.Groups[1].Value, name, left);
            }

            if (use)
            {
                GodotUses(text, name);
            }
        }
    }

    private void UnityUses(FileInfo file, string name)
    {
        var text = Text(file, MaxText);
        if (file.Extension.Equals(".unity", StringComparison.OrdinalIgnoreCase))
        {
            (text?.StartsWith("version https://git-lfs", StringComparison.Ordinal) == true ? SceneStubs : Scenes).Add(name);
        }

        if (text == null)
        {
            _binary += file.Extension.ToLowerInvariant() is ".unity" or ".prefab" ? 1 : 0;
            return;
        }

        foreach (Match m in UnityGuid().Matches(text))
        {
            if (!BuiltIn().IsMatch(m.Groups[1].Value))
            {
                Use(Uses, m.Groups[1].Value, name);
            }
        }
    }

    private void GodotUses(string text, string name)
    {
        var paired = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in ExternalResource().Matches(text))
        {
            var (uid, path) = (Uid().Match(m.Value), ResourcePath().Match(m.Value));
            if (path.Success)
            {
                paired.Add(path.Value);
                paired.Add(uid.Value);
                if (!Exists(path.Value))
                {
                    var use = Use(uid.Success ? Uses : LostPaths, uid.Success ? uid.Value : path.Value, name);
                    use.NamedPath = path.Value;
                }
            }
        }

        // The main scene, autoloads, exported fields and preload("uid://...") name a file by its UID alone.
        foreach (Match m in Uid().Matches(text))
        {
            if (!paired.Contains(m.Value))
            {
                Use(Uses, m.Value, name);
            }
        }

        foreach (Match m in ResourcePath().Matches(text))
        {
            // A path put together in code (res://levels/%s.tscn) says nothing about one file.
            if (!paired.Contains(m.Value) && Path.HasExtension(m.Value) && m.Value.AsSpan().IndexOfAny("%{*") < 0 && !Exists(m.Value))
            {
                Use(LostPaths, m.Value, name);
            }
        }
    }

    /// <summary>A path to another PC (<c>res:////server/share</c>) is not looked for: Windows would log on there.</summary>
    private bool Exists(string resource) =>
        SharedFile.FullPath(resource["res://".Length..], _root) is { } path && (File.Exists(path) || Directory.Exists(path));

    /// <summary>Unity packages the manifest takes from a folder (<c>file:../Shared/Package</c>): read like the project's own.</summary>
    private void LocalPackages()
    {
        var file = new FileInfo(Path.Combine(_root, "Packages", "manifest.json"));
        if (!file.Exists || Text(file, MaxText) is not { } text)
        {
            return;
        }

        try
        {
            using var manifest = JsonDocument.Parse(text);
            if (manifest.RootElement.ValueKind != JsonValueKind.Object || !manifest.RootElement.TryGetProperty("dependencies", out var all) || all.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            foreach (var package in all.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.StartsWith("file:", StringComparison.Ordinal)))
            {
                if (SharedFile.FullPath(package.Value.GetString()!["file:".Length..], file.DirectoryName!) is not { } folder)
                {
                    Gaps.Add($"The package {OutsideText.Name(package.Name)} is not on this PC, so it was not looked at.");
                    continue;
                }

                if (Directory.Exists(folder))
                {
                    Walk(folder, use: false, null);
                }
                else if (!File.Exists(folder))
                {
                    Use(LostPaths, folder, Path.Combine("Packages", "manifest.json"));
                }
            }
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or IOException)
        {
            Gaps.Add(@"Packages\manifest.json could not be read.");
        }
    }

    private void Add(string id, string name, HashSet<string>? left)
    {
        Has.TryAdd(id, name);
        left?.Remove(id);
    }

    private static AssetUse Use(SortedDictionary<string, AssetUse> uses, string id, string file)
    {
        if (!uses.TryGetValue(id, out var use))
        {
            uses[id] = use = new AssetUse();
        }

        use.By(file);
        return use;
    }

    private string Relative(string path) => Path.GetRelativePath(_root, path);

    /// <summary>The start of a file as text; null when it cannot be read, is longer than a text would be, or is not text.</summary>
    private string? Text(FileInfo file, int max)
    {
        try
        {
            if (max == MaxText && file.Length > max)
            {
                Gaps.Add($"{Relative(file.FullName)} is too large to be read.");
                return null;
            }

            using var reader = new StreamReader(ReadPace.Open(file.FullName, FileShare.ReadWrite | FileShare.Delete, 1), Encoding.UTF8, true, 4096);
            var start = new char[(int)Math.Min(4096, Math.Min(max, file.Length + 1))];
            var count = reader.ReadBlock(start);
            var head = new string(start, 0, count);
            return head.Contains('\0', StringComparison.Ordinal) ? null : max <= 4096 || count < start.Length ? head : head + reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!Directory.Exists(_root))
            {
                throw new DriveNotFoundException("The project's drive was removed during the check.");
            }

            Gaps.Add($"{Relative(file.FullName)} could not be read.");
            return null;
        }
    }

    [GeneratedRegex("\\bguid\\W{1,10}([0-9a-f]{32})\\b", RegexOptions.IgnoreCase)]
    private static partial Regex UnityGuid();

    /// <summary>What Unity has inside the editor, and the empty GUID.</summary>
    [GeneratedRegex("^0{16}[0-9a-f]0{15}$", RegexOptions.IgnoreCase)]
    private static partial Regex BuiltIn();

    [GeneratedRegex("uid://[a-z0-9]+")]
    private static partial Regex Uid();

    [GeneratedRegex("^\\s*\\[gd_(?:scene|resource)[^\\]]*\\buid=\"(uid://[a-z0-9]+)\"")]
    private static partial Regex GodotHeader();

    [GeneratedRegex("^\\[ext_resource [^\\r\\n]*", RegexOptions.Multiline)]
    private static partial Regex ExternalResource();

    [GeneratedRegex("res://[^\"'\\r\\n:]+")]
    private static partial Regex ResourcePath();
}
