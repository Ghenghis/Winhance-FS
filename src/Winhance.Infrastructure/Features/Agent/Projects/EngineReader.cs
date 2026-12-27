using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <param name="Engine">"Unity", "Godot" or "Unreal".</param>
/// <param name="Name">The game's name as the build says it.</param>
/// <param name="Folders">The folders beside its program that belong to it, by name.</param>
internal sealed record PlayerBuild(string Engine, string Name, IReadOnlyList<string> Folders);

/// <summary>
/// Recognises Unity, Godot and Unreal projects by their own project files, and exported games by what an export leaves
/// (agent contract WF-19). Reads small text files only; nothing of a project is loaded or run.
/// </summary>
internal static partial class EngineReader
{
    private const int MostUidFiles = 50_000;

    /// <summary>The project whose project file lies in this folder; null when there is none or it belongs to an export. A file
    /// that makes no sense is told as a missing link of its project.</summary>
    /// <param name="folder">The project's folder.</param>
    /// <param name="names">The names of everything in it.</param>
    public static EngineProject? Read(string folder, IReadOnlyCollection<string> names, CancellationToken cancellationToken)
    {
        if (names.Contains("project.godot", StringComparer.OrdinalIgnoreCase))
        {
            return Guard("Godot", Path.GetFileName(folder), "project.godot", () => Godot(folder, cancellationToken));
        }

        if (names.Contains("ProjectSettings", StringComparer.OrdinalIgnoreCase)
            && (names.Contains("Assets", StringComparer.OrdinalIgnoreCase) || File.Exists(Path.Combine(folder, "ProjectSettings", "ProjectVersion.txt"))))
        {
            return Guard("Unity", Path.GetFileName(folder), "ProjectSettings", () => Unity(folder));
        }

        return names.Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault(n => n.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)) is { } file && !IsCooked(folder)
            ? Guard("Unreal", Path.GetFileNameWithoutExtension(file), file, () => Unreal(folder, file))
            : null;

        static EngineProject Guard(string engine, string name, string file, Func<EngineProject> read)
        {
            try
            {
                return read();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Anyone can write anything into these files; one of them must not end the reading of all others.
                return new EngineProject(engine, string.Empty, name) { MissingLinks = new[] { new MissingLink("project file", file + " (it could not be understood)") } };
            }
        }
    }

    /// <summary>The exported or installed game in this folder; null when it is none. An export is never source.</summary>
    public static PlayerBuild? ReadBuild(string folder, IReadOnlyCollection<string> names)
    {
        if (names.Contains("project.godot", StringComparer.OrdinalIgnoreCase) || (names.Contains("Assets", StringComparer.OrdinalIgnoreCase) && names.Contains("ProjectSettings", StringComparer.OrdinalIgnoreCase)))
        {
            return null;
        }

        string? unity = null;
        var folders = new List<string> { "MonoBleedingEdge" };
        foreach (var data in names.Where(n => n.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)))
        {
            var inside = Path.Combine(folder, data);
            var about = SharedFile.Text(Path.Combine(inside, "app.info"), 4096)?.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (about?.Count > 0 || File.Exists(Path.Combine(inside, "globalgamemanagers")) || File.Exists(Path.Combine(inside, "data.unity3d")))
            {
                unity ??= about?.Count > 1 ? about[1] : data[..^"_Data".Length];
                folders.Add(data);
            }
        }

        if (unity != null)
        {
            return new PlayerBuild("Unity", unity, folders);
        }

        foreach (var pack in names.Where(n => n.EndsWith(".pck", StringComparison.OrdinalIgnoreCase)))
        {
            if (HasGodotMark(Path.Combine(folder, pack), fromEnd: false))
            {
                return new PlayerBuild("Godot", Path.GetFileNameWithoutExtension(pack), Array.Empty<string>());
            }
        }

        // Unreal stages a list of its files beside Engine and the game's own folder.
        if (names.Contains("Engine", StringComparer.OrdinalIgnoreCase)
            && names.FirstOrDefault(n => !n.Equals("Engine", StringComparison.OrdinalIgnoreCase) && Directory.Exists(Path.Combine(folder, n, "Content", "Paks"))) is { } game)
        {
            return new PlayerBuild("Unreal", game, new[] { "Engine", game });
        }

        if (names.Any(n => n.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase)) && IsCooked(folder))
        {
            return new PlayerBuild("Unreal", Path.GetFileNameWithoutExtension(names.First(n => n.EndsWith(".uproject", StringComparison.OrdinalIgnoreCase))), new[] { "Content" });
        }

        // Godot can put its data at the end of the program itself. Only a few large programs are looked at.
        var programs = names.Where(n => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        return programs.Count is > 0 and <= 4 && programs.FirstOrDefault(p => HasGodotMark(Path.Combine(folder, p), fromEnd: true)) is { } program
            ? new PlayerBuild("Godot", Path.GetFileNameWithoutExtension(program), Array.Empty<string>())
            : null;
    }

    private static EngineProject Unity(string folder)
    {
        var settings = Path.Combine(folder, "ProjectSettings");
        var main = SharedFile.Text(Path.Combine(settings, "ProjectSettings.asset")) ?? string.Empty;
        var scenes = new List<string>();
        var guids = new Dictionary<string, string>(StringComparer.Ordinal);
        var enabled = false;
        foreach (var line in Lines(Path.Combine(settings, "EditorBuildSettings.asset")))
        {
            enabled = line.StartsWith("- enabled:", StringComparison.Ordinal) ? line.EndsWith('1') : enabled;
            if (enabled && line.StartsWith("path:", StringComparison.Ordinal))
            {
                scenes.Add(line["path:".Length..].Trim().Trim('"', '\''));
            }
            else if (enabled && line.StartsWith("guid:", StringComparison.Ordinal) && scenes.Count > 0)
            {
                guids[scenes[^1]] = line["guid:".Length..].Trim();
            }
        }

        var missing = new List<MissingLink>();
        foreach (var scene in scenes)
        {
            Check(missing, "scene of the build", folder, scene);
        }

        // Unity finds a scene that was moved by its GUID, whatever path the build still has for it.
        if (missing.Count > 0)
        {
            var here = ExactPath.Files(Path.Combine(folder, "Assets"), "*.unity.meta").Select(f => After(Start(f.FullName), "guid:")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
            missing.RemoveAll(m => guids.TryGetValue(m.Target, out var guid) && here.Contains(guid));
        }

        var roots = new List<string> { "Assets" };
        if (Json(Path.Combine(folder, "Packages", "manifest.json"))?.TryGetProperty("dependencies", out var packages) == true && packages.ValueKind == JsonValueKind.Object)
        {
            foreach (var package in packages.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String && p.Value.GetString()!.StartsWith("file:", StringComparison.Ordinal)))
            {
                Check(missing, "package " + package.Name, Path.Combine(folder, "Packages"), package.Value.GetString()!["file:".Length..]);
            }
        }

        roots.AddRange(Names(Path.Combine(folder, "Packages"), folders: true).Select(p => "Packages/" + p));
        if (!Directory.Exists(Path.Combine(folder, "Assets")))
        {
            missing.Add(new MissingLink("asset folder", "Assets"));
        }

        var guid = After(main, "productGUID:");
        return new EngineProject("Unity", string.Empty, After(main, "productName:") is { Length: > 0 } name ? name : Path.GetFileName(folder))
        {
            Version = After(SharedFile.Text(Path.Combine(settings, "ProjectVersion.txt")) ?? string.Empty, "m_EditorVersion:"),
            ProjectGuid = guid?.Any(c => char.IsLetterOrDigit(c) && c != '0') == true ? guid : null,
            MainScene = scenes.FirstOrDefault(),
            Scenes = scenes,
            AssetRoots = roots,
            ExportPresets = Names(Path.Combine(folder, "Assets", "Settings", "Build Profiles"), folders: false).Where(n => n.EndsWith(".asset", StringComparison.OrdinalIgnoreCase)).Select(n => n[..^".asset".Length]).ToList(),
            MissingLinks = missing,
        };
    }

    private static EngineProject Godot(string folder, CancellationToken cancellationToken)
    {
        var sections = Ini(Path.Combine(folder, "project.godot"));
        var application = sections.GetValueOrDefault("application") ?? new();
        var links = new List<(string What, string Target)>();
        var scene = Text(application, "run/main_scene");
        links.Add(("main scene", scene));
        links.Add(("icon", Text(application, "config/icon")));
        links.AddRange((sections.GetValueOrDefault("autoload") ?? new()).Select(a => ("autoload " + a.Key, Unquote(a.Value).TrimStart('*'))));
        links.AddRange(Strings((sections.GetValueOrDefault("editor_plugins") ?? new()).GetValueOrDefault("enabled") ?? string.Empty)
            .Select(p => ("plugin", p.StartsWith("res://", StringComparison.Ordinal) ? p : $"res://addons/{p}/plugin.cfg")));

        // Godot 4 may name a file by its UID, which is written in the file itself or in one beside it.
        var wanted = links.Select(l => l.Target).Where(t => t.StartsWith("uid://", StringComparison.Ordinal)).ToHashSet(StringComparer.Ordinal);
        var (uids, all) = wanted.Count == 0 ? (new Dictionary<string, string>(), true) : Uids(folder, wanted, cancellationToken);
        var missing = new List<MissingLink>();
        foreach (var (what, target) in links.Where(l => l.Target.Length > 0))
        {
            var place = target.StartsWith("uid://", StringComparison.Ordinal) ? uids.GetValueOrDefault(target) : target;
            if (place == null)
            {
                missing.Add(new MissingLink(what, all ? target : target + " (not every file was looked at)"));
            }
            else if (place.StartsWith("res://", StringComparison.Ordinal))
            {
                Check(missing, what, folder, place["res://".Length..], target);
            }
        }

        var presets = Ini(Path.Combine(folder, "export_presets.cfg")).Where(s => PresetPattern().IsMatch(s.Key)).Select(s => Text(s.Value, "platform") is { Length: > 0 } platform && platform != Text(s.Value, "name")
            ? $"{Text(s.Value, "name")} ({platform})" : Text(s.Value, "name")).Where(n => n.Length > 0).ToList();
        var name = Text(application, "config/name");
        return new EngineProject("Godot", string.Empty, name.Length > 0 ? name : Path.GetFileName(folder))
        {
            Version = Strings(application.GetValueOrDefault("config/features") ?? string.Empty).FirstOrDefault(f => f.Length > 0 && char.IsDigit(f[0]))
                ?? (sections.GetValueOrDefault(string.Empty)?.GetValueOrDefault("config_version") switch { "3" or "4" => "3", "5" => "4", _ => null }),
            MainScene = scene.Length == 0 ? null : uids.GetValueOrDefault(scene) ?? scene,
            Scenes = scene.Length == 0 ? Array.Empty<string>() : new[] { uids.GetValueOrDefault(scene) ?? scene },
            AssetRoots = new[] { "res://" },
            ExportPresets = presets,
            MissingLinks = missing,
        };
    }

    private static EngineProject Unreal(string folder, string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var missing = new List<MissingLink>();
        var project = Json(Path.Combine(folder, file));
        if (project == null)
        {
            missing.Add(new MissingLink("project file", file + " (it could not be read)"));
        }

        foreach (var module in Items(project, "Modules"))
        {
            if (module.ValueKind == JsonValueKind.Object && module.TryGetProperty("Name", out var n) && n.ValueKind == JsonValueKind.String)
            {
                Check(missing, "module " + n.GetString(), folder, $"Source/{n.GetString()}/{n.GetString()}.Build.cs");
            }
            else
            {
                missing.Add(new MissingLink("module", "(one without a name)"));
            }
        }

        foreach (var other in Items(project, "AdditionalPluginDirectories").Concat(Items(project, "AdditionalRootDirectories")).Where(d => d.ValueKind == JsonValueKind.String).Select(d => d.GetString()!))
        {
            Check(missing, "folder of plugins or assets", folder, other);
        }

        var maps = new List<string>();
        foreach (var (key, value) in Ini(Path.Combine(folder, "Config", "DefaultEngine.ini")).SelectMany(s => s.Value))
        {
            if (key is "GameDefaultMap" or "EditorStartupMap" or "ServerDefaultMap" && value.StartsWith("/Game/", StringComparison.OrdinalIgnoreCase))
            {
                // "/Game/Maps/Main.Main" is Content/Maps/Main.umap.
                var map = value.Split('.')[0];
                if (key == "GameDefaultMap")
                {
                    maps.Insert(0, map);
                }
                else if (!maps.Contains(map))
                {
                    maps.Add(map);
                }

                Check(missing, key == "GameDefaultMap" ? "main scene" : key, folder, "Content" + map["/Game".Length..] + ".umap", map);
            }
        }

        var guid = Ini(Path.Combine(folder, "Config", "DefaultGame.ini")).SelectMany(s => s.Value).FirstOrDefault(v => v.Key == "ProjectID").Value;
        var plugins = Names(Path.Combine(folder, "Plugins"), folders: true).Where(p => Directory.Exists(Path.Combine(folder, "Plugins", p, "Content"))).Select(p => $"Plugins/{p}/Content");
        return new EngineProject("Unreal", string.Empty, name)
        {
            Version = project?.TryGetProperty("EngineAssociation", out var engine) == true && engine.ValueKind == JsonValueKind.String && engine.GetString() is { Length: > 0 } version
                ? version.StartsWith('{') ? "built from source" : version : null,
            ProjectGuid = guid?.Any(c => char.IsLetterOrDigit(c) && c != '0') == true ? guid : null,
            MainScene = maps.FirstOrDefault(),
            Scenes = maps.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            AssetRoots = new[] { "Content" }.Concat(plugins).ToList(),
            ExportPresets = Items(project, "TargetPlatforms").Where(p => p.ValueKind == JsonValueKind.String).Select(p => p.GetString()!).ToList(),
            MissingLinks = missing,
        };
    }

    /// <summary>Whether a folder with a project file is what Unreal packaged, not what is edited.</summary>
    private static bool IsCooked(string folder) =>
        File.Exists(Path.Combine(folder, "AssetRegistry.bin")) || Directory.Exists(Path.Combine(folder, "Content", "Paks"))
        || (Path.GetDirectoryName(folder) is { } parent && Names(parent, folders: false).Any(n => n.StartsWith("Manifest_", StringComparison.OrdinalIgnoreCase) && n.Contains("Files_", StringComparison.OrdinalIgnoreCase) && n.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Where the files with these UIDs are. All is false when there are too many files to look at.</summary>
    private static (Dictionary<string, string> Found, bool All) Uids(string folder, IReadOnlySet<string> wanted, CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        var files = 0;
        foreach (var file in ExactPath.Files(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var extension = file.Extension.ToLowerInvariant();
            if (extension is not (".tscn" or ".tres" or ".uid" or ".import"))
            {
                continue;
            }

            if (++files > MostUidFiles)
            {
                return (found, false);
            }

            if (UidPattern().Match(Start(file.FullName)) is { Success: true } match && wanted.Contains(match.Value))
            {
                var path = Path.GetRelativePath(folder, extension is ".uid" or ".import" ? Path.ChangeExtension(file.FullName, null) : file.FullName);
                found.TryAdd(match.Value, "res://" + path.Replace('\\', '/'));
            }
        }

        return (found, true);
    }

    /// <summary>The first 2 KB of a text file: a scene names its UID in its first line, an import file near its start.</summary>
    private static string Start(string file)
    {
        try
        {
            using var stream = SharedFile.Open(file);
            var bytes = new byte[2048];
            return Encoding.UTF8.GetString(bytes, 0, stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    private static bool HasGodotMark(string file, bool fromEnd)
    {
        try
        {
            using var stream = SharedFile.Open(file);
            if (stream.Length < (fromEnd ? 4 << 20 : 4))
            {
                return false;
            }

            stream.Seek(fromEnd ? -4 : 0, fromEnd ? SeekOrigin.End : SeekOrigin.Begin);
            Span<byte> mark = stackalloc byte[4];
            stream.ReadExactly(mark);
            return mark.SequenceEqual("GDPC"u8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The single-line values of an INI-like file by section; keys before the first section are under "".</summary>
    private static Dictionary<string, Dictionary<string, string>> Ini(string file)
    {
        var sections = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var section = sections[string.Empty] = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in Lines(file).Where(l => l.Length > 0 && l[0] is not (';' or '#')))
        {
            if (line[0] == '[' && line[^1] == ']')
            {
                section = sections.TryGetValue(line[1..^1], out var known) ? known : sections[line[1..^1]] = new Dictionary<string, string>(StringComparer.Ordinal);
            }
            else if (line.IndexOf('=') is > 0 and var equals)
            {
                section[line[..equals].Trim()] = line[(equals + 1)..].Trim();
            }
        }

        return sections;
    }

    private static string Text(Dictionary<string, string> section, string key) => Unquote(section.GetValueOrDefault(key) ?? string.Empty);

    private static string Unquote(string value) => value.Length > 1 && value[0] == '"' && value[^1] == '"' ? value[1..^1].Replace("\\\"", "\"").Replace(@"\\", @"\") : value;

    private static IEnumerable<string> Strings(string value) => StringPattern().Matches(value).Select(m => m.Groups[1].Value);

    private static string? After(string text, string key) => text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(key, StringComparison.Ordinal))?[key.Length..].Trim();

    private static IEnumerable<string> Lines(string file) => SharedFile.Text(file)?.Split('\n').Select(l => l.Trim()) ?? Array.Empty<string>();

    private static IEnumerable<string> Names(string folder, bool folders)
    {
        try
        {
            return !Directory.Exists(folder) ? Array.Empty<string>()
                : (folders ? Directory.GetDirectories(folder) : Directory.GetFiles(folder)).Select(p => Path.GetFileName(p)).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Lists a path the project names when nothing is there. A network path is listed as not checked.</summary>
    private static void Check(List<MissingLink> missing, string what, string folder, string relative, string? shown = null)
    {
        if (SharedFile.FullPath(relative, folder) is not { } full)
        {
            missing.Add(new MissingLink(what, (shown ?? relative) + " (not on this PC, so not checked)"));
        }
        else if (!File.Exists(full) && !Directory.Exists(full))
        {
            missing.Add(new MissingLink(what, shown ?? relative));
        }
    }

    private static IEnumerable<JsonElement> Items(JsonElement? json, string name) =>
        json is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : Enumerable.Empty<JsonElement>();

    private static JsonElement? Json(string file)
    {
        try
        {
            return SharedFile.Text(file) is { } text && JsonDocument.Parse(text, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }).RootElement is { ValueKind: JsonValueKind.Object } root ? root : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex(@"^preset\.\d+$")]
    private static partial Regex PresetPattern();

    [GeneratedRegex("uid://[a-y0-9]+")]
    private static partial Regex UidPattern();

    [GeneratedRegex("\"([^\"]*)\"")]
    private static partial Regex StringPattern();
}
