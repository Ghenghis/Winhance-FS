using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Projects;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// Finds out in seconds what would otherwise stop an export after a long build (WF-47): the editor, the platform's
/// export template, packages, room for the build and whether the destination is the drive that was meant.
/// </summary>
internal sealed partial class ExportChecks(ToolMachine pc, IVolumeIdentityService volumes, Func<string, long?> freeSpace)
{
    private static readonly Dictionary<string, string> UnityModules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Windows"] = "WindowsStandaloneSupport", ["Linux"] = "LinuxStandaloneSupport", ["macOS"] = "MacStandaloneSupport",
        ["Android"] = "AndroidPlayer", ["iOS"] = "iOSSupport", ["Web"] = "WebGLSupport",
    };

    private static readonly Dictionary<string, string> UnrealPlatforms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Windows"] = "Win64", ["Linux"] = "Linux", ["macOS"] = "Mac", ["Android"] = "Android", ["iOS"] = "IOS",
    };

    /// <summary>One result per export: each Godot preset, or the platform the user chose.</summary>
    public IReadOnlyList<ExportPreflight> Check(string root, ProjectSetup setup, EditorPin pin, IReadOnlyList<EngineEditor> editors, CancellationToken ct)
    {
        var editor = editors.LastOrDefault(e => EngineEditors.Is(e, pin));
        var shared = new[] { Editor(pin, editor, editors), Packages(root, pin, editor, ct) };
        var listing = ProjectFiles.List(root, generated: false, ct);
        PreflightCheck Space(string? to, int staged) => Room(root, to, listing.Files.Sum(f => f.Size), staged, listing.Problem, listing.Links);
        var chosen = Chosen(setup);
        if (pin.Engine != "Godot")
        {
            var target = setup.ExportTarget ?? string.Empty;
            var template = target.Length == 0
                ? new PreflightCheck("template", PreflightState.Unknown, "No platform is chosen for this project.", "Choose the platform in Winhance-FS > Projects > Tools and builds.")
                : pin.Engine == "Unity" ? UnityModule(root, target, pin, editor) : UnrealPlatform(target, pin, editor);
            return new[] { new ExportPreflight(pin.Engine, target, new[] { shared[0], template, shared[1], Space(chosen.Path, 2), chosen.Check }) { VolumeId = setup.ExportVolumeId } };
        }

        var presets = GodotPresets(root);
        return presets.Count == 0
            ? new[] { new ExportPreflight(pin.Engine, string.Empty, new[] { shared[0], new PreflightCheck("template", PreflightState.Unknown, "The project has no export preset yet.", "Add one in Godot under Project > Export."), shared[1] }) }
            : presets.Select(p =>
            {
                var name = OutsideText.Line(p.GetValueOrDefault("name", "?"));
                var (to, check, volume) = p.GetValueOrDefault("export_path") is { Length: > 0 } path ? Named(root, path, setup.ExportVolumeId) : (chosen.Path, chosen.Check, setup.ExportVolumeId);
                return new ExportPreflight(pin.Engine, name, new[] { shared[0], GodotTemplate(root, p, pin, editor), shared[1], Space(to, 0), check }) { VolumeId = volume };
            }).ToList();
    }

    private static PreflightCheck Editor(EditorPin pin, EngineEditor? editor, IReadOnlyList<EngineEditor> editors)
    {
        if (editor != null)
        {
            return new PreflightCheck("editor", PreflightState.Ok, $"{pin.Engine} {editor.Version} is installed.");
        }

        var others = editors.Where(e => e.Engine == pin.Engine).Select(e => e.Version).ToList();
        var have = others.Count == 0 ? string.Empty : $" Installed: {string.Join(", ", others)}.";
        return pin.Version.Length == 0
            ? new PreflightCheck("editor", PreflightState.Unknown, $"{pin.File} does not say which {pin.Engine} the project was made with.{have}")
            : pin.Engine == "Godot"
                ? new PreflightCheck("editor", PreflightState.Unknown, $"The project was made with Godot {pin.Version}. Godot is not installed anywhere by itself, and it was not found in the usual places.{have}", "Set the variable GODOT to its program file, or put its folder on PATH.")
                : new PreflightCheck("editor", PreflightState.Stop, $"The project was made with {pin.Engine} {pin.Version}, which is not installed.{have}", $"Install {pin.Engine} {pin.Version} beside the others. Opening the project with another version converts it, and that cannot be undone without a copy.");
    }

    private static PreflightCheck UnityModule(string root, string target, EditorPin pin, EngineEditor? editor)
    {
        if (editor == null || !UnityModules.TryGetValue(target, out var module))
        {
            return new PreflightCheck("template", PreflightState.Stop, $"There is no build support for {target} without Unity {pin.Version}.", "Install the editor first.");
        }

        var folder = Path.Combine(Path.GetDirectoryName(editor.Path)!, "Data", "PlaybackEngines", module);
        if (!Directory.Exists(folder))
        {
            return new PreflightCheck("template", PreflightState.Stop, $"Unity {editor.Version} has no build support for {target}, so the export would fail.", $"In Unity Hub: Installs > {editor.Version} > Add modules > {target} Build Support.");
        }

        var settings = ProjectFiles.Text(Path.Combine(root, "ProjectSettings", "ProjectSettings.asset"));
        var needsIl2Cpp = target == "Windows" && settings != null && Il2CppPattern().IsMatch(settings);
        return needsIl2Cpp && !ProjectFiles.Folders(Path.Combine(folder, "Variations")).Any(f => Path.GetFileName(f).Contains("il2cpp", StringComparison.OrdinalIgnoreCase))
            ? new PreflightCheck("template", PreflightState.Stop, $"The project is built with IL2CPP, and Unity {editor.Version} has no IL2CPP support for Windows.", $"In Unity Hub: Installs > {editor.Version} > Add modules > Windows Build Support (IL2CPP).")
            : new PreflightCheck("template", PreflightState.Ok, $"Unity {editor.Version} can build for {target}.");
    }

    private static PreflightCheck UnrealPlatform(string target, EditorPin pin, EngineEditor? editor)
    {
        if (editor == null || !UnrealPlatforms.TryGetValue(target, out var platform))
        {
            return new PreflightCheck("template", PreflightState.Stop, editor == null ? $"There is no {target} support without Unreal {pin.Version}." : $"Unreal has no {target} export.", editor == null ? "Install the engine first." : "Choose another platform.");
        }

        var engine = Path.Combine(editor.Path, "Engine");
        return !File.Exists(Path.Combine(engine, "Build", "InstalledBuild.txt"))
            ? new PreflightCheck("template", PreflightState.Ok, $"This engine is built from source, so the {target} parts are made when they are needed.")
            : ProjectFiles.Files(Path.Combine(engine, "Binaries", platform), "UnrealGame*").Count > 0
                ? new PreflightCheck("template", PreflightState.Ok, $"Unreal {editor.Version} can export for {target}.")
                : new PreflightCheck("template", PreflightState.Stop, $"Unreal {editor.Version} has no target platform files for {target}, so the export would fail.", $"In the Epic Games Launcher: Library > {editor.Version} > Options > {target}.");
    }

    private PreflightCheck GodotTemplate(string root, IReadOnlyDictionary<string, string> preset, EditorPin pin, EngineEditor? editor)
    {
        var platform = preset.GetValueOrDefault("platform", string.Empty);
        var wanted = GodotTemplateFile(platform, preset);
        platform = wanted == null ? OutsideText.Name(platform) : platform;
        if (preset.GetValueOrDefault("custom_template/release") is { Length: > 0 } custom)
        {
            var file = SharedFile.FullPath(custom.StartsWith("res://", StringComparison.Ordinal) ? custom[6..] : custom, root);
            return file == null
                ? new PreflightCheck("template", PreflightState.Unknown, $"The preset's own template for {platform} is not on this PC, so it was not looked at.", "Put it on a drive of this PC, or clear Custom Template in the preset.")
            : File.Exists(file)
                ? new PreflightCheck("template", PreflightState.Ok, $"The preset's own template for {platform} is there.")
                : new PreflightCheck("template", PreflightState.Stop, $"The preset's own template for {platform} is missing: {OutsideText.Name(Path.GetFileName(custom))}.", "Put the file back, or clear Custom Template in the preset.");
        }

        var mono = ToolLocator.Line(Path.Combine(root, "project.godot"), "config/features")?.Contains("\"C#\"", StringComparison.Ordinal) == true;
        var folders = ProjectFiles.Folders(Path.Combine(pc.AppData, "Godot", "export_templates"))
            .Concat(editor == null ? Array.Empty<string>() : ProjectFiles.Folders(Path.Combine(Path.GetDirectoryName(editor.Path)!, "editor_data", "export_templates")))
            .Where(f => editor != null
                ? Path.GetFileName(f).Equals(editor.Version, StringComparison.OrdinalIgnoreCase)
                : pin.Version.Length > 0 && VersionRule.Fits(pin.Version, Path.GetFileName(f)) == true && f.EndsWith(".mono", StringComparison.OrdinalIgnoreCase) == mono)
            .ToList();
        var name = editor?.Version ?? pin.Version;
        return folders.Count == 0
                ? new PreflightCheck("template", PreflightState.Stop, $"No export templates for Godot {name} are installed, so the export to {platform} would fail.", $"In Godot {name}: Editor > Manage Export Templates > Download and Install.")
            : wanted == null
                ? new PreflightCheck("template", PreflightState.Unknown, $"Which template {platform} needs is not known here.")
            : folders.Any(f => File.Exists(Path.Combine(f, wanted)))
                ? new PreflightCheck("template", PreflightState.Ok, $"The template for {platform} is installed ({OutsideText.Name(wanted)}).")
                : new PreflightCheck("template", PreflightState.Stop, $"The export template for {platform} ({OutsideText.Name(wanted)}) of Godot {name} is missing, so the export would fail.", $"In Godot {name}: Editor > Manage Export Templates > reinstall.");
    }

    private static string? GodotTemplateFile(string platform, IReadOnlyDictionary<string, string> preset)
    {
        var arch = preset.GetValueOrDefault("binary_format/architecture", "x86_64");
        bool Has(string option, bool otherwise) => preset.TryGetValue(option, out var v) ? v == "true" : otherwise;
        return platform switch
        {
            "Windows Desktop" => $"windows_release_{arch}.exe",
            "Linux" or "Linux/X11" => $"linux_release.{arch}",
            "Web" => $"web{(Has("variant/extensions_support", false) ? "_dlink" : string.Empty)}{(Has("variant/thread_support", true) ? string.Empty : "_nothreads")}_release.zip",
            "macOS" => "macos.zip",
            "iOS" => "ios.zip",
            "Android" => Has("gradle_build/use_gradle_build", false) ? "android_source.zip" : "android_release.apk",
            _ => null,
        };
    }

    /// <summary>The presets of a Godot project: only the settings named here are kept (the file can hold secrets).</summary>
    private static List<Dictionary<string, string>> GodotPresets(string root)
    {
        var keep = new[]
        {
            "name", "platform", "export_path", "custom_template/release", "binary_format/architecture", "variant/thread_support", "variant/extensions_support", "gradle_build/use_gradle_build",
        };
        var presets = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        Dictionary<string, string>? current = null;
        foreach (var line in (ProjectFiles.Text(Path.Combine(root, "export_presets.cfg")) ?? string.Empty).Split('\n').Select(l => l.Trim()))
        {
            if (PresetPattern().Match(line) is { Success: true } section)
            {
                current = presets.TryGetValue(section.Groups[1].Value, out var known) ? known : presets[section.Groups[1].Value] = new(StringComparer.Ordinal);
            }
            else if (current != null && line.IndexOf('=') is var at and > 0 && keep.Contains(line[..at]))
            {
                current.TryAdd(line[..at], line[(at + 1)..].Trim().Trim('"'));
            }
        }

        return presets.Values.Where(p => p.ContainsKey("platform")).ToList();
    }

    private static PreflightCheck Packages(string root, EditorPin pin, EngineEditor? editor, CancellationToken ct) => pin.Engine switch
    {
        "Unity" => UnityPackages(root),
        "Godot" => GodotAddons(root),
        _ => UnrealPlugins(root, editor, ct),
    };

    private static PreflightCheck UnityPackages(string root)
    {
        var packages = Path.Combine(root, "Packages");
        using var manifest = ToolPins.Json(Path.Combine(packages, "manifest.json"));
        if (manifest == null || ToolPins.Object(manifest.RootElement, "dependencies") is not { } wanted)
        {
            return new PreflightCheck("packages", PreflightState.Unknown, "Packages/manifest.json is missing or cannot be read.", "Open the project once in Unity.");
        }

        using var locked = ToolPins.Json(Path.Combine(packages, "packages-lock.json"));
        var locks = locked == null ? null : ToolPins.Object(locked.RootElement, "dependencies");
        var gone = new List<string>();
        var open = new List<string>();
        var away = new List<string>();
        var count = 0;
        var cache = ProjectFiles.Folders(Path.Combine(root, "Library", "PackageCache")).Select(f => Path.GetFileName(f)).ToList();
        foreach (var package in wanted.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String && !p.Name.StartsWith("com.unity.modules.", StringComparison.Ordinal)))
        {
            count++;
            var version = package.Value.GetString()!;
            if (version.StartsWith("file:", StringComparison.Ordinal))
            {
                if (IsThere(packages, version) != true)
                {
                    (IsThere(packages, version) == null ? away : gone).Add(package.Name);
                }
            }
            else if (locks == null || ToolPins.Object(locks.Value, package.Name) is not { } entry || !IsSettled(packages, package.Name, version, entry, cache))
            {
                open.Add(package.Name);
            }
        }

        return gone.Count > 0
                ? new PreflightCheck("packages", PreflightState.Stop, $"Packages on this PC that the project points to are missing: {Few(gone)}.", "Put them back, or fix their path in Packages/manifest.json.")
            : away.Count > 0
                ? new PreflightCheck("packages", PreflightState.Unknown, $"Packages on another PC were not looked for: {Few(away)}.")
            : open.Count > 0
                ? new PreflightCheck("packages", PreflightState.Unknown, $"Unity still has to download or settle {open.Count} of {count} packages: {Few(open)}.", "Open the project once in Unity while online, before a long build.")
                : new PreflightCheck("packages", PreflightState.Ok, $"All {count} packages are settled and downloaded.");
    }

    /// <summary>Whether Unity has settled on a version for a package and has it. The lock often names another version than the
    /// manifest: a higher one when another package needs it, the editor's own, or the folder in the project that replaces it.</summary>
    private static bool IsSettled(string packages, string name, string wanted, JsonElement entry, IReadOnlyList<string> cache)
    {
        var locked = ToolPins.String(entry, "version") ?? string.Empty;
        var source = ToolPins.String(entry, "source");
        if (source == "builtin")
        {
            return true;
        }

        if (locked.StartsWith("file:", StringComparison.Ordinal))
        {
            return IsThere(packages, locked) == true;
        }

        // The cached folder ends in the version, or in a hash (newer editors, and packages from Git).
        return (source == "git" ? locked == wanted : AtLeast(locked, wanted))
            && cache.Where(f => f.StartsWith(name + "@", StringComparison.OrdinalIgnoreCase)).Select(f => f[(name.Length + 1)..]).Any(v => v == locked || !v.Contains('.'));
    }

    /// <summary>Whether a version is the one wanted or a later one: "1.0.0-pre.4" comes before "1.0.0-pre.6" and both before "1.0.0".</summary>
    private static bool AtLeast(string version, string wanted)
    {
        static int[] Preview(string v) => VersionRule.Numbers(v[(v.IndexOf('-') + 1)..]);
        var order = VersionRule.Compare(VersionRule.Numbers(version), VersionRule.Numbers(wanted));
        return order > 0 || version == wanted
            || (order == 0 && (!version.Contains('-') || (wanted.Contains('-') && VersionRule.Compare(Preview(version), Preview(wanted)) >= 0)));
    }

    /// <summary>Whether the folder or archive a "file:" version names is there; null when it is on another PC. It is written from
    /// the Packages folder.</summary>
    private static bool? IsThere(string packages, string version) => SharedFile.FullPath(version[5..], packages) is not { } path ? null : File.Exists(path) || Directory.Exists(path);

    private static PreflightCheck GodotAddons(string root)
    {
        var enabled = ToolLocator.Line(Path.Combine(root, "project.godot"), "enabled=PackedStringArray(");
        var addons = enabled == null ? new List<string>() : AddonPattern().Matches(enabled).Select(m => m.Groups[1].Value).ToList();
        var gone = addons.Where(a => ProjectFiles.Inside(root, a) is not { } file || !File.Exists(file)).ToList();
        return gone.Count > 0
            ? new PreflightCheck("packages", PreflightState.Stop, $"Add-ons the project turns on are missing: {Few(gone)}.", "Install them again, or turn them off in Project Settings > Plugins.")
            : new PreflightCheck("packages", PreflightState.Ok, addons.Count == 0 ? "The project uses no add-ons." : $"All {addons.Count} add-ons are there.");
    }

    private static PreflightCheck UnrealPlugins(string root, EngineEditor? editor, CancellationToken ct)
    {
        using var project = ProjectFiles.Files(root, "*.uproject").FirstOrDefault() is { } file ? ToolPins.Json(file) : null;
        if (project == null)
        {
            return new PreflightCheck("packages", PreflightState.Unknown, "The project file cannot be read.");
        }

        var wanted = project.RootElement.TryGetProperty("Plugins", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("Enabled", out var on) && on.ValueKind == JsonValueKind.True && !(p.TryGetProperty("Optional", out var may) && may.ValueKind == JsonValueKind.True))
                .Select(p => ToolPins.String(p, "Name")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>();
        var count = wanted.Count;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
        foreach (var folder in new[] { Path.Combine(root, "Plugins"), editor == null ? null : Path.Combine(editor.Path, "Engine", "Plugins") }.OfType<string>().Where(Directory.Exists))
        {
            foreach (var plugin in wanted.Count == 0 ? Array.Empty<string>() : Directory.EnumerateFiles(folder, "*.uplugin", options))
            {
                ct.ThrowIfCancellationRequested();
                wanted.Remove(Path.GetFileNameWithoutExtension(plugin));
            }
        }

        return wanted.Count == 0 ? new PreflightCheck("packages", PreflightState.Ok, count == 0 ? "The project turns no plugins on by itself." : $"All {count} plugins are there.")
            : editor == null ? new PreflightCheck("packages", PreflightState.Unknown, $"Not in the project, and the engine is not here to look in: {Few(wanted)}.")
            : new PreflightCheck("packages", PreflightState.Stop, $"Plugins the project turns on are missing: {Few(wanted)}.", "Install them in the Epic Games Launcher or in the project's Plugins folder.");
    }

    /// <summary>Whether there is room, from the size of the project's own files. It is an estimate and says so.</summary>
    /// <param name="staged">How many copies the engine makes beside the project before the finished one.</param>
    /// <param name="incomplete">Why files are missing from the size, so that it cannot be relied on.</param>
    /// <param name="links">Which links are not in the size. That is said, but a project can have them for good.</param>
    private PreflightCheck Room(string root, string? destination, long size, int staged, string? incomplete, string? links)
    {
        var needs = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        void Need(string path, long bytes)
        {
            var drive = Path.GetPathRoot(path) ?? path;
            needs[drive] = needs.GetValueOrDefault(drive) + bytes;
        }

        Need(root, size * staged);
        if (destination != null)
        {
            Need(destination, size);
        }

        var unknown = destination == null || incomplete != null;
        var told = new List<string>();
        foreach (var (drive, need) in needs.Where(n => n.Value > 0))
        {
            if (freeSpace(drive) is not { } free)
            {
                unknown = true;
                told.Add($"The free space on {drive} cannot be read.");
            }
            else if (free < need)
            {
                return new PreflightCheck("staging", PreflightState.Stop, $"About {Size(need)} are needed on {drive}, and {Size(free)} are free.", $"Free some space on {drive}, or export to another drive.");
            }
            else
            {
                told.Add($"About {Size(need)} are needed on {drive}, and {Size(free)} are free.");
            }
        }

        if (destination == null)
        {
            told.Add("The drive it goes to is not known.");
        }

        return new PreflightCheck("staging", unknown ? PreflightState.Unknown : PreflightState.Ok, string.Join(' ', told.Append(incomplete ?? "Estimated from the size of the project's own files.").Concat(links == null ? Array.Empty<string>() : new[] { links + " What is behind them is not counted." })));
    }

    /// <summary>The folder the user chose, found by its drive and not by the letter it had.</summary>
    private (string? Path, PreflightCheck Check) Chosen(ProjectSetup setup)
    {
        if (setup.ExportVolumeId == null || setup.ExportFolder == null)
        {
            return (null, new PreflightCheck("destination", PreflightState.Unknown, "No folder is chosen for the export.", "Choose it in Winhance-FS > Projects > Tools and builds."));
        }

        var volume = volumes.Current().Volumes.FirstOrDefault(v => v.Id == setup.ExportVolumeId);
        if (volume?.Root is not { } drive)
        {
            var there = volume == null ? null : volumes.Current().Volumes.FirstOrDefault(v => v.Root != null && v.Root.Equals(volume.LastRoot, StringComparison.OrdinalIgnoreCase));
            return (null, new PreflightCheck("destination", PreflightState.Stop,
                $"The export goes to {volume?.DisplayName ?? "a drive that is no longer remembered"}, which is not connected.{(there == null ? string.Empty : $" {there.Root} is now {there.DisplayName}, a different drive.")}",
                "Connect that drive, or choose another folder. Do not use its old letter."));
        }

        return Writable(Path.Combine(drive, setup.ExportFolder), volume);
    }

    /// <summary>A path written in the project itself. It names a letter at most, and any drive can have that letter, so only the
    /// user can say which one is meant: the drive of the folder they chose.</summary>
    private (string? Path, PreflightCheck Check, string? VolumeId) Named(string root, string path, string? meant)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path.StartsWith("res://", StringComparison.Ordinal) ? path[6..] : path, root);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, new PreflightCheck("destination", PreflightState.Stop, "The preset's export path is not a valid path.", "Choose it again in Godot under Project > Export."), meant);
        }

        var known = volumes.Current().Volumes;
        var here = known.FirstOrDefault(v => v.Id == volumes.VolumeIdOf(full));
        var letter = Path.IsPathFullyQualified(path) && full[1] == ':' ? full[..2] : null;
        if (letter != null && meant == null)
        {
            return (null, new PreflightCheck("destination", PreflightState.Unknown, $"The preset only names the letter {letter}, which {(here == null ? "no known drive has now" : $"{here.DisplayName} has now")}. Another drive can have it the next time.",
                "Confirm the drive once with Choose folder in Winhance-FS > Projects > Tools and builds."), null);
        }

        if (letter != null && here?.Id != meant)
        {
            var chosen = known.FirstOrDefault(v => v.Id == meant)?.DisplayName ?? "another drive";
            return (null, new PreflightCheck("destination", PreflightState.Stop, $"{letter} is {(here == null ? "not there now" : $"{here.DisplayName} now, a different drive")}. {chosen} was chosen for the export.",
                "Connect the right drive. If this one is right, say so with Choose folder in Winhance-FS > Projects > Tools and builds."), meant);
        }

        var (_, check) = Writable(full, here);
        return (full, check.State == PreflightState.Ok && !Directory.Exists(Path.GetDirectoryName(full))
            ? new PreflightCheck("destination", PreflightState.Stop, $"The folder {Path.GetDirectoryName(full)} does not exist, and Godot does not make it.", "Create the folder, or change the export path in the preset.")
            : check, here?.Id);
    }

    private (string Path, PreflightCheck Check) Writable(string path, KnownVolume? volume) =>
        (path, volume == null
                ? new PreflightCheck("destination", PreflightState.Unknown, $"Which drive holds {path} cannot be told.", "Use a folder on a drive of this PC.")
            : volume.Match != VolumeMatch.Unique
                ? new PreflightCheck("destination", PreflightState.Stop, $"{volume.DisplayName} cannot be told from another drive. {volume.Problem}".TrimEnd(), "Choose a folder on another drive.")
            : volumes.WhyNotWritable(path) is { } problem
                ? new PreflightCheck("destination", PreflightState.Stop, $"Nothing may be written there: {problem}.", "Choose another folder.")
                : new PreflightCheck("destination", PreflightState.Ok, $"The export goes to {path} on {volume.DisplayName}."));

    /// <summary>The free bytes of a path's drive; null when it cannot be read.</summary>
    public static long? FreeSpace(string path)
    {
        try
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static string Few(IEnumerable<string> names) => string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase).Take(5).Select(OutsideText.Name)) + (names.Count() > 5 ? $" and {names.Count() - 5} more" : string.Empty);

    internal static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.#", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
    };

    [GeneratedRegex(@"^\[preset\.(\d+)(?:\.options)?\]$")]
    private static partial Regex PresetPattern();

    [GeneratedRegex("\"res://([^\"]+)\"")]
    private static partial Regex AddonPattern();

    [GeneratedRegex(@"scriptingBackend:[ \t\r]*\n(?:[ \t]+\w[\w ]*: \d+[ \t\r]*\n)*?[ \t]+Standalone: 1\b")]
    private static partial Regex Il2CppPattern();
}
