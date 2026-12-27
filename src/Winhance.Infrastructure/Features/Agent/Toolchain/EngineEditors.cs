using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>The editor a project was made with.</summary>
/// <param name="Version">E.g. "2022.3.10f1", "4.3", "5.4" or an Unreal build's id.</param>
internal sealed record EditorPin(string Engine, string Version, string File);

/// <summary>The Unity, Godot and Unreal editors on this PC, and which one a project belongs to. None is started.</summary>
internal static partial class EngineEditors
{
    public static EditorPin? Pin(string root)
    {
        if (ToolLocator.Line(Path.Combine(root, "ProjectSettings", "ProjectVersion.txt"), "m_EditorVersion:") is { Length: > 0 } unity)
        {
            return new EditorPin("Unity", OutsideText.Name(unity), "ProjectSettings/ProjectVersion.txt");
        }

        var godot = Path.Combine(root, "project.godot");
        if (File.Exists(godot))
        {
            var features = ToolLocator.Line(godot, "config/features");
            return new EditorPin("Godot", features == null ? string.Empty : FeaturePattern().Match(features).Value, "project.godot");
        }

        if (ProjectFiles.Files(root, "*.uproject").FirstOrDefault() is { } uproject)
        {
            using var json = ToolPins.Json(uproject);
            return new EditorPin("Unreal", json == null ? string.Empty : OutsideText.Name(ToolPins.String(json.RootElement, "EngineAssociation") ?? string.Empty), Path.GetFileName(uproject));
        }

        return null;
    }

    public static IReadOnlyList<EngineEditor> Installed(ToolMachine pc) =>
        Unity(pc).Concat(Godot(pc)).Concat(Unreal(pc))
            .GroupBy(e => e.Path, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .OrderBy(e => e.Engine, StringComparer.Ordinal).ThenBy(e => VersionRule.Numbers(e.Version), Comparer<int[]>.Create(VersionRule.Compare)).ToList();

    /// <summary>Whether an installed editor is the one the project was made with.</summary>
    public static bool Is(EngineEditor editor, EditorPin pin) => editor.Engine == pin.Engine && pin.Engine switch
    {
        "Unity" => editor.Version.Equals(pin.Version, StringComparison.OrdinalIgnoreCase),
        _ => pin.Version.Length > 0 && (editor.Version.Equals(pin.Version, StringComparison.OrdinalIgnoreCase)
            || (VersionRule.Numbers(pin.Version) is { Length: >= 2 } want && !pin.Version.StartsWith('{') && VersionRule.Fits(string.Join('.', want), editor.Version) == true)),
    };

    private static IEnumerable<EngineEditor> Unity(ToolMachine pc)
    {
        var folders = new List<string> { Path.Combine(pc.ProgramFiles, "Unity", "Hub", "Editor") };
        if (ProjectFiles.Text(Path.Combine(pc.AppData, "UnityHub", "secondaryInstallPath.json"), 4096)?.Trim().Trim('"') is { Length: > 0 } second)
        {
            folders.Add(second.Replace(@"\\", @"\"));
        }

        foreach (var editor in folders.SelectMany(ProjectFiles.Folders))
        {
            var exe = Path.Combine(editor, "Editor", "Unity.exe");
            if (File.Exists(exe))
            {
                yield return new EngineEditor("Unity", Path.GetFileName(editor), exe);
            }
        }

        // Editors the user showed the Hub by hand.
        using var located = ToolPins.Json(Path.Combine(pc.AppData, "UnityHub", "editors-v2.json"));
        if (located != null && located.RootElement.ValueKind == JsonValueKind.Object && located.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in data.EnumerateArray())
            {
                if (ToolPins.String(entry, "version") is { } version && entry.TryGetProperty("location", out var at) && at.ValueKind == JsonValueKind.Array
                    && at.EnumerateArray().Where(l => l.ValueKind == JsonValueKind.String).Select(l => l.GetString()!).FirstOrDefault(IsHere) is { } exe)
                {
                    yield return new EngineEditor("Unity", version, exe);
                }
            }
        }
    }

    /// <summary>Godot is one program file that is never installed, so only the usual places can be looked at.</summary>
    private static IEnumerable<EngineEditor> Godot(ToolMachine pc)
    {
        var folders = pc.PathEntries.Where(Path.IsPathFullyQualified).Where(p => !p.StartsWith(@"\\", StringComparison.Ordinal) && p.Contains("godot", StringComparison.OrdinalIgnoreCase))
            .Append(Path.Combine(pc.Home, "scoop", "apps", "godot", "current"))
            .Append(Path.Combine(pc.Home, "scoop", "apps", "godot-mono", "current"))
            .Append(Path.Combine(pc.ProgramFiles, "Godot"))
            .Append(Path.Combine(pc.LocalAppData, "Programs", "Godot"))
            .Concat(ProjectFiles.Folders(Path.Combine(pc.LocalAppData, "Microsoft", "WinGet", "Packages")).Where(f => Path.GetFileName(f).StartsWith("GodotEngine", StringComparison.OrdinalIgnoreCase)).SelectMany(f => ProjectFiles.Folders(f).Prepend(f)));
        var files = folders.SelectMany(f => ProjectFiles.Files(f, "godot*.exe"))
            .Concat(new[] { "GODOT", "GODOT4", "GODOT_BIN" }.Select(pc.Variable).OfType<string>().Where(IsHere));
        foreach (var file in files.Where(f => !f.Contains("_console", StringComparison.OrdinalIgnoreCase)))
        {
            var match = GodotPattern().Match(Path.GetFileName(file));
            if (!match.Success)
            {
                match = GodotPattern().Match(ToolLocator.Details(file).Version);
            }

            if (match.Success)
            {
                yield return new EngineEditor("Godot", $"{match.Groups[1].Value}.{match.Groups[2].Value}{(match.Groups[3].Success ? ".mono" : string.Empty)}", file);
            }
        }
    }

    private static IEnumerable<EngineEditor> Unreal(ToolMachine pc)
    {
        var folders = ProjectFiles.Folders(Path.Combine(pc.ProgramFiles, "Epic Games")).Where(f => Path.GetFileName(f).StartsWith("UE_", StringComparison.OrdinalIgnoreCase)).ToList();
        using (var launcher = ToolPins.Json(Path.Combine(pc.ProgramData, "Epic", "UnrealEngineLauncher", "LauncherInstalled.dat")))
        {
            if (launcher != null && launcher.RootElement.ValueKind == JsonValueKind.Object && launcher.RootElement.TryGetProperty("InstallationList", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                folders.AddRange(list.EnumerateArray().Where(i => ToolPins.String(i, "AppName")?.StartsWith("UE_", StringComparison.Ordinal) == true)
                    .Select(i => ToolPins.String(i, "InstallLocation")).OfType<string>().Select(f => f.Replace('/', '\\')));
            }
        }

        foreach (var folder in folders)
        {
            if (UnrealVersion(folder) is { } version)
            {
                yield return new EngineEditor("Unreal", version, folder);
            }
        }

        // A build from source is asked for by its id, not by its version.
        foreach (var build in pc.Registered("unreal").Where(b => UnrealVersion(b.Path) != null))
        {
            yield return new EngineEditor("Unreal", build.Version!, build.Path);
        }
    }

    private static bool IsHere(string file) => !ProjectFiles.IsFar(file) && File.Exists(file);

    private static string? UnrealVersion(string folder)
    {
        using var json = ToolPins.Json(Path.Combine(folder, "Engine", "Build", "Build.version"));
        return json != null && json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("MajorVersion", out var major) && json.RootElement.TryGetProperty("MinorVersion", out var minor)
            ? $"{major}.{minor}{(json.RootElement.TryGetProperty("PatchVersion", out var patch) ? "." + patch : string.Empty)}"
            : null;
    }

    [GeneratedRegex(@"\d+\.\d+(\.\d+)?")]
    private static partial Regex FeaturePattern();

    [GeneratedRegex(@"(\d+\.\d+(?:\.\d+)?)[.-](stable|rc\d*|beta\d*|alpha\d*|dev\d*)(?:.*?(mono))?", RegexOptions.IgnoreCase)]
    private static partial Regex GodotPattern();
}
