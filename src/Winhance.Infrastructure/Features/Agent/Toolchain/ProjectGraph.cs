using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// Which file of a project uses which, read from the files themselves: names of classes, scenes and prefabs in code,
/// Unity's file ids, Godot's res:// paths, Unreal's /Game/ paths and plain file names. A name that is only mentioned
/// counts as a use: that keeps a file or repeats a test too often, never too rarely.
/// </summary>
/// <remarks>A name can belong to thousands of files (index.ts, __init__.py). A file that mentions it leads to the one list of
/// those files, which all that mention it share: a link for every pair would take gigabytes in a large project.</remarks>
internal sealed partial class ProjectGraph
{
    private const long MaxFile = 16L * 1024 * 1024;
    private const long MaxTotal = 600L * 1024 * 1024;
    private const string OutsideNames = "\"\r\n*?<>|";
    private static readonly char[] Before = "'=,;:[{( \t".ToCharArray();

    public static readonly IReadOnlySet<string> Models = Set(".fbx", ".obj", ".gltf", ".glb", ".blend", ".dae", ".max", ".ma", ".mb", ".stl", ".usd", ".usdz", ".3ds");
    public static readonly IReadOnlySet<string> Textures = Set(".png", ".jpg", ".jpeg", ".tga", ".psd", ".exr", ".hdr", ".dds", ".tif", ".tiff", ".bmp", ".webp", ".ktx", ".ktx2", ".svg");
    public static readonly IReadOnlySet<string> Sounds = Set(".wav", ".ogg", ".mp3", ".flac", ".aif", ".aiff", ".mid", ".midi", ".m4a", ".opus");
    public static readonly IReadOnlySet<string> Animations = Set(".anim", ".bvh", ".abc", ".spine", ".skel");

    private static readonly IReadOnlySet<string> Code = Set(".cs", ".gd", ".cpp", ".h", ".hpp", ".inl", ".c", ".cc", ".js", ".ts", ".lua", ".py");
    private static readonly IReadOnlySet<string> Scenes = Set(".unity", ".prefab", ".tscn", ".umap");
    private static readonly IReadOnlySet<string> Data = Set(".asset", ".mat", ".controller", ".overridecontroller", ".playable", ".spriteatlas", ".anim", ".inputactions", ".physicmaterial", ".tres", ".godot", ".cfg", ".ini", ".json", ".mtl", ".gltf", ".xml", ".html", ".css", ".uasset", ".shader", ".gdshader");

    private readonly Dictionary<string, HashSet<string>> _uses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _usedBy = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _implementers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<List<string>>> _leads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _tests = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProjectFile> _files = new(StringComparer.OrdinalIgnoreCase);

    private ProjectGraph(ProjectListing listing)
    {
        Listing = listing;
        Problem = listing.Problem;
    }

    public ProjectListing Listing { get; }

    /// <summary>Gets why a use may be missing; null when everything was read.</summary>
    public string? Problem { get; private set; }

    /// <summary>Gets the code, scenes and data that decide how a game behaves (not how it looks). What was recorded of it, a
    /// replay or a measured run, decides nothing.</summary>
    public IEnumerable<ProjectFile> Behaviour => Listing.Files.Where(f => !f.Generated && Behaves(f.Relative)
        && !f.Name.EndsWith(ReplayLibrary.Extension, StringComparison.OrdinalIgnoreCase) && !f.Name.EndsWith(PerformanceLibrary.Extension, StringComparison.OrdinalIgnoreCase));

    /// <param name="code">Whether to find out which class uses which. Only gates and replays ask that; what uses a picture or
    /// a sound is known without.</param>
    public static ProjectGraph Read(ProjectListing listing, bool code, CancellationToken ct)
    {
        var graph = new ProjectGraph(listing);
        foreach (var file in listing.Files)
        {
            graph._files.TryAdd(file.Relative, file);
        }

        graph.Link(code, ct);
        return graph;
    }

    public ProjectFile? File(string relative) => _files.GetValueOrDefault(relative);

    /// <summary>The files that name a file by its path, its name with the ending, or its id. Users of a class are not listed.</summary>
    public IReadOnlyList<string> UsedBy(string file) => _usedBy.TryGetValue(file, out var users) ? users : Array.Empty<string>();

    /// <summary>The files a class, script path or Unreal test is written in; none when it is not found.</summary>
    public IReadOnlyList<string> Homes(string name)
    {
        var plain = name.StartsWith("res://", StringComparison.Ordinal) ? name[6..] : name;
        return _files.TryGetValue(plain, out var file) ? new[] { file.Relative }
            : _tests.TryGetValue(name, out var test) ? new[] { test }
            : _names.TryGetValue(plain.Split('.', '+', '/')[^1], out var homes) ? homes
            : Array.Empty<string>();
    }

    /// <summary>The files something depends on, however far away, without those that only change how it looks.</summary>
    public IReadOnlyCollection<string> DependsOn(IEnumerable<string> start)
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var followed = new HashSet<List<string>>();
        var next = new Stack<string>(start.Where(_files.ContainsKey));
        while (next.TryPop(out var file))
        {
            if (!Behaves(file) || !found.Add(_files[file].Relative))
            {
                continue;
            }

            foreach (var use in (_uses.GetValueOrDefault(file) ?? Enumerable.Empty<string>()).Concat((_leads.GetValueOrDefault(file) ?? Enumerable.Empty<List<string>>()).Where(followed.Add).SelectMany(l => l)))
            {
                next.Push(use);
            }
        }

        return found;
    }

    /// <summary>One name for the files a result depends on. It changes when a file joins them, though none of them changed.</summary>
    /// <param name="files">The files it was made from; null when it may depend on any.</param>
    /// <param name="results">The files the test runs wrote themselves.</param>
    public string Names(IReadOnlyCollection<string>? files, IEnumerable<string> results) => AgentFiles.Hash(string.Join('\n',
        (files == null ? Behaviour.Select(f => f.Relative).Except(results, StringComparer.OrdinalIgnoreCase) : files.Union(DependsOn(files), StringComparer.OrdinalIgnoreCase).Where(f => !ProjectFiles.IsGenerated(f)))
        .Select(f => f.ToLowerInvariant()).Order(StringComparer.Ordinal)));

    private static bool Behaves(string file)
    {
        var extension = Path.GetExtension(file).ToLowerInvariant();
        return !Textures.Contains(extension) && !Sounds.Contains(extension) && extension is not (".mat" or ".shader" or ".gdshader" or ".mtl")
            && (Code.Contains(extension) || Scenes.Contains(extension) || Data.Contains(extension) || Models.Contains(extension));
    }

    private void Link(bool withCode, CancellationToken ct)
    {
        var byId = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var resources = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var read = new List<ProjectFile>();
        long total = 0;
        foreach (var file in Listing.Files)
        {
            ct.ThrowIfCancellationRequested();
            var extension = file.Extension;
            if (file.Generated)
            {
                continue; // made from the project's own files: it can be used, but what it uses says nothing
            }

            if (extension == ".meta" && IdPattern().Match(Text(file) ?? string.Empty) is { Success: true } id)
            {
                byId[id.Groups[1].Value] = file.Relative[..^5];
            }

            if (file.Relative.IndexOf("/Resources/", StringComparison.OrdinalIgnoreCase) is var at and >= 0)
            {
                resources.TryAdd(Path.ChangeExtension(file.Relative[(at + 11)..], null), file.Relative);
            }

            if (Scenes.Contains(extension))
            {
                Name(Path.GetFileNameWithoutExtension(file.Name), file.Relative);
            }

            if (!Code.Contains(extension) && !Scenes.Contains(extension) && !Data.Contains(extension))
            {
                continue;
            }

            total += Math.Min(file.Size, MaxFile);
            if (file.Size > MaxFile && extension != ".uasset")
            {
                Problem ??= $"{file.Relative} is too large to be read for what it uses.";
                continue;
            }

            if (total > MaxTotal)
            {
                Problem ??= "The project is too large to read what every file uses.";
                break;
            }

            read.Add(file);
            if (withCode && Code.Contains(extension) && Text(file) is { } code)
            {
                if (extension != ".gd")
                {
                    Name(Path.GetFileNameWithoutExtension(file.Name), file.Relative); // a Godot script is used by its path or class_name
                }

                foreach (Match type in TypePattern().Matches(code))
                {
                    Name(type.Groups[1].Value, file.Relative);
                }

                foreach (Match test in UnrealTestPattern().Matches(code))
                {
                    _tests.TryAdd(test.Groups[1].Value, file.Relative);
                }
            }
        }

        foreach (var file in read)
        {
            ct.ThrowIfCancellationRequested();
            Uses(file, withCode, byId, resources);
        }
    }

    private void Uses(ProjectFile file, bool withCode, Dictionary<string, string> byId, Dictionary<string, string> resources)
    {
        if (Text(file) is not { } text)
        {
            Problem ??= $"{file.Relative} could not be read.";
            return;
        }

        var extension = file.Extension;
        if (extension is ".unity" or ".prefab" && text.Length > 0 && !text.StartsWith("%YAML", StringComparison.Ordinal))
        {
            Problem ??= $"{file.Relative} is saved in Unity's binary form, so what it uses cannot be read.";
            return;
        }

        if (Code.Contains(extension))
        {
            if (withCode)
            {
                Names(file.Relative, text);
            }

            foreach (Match load in ResourcePattern().Matches(text))
            {
                Use(file, resources.GetValueOrDefault(load.Groups[1].Value));
            }
        }

        foreach (Match id in ReferencePattern().Matches(text))
        {
            Use(file, byId.GetValueOrDefault(id.Groups[1].Value));
        }

        foreach (Match path in GodotPathPattern().Matches(text))
        {
            Use(file, path.Groups[1].Value);
        }

        foreach (Match path in UnrealPathPattern().Matches(text))
        {
            var package = "Content/" + path.Groups[1].Value.Split('.')[0];
            Use(file, package + ".uasset");
            Use(file, package + ".umap");
        }

        var folder = file.Relative.Contains('/') ? file.Relative[..(file.Relative.LastIndexOf('/') + 1)] : string.Empty;
        foreach (Match ending in EndingPattern().Matches(text))
        {
            // From the ending back to the double quote or line start. Names may hold brackets, blanks and apostrophes, so
            // the whole is tried first, then what follows the last of them.
            var start = ending.Index;
            while (start > 0 && ending.Index - start < 200 && !OutsideNames.Contains(text[start - 1]))
            {
                start--;
            }

            var whole = text[start..(ending.Index + ending.Length)];
            foreach (var name in new[] { whole, whole[(whole.LastIndexOf('\'') + 1)..], whole[(whole.LastIndexOfAny(Before) + 1)..] }.Distinct())
            {
                var path = name.Trim().Replace('\\', '/').TrimStart('/');
                path = path.StartsWith("./", StringComparison.Ordinal) ? path[2..] : path;
                Use(file, new[] { path, folder + path, "Assets/" + path, "Assets/StreamingAssets/" + path, "Content/" + path }.FirstOrDefault(_files.ContainsKey));
            }
        }
    }

    /// <summary>Leads a file to those that have a name it mentions.</summary>
    private void Names(string file, string text)
    {
        foreach (var word in WordPattern().Matches(text).Select(m => m.Value).Distinct(StringComparer.Ordinal))
        {
            if (_names.TryGetValue(word, out var homes) && (homes.Count > 1 || homes[0] != file))
            {
                Lead(file, homes);
            }
        }

        // Code that uses an interface runs the classes that implement it.
        foreach (var name in BasePattern().Matches(text).SelectMany(m => InterfacePattern().Matches(m.Groups[1].Value)).Select(m => m.Value).Distinct())
        {
            if (!_names.TryGetValue(name, out var homes))
            {
                continue;
            }

            if (!_implementers.TryGetValue(name, out var classes))
            {
                _implementers[name] = classes = new List<string>();
                homes.ForEach(home => Lead(home, classes));
            }

            classes.Add(file);
        }
    }

    private void Lead(string from, List<string> to)
    {
        if (!_leads.TryGetValue(from, out var lists))
        {
            _leads[from] = lists = new List<List<string>>();
        }

        lists.Add(to);
    }

    private void Use(ProjectFile from, string? to)
    {
        if (to == null || !_files.TryGetValue(to, out var target) || target.Relative.Equals(from.Relative, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!_uses.TryGetValue(from.Relative, out var uses))
        {
            _uses[from.Relative] = uses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        if (uses.Add(target.Relative))
        {
            if (!_usedBy.TryGetValue(target.Relative, out var users))
            {
                _usedBy[target.Relative] = users = new List<string>();
            }

            users.Add(from.Relative);
        }
    }

    private void Name(string name, string file)
    {
        if (name.Length < 3)
        {
            return;
        }

        if (!_names.TryGetValue(name, out var homes))
        {
            _names[name] = homes = new List<string>();
        }

        if (homes.Count == 0 || homes[^1] != file)
        {
            homes.Add(file); // one file after the other is read, so it can only be the last one already
        }
    }

    private string? Text(ProjectFile file)
    {
        var path = Path.Combine(Listing.Root, file.Relative.Replace('/', '\\'));
        if (file.Extension is not (".uasset" or ".umap"))
        {
            return ProjectFiles.Text(path);
        }

        // An Unreal package names what it uses near its start, as plain text between binary data.
        try
        {
            using var stream = ReadPace.Open(path, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[Math.Min(stream.Length, 2 * 1024 * 1024)];
            return Encoding.Latin1.GetString(bytes, 0, stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static HashSet<string> Set(params string[] values) => new(values, StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"^guid:\s*([0-9a-f]{32})", RegexOptions.Multiline)]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"\bguid:\s*([0-9a-f]{32})")]
    private static partial Regex ReferencePattern();

    [GeneratedRegex(@"\b(?:(?:enum|record)\s+(?:class|struct)|class|struct|interface|enum|record|class_name)\s+(?:[A-Z]+_API\s+)?([A-Z]\w+)")]
    private static partial Regex TypePattern();

    [GeneratedRegex(@"\b(?:class|struct|record)\s+\w+(?:<[^>\r\n]{1,100}>)?\s*:\s*([^{\r\n]{1,300})")]
    private static partial Regex BasePattern();

    [GeneratedRegex(@"\bI[A-Z]\w+")]
    private static partial Regex InterfacePattern();

    [GeneratedRegex(@"IMPLEMENT_\w{0,60}?AUTOMATION_TEST\s*\([^""]{1,200}""([^""]+)""")]
    private static partial Regex UnrealTestPattern();

    [GeneratedRegex(@"[A-Za-z_]\w{2,}")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"Load(?:All|Async)?(?:<[^>]{1,80}>)?\(\s*""([^""]{1,200})""")]
    private static partial Regex ResourcePattern();

    [GeneratedRegex(@"res://([^""'\r\n]{1,300}?)(?=[""'\r\n)]|::|$)")]
    private static partial Regex GodotPathPattern();

    [GeneratedRegex(@"/Game/([\w/.-]{1,300})")]
    private static partial Regex UnrealPathPattern();

    [GeneratedRegex(@"\.(?:png|jpe?g|tga|psd|exr|hdr|dds|tiff?|bmp|webp|ktx2?|svg|fbx|obj|gltf|glb|blend|dae|stl|usdz?|wav|ogg|mp3|flac|aiff?|midi?|m4a|opus|anim|bvh|abc|mtl)\b", RegexOptions.IgnoreCase)]
    private static partial Regex EndingPattern();
}
