using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>
/// The only files the path audit reads and the path repair may change: a fixed list of names, in the user's own app
/// data and in the folders of pinned projects.
/// </summary>
internal static class PathPlaces
{
    private static readonly string[] CodeEditors = { "Code", "Code - Insiders", "VSCodium", "Cursor", "Windsurf" };

    private static readonly EnumerationOptions OneFolder = new() { IgnoreInaccessible = true, MatchType = MatchType.Simple };

    /// <summary>The lists and settings the apps keep for the user.</summary>
    public static IEnumerable<PathPlace> OfApps(IPathSources sources)
    {
        var (roaming, local, home) = (sources.AppData, sources.LocalAppData, sources.UserProfile);
        yield return new PathPlace("unity_hub", Path.Combine(roaming, "UnityHub", "hub.db"), PathFormat.HubDatabase) { Program = "Unity Hub" };
        yield return new PathPlace("unity_hub", Path.Combine(roaming, "UnityHub", "projects-v1.json"), PathFormat.Json) { Program = "Unity Hub" };

        yield return new PathPlace("godot", Path.Combine(roaming, "Godot", "projects.cfg"), PathFormat.Ini) { Program = "Godot*" };
        foreach (var file in Files(Path.Combine(roaming, "Godot"), "editor_settings-*.tres"))
        {
            yield return new PathPlace("godot", file, PathFormat.Text) { Program = "Godot*" };
        }

        foreach (var file in Folders(Path.Combine(local, "UnrealEngine"), "*").SelectMany(v => Folders(Path.Combine(v, "Saved", "Config"), "*"))
                     .SelectMany(c => new[] { "EditorSettings.ini", "EditorPerProjectUserSettings.ini" }.Select(n => Path.Combine(c, n))))
        {
            yield return new PathPlace("unreal", file, PathFormat.Ini) { Program = "UnrealEditor*" };
        }

        foreach (var editor in CodeEditors)
        {
            var user = Path.Combine(roaming, editor, "User");
            yield return new PathPlace("vscode", Path.Combine(user, "globalStorage", "storage.json"), PathFormat.Json) { Program = editor };
            yield return new PathPlace("vscode", Path.Combine(user, "globalStorage", "state.vscdb"), PathFormat.CodeDatabase) { Program = editor };
            yield return new PathPlace("vscode", Path.Combine(user, "settings.json"), PathFormat.Json);
            yield return new PathPlace("tool_settings", Path.Combine(user, "mcp.json"), PathFormat.Json);
        }

        foreach (var file in Folders(Path.Combine(roaming, "JetBrains"), "Rider*").SelectMany(r => new[] { "recentSolutions.xml", "recentProjects.xml" }.Select(n => Path.Combine(r, "options", n))))
        {
            yield return new PathPlace("rider", file, PathFormat.Xml) { Program = "rider64" };
        }

        // What starts the assistants' MCP servers, and where they work.
        yield return new PathPlace("tool_settings", Path.Combine(roaming, "Claude", "claude_desktop_config.json"), PathFormat.Json) { Program = "claude" };
        yield return new PathPlace("tool_settings", Path.Combine(home, ".claude.json"), PathFormat.Json) { Program = "claude" };
        yield return new PathPlace("tool_settings", Path.Combine(home, ".cursor", "mcp.json"), PathFormat.Json);
        yield return new PathPlace("tool_settings", Path.Combine(home, ".codeium", "windsurf", "mcp_config.json"), PathFormat.Json);
        yield return new PathPlace("tool_settings", Path.Combine(home, ".gemini", "settings.json"), PathFormat.Json);
        yield return new PathPlace("tool_settings", Path.Combine(home, ".codex", "config.toml"), PathFormat.Text);
    }

    /// <summary>A project's own settings that can hold full paths.</summary>
    public static IEnumerable<PathPlace> OfProject(string projectId, string folder)
    {
        PathPlace In(PathFormat format, params string[] parts) => new("project_file", Path.Combine(parts.Prepend(folder).ToArray()), format)
        {
            ProjectId = projectId,
            LockFile = Path.Combine(folder, "Temp", "UnityLockfile"),
        };

        foreach (var file in Files(folder, "*.code-workspace").Concat(Files(folder, "*.uproject")))
        {
            yield return In(PathFormat.Json, file);
        }

        yield return In(PathFormat.Json, "package.json");
        yield return In(PathFormat.Json, ".mcp.json");
        yield return In(PathFormat.Json, ".cursor", "mcp.json");
        foreach (var name in new[] { "launch.json", "tasks.json", "settings.json", "mcp.json" })
        {
            yield return In(PathFormat.Json, ".vscode", name);
        }

        yield return In(PathFormat.Json, "Packages", "manifest.json"); // Unity
        foreach (var file in Files(Path.Combine(folder, "ProjectSettings"), "*.asset"))
        {
            yield return In(PathFormat.Text, file);
        }

        yield return In(PathFormat.Ini, "project.godot");
        yield return In(PathFormat.Ini, "export_presets.cfg");
        foreach (var file in Files(folder, "*.uproject").Count > 0 ? Files(Path.Combine(folder, "Config"), "*.ini") : Array.Empty<string>())
        {
            yield return In(PathFormat.Ini, file); // Unreal
        }
    }

    private static IReadOnlyList<string> Files(string folder, string pattern) => List(folder, () => Directory.GetFiles(folder, pattern, OneFolder));

    private static IReadOnlyList<string> Folders(string folder, string pattern) => List(folder, () => Directory.GetDirectories(folder, pattern, OneFolder));

    private static IReadOnlyList<string> List(string folder, Func<string[]> read)
    {
        try
        {
            return Directory.Exists(folder) ? read() : Array.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }
}
