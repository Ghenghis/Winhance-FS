using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Paths;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>How an assistant writes one server in a JSON file.</summary>
internal enum EntryStyle
{
    /// <summary><c>command</c> and <c>args</c>.</summary>
    Plain,

    /// <summary>The same with <c>"type": "stdio"</c>.</summary>
    WithType,

    /// <summary>One <c>command</c> list with the program first (Kilo Code).</summary>
    CommandList,
}

/// <summary>A settings file that lists MCP servers.</summary>
/// <param name="Section">What the list is called in it.</param>
internal sealed record AssistantFile(string Path, string Section)
{
    public bool IsToml { get; init; }

    /// <summary>Gets a value indicating whether the assistant accepts no comments or trailing commas.</summary>
    public bool IsStrict { get; init; }

    public EntryStyle Style { get; init; }
}

/// <summary>An assistant Winhance knows.</summary>
/// <param name="Program">The name of its program, to tell whether it runs.</param>
/// <param name="Files">Its settings files, the one it uses first; none when it is not installed for this user.</param>
internal sealed record AssistantKind(string Id, string Name, string Program, Func<IPathSources, IReadOnlyList<AssistantFile>> Files)
{
    /// <summary>Gets a value indicating whether it is certain which file it uses. If not, nothing in it is changed.</summary>
    public bool IsCertain { get; init; } = true;

    /// <summary>Gets a value indicating whether it writes that file while it runs, so that a change would be lost.</summary>
    public bool WritesWhileRunning { get; init; }

    public static IReadOnlyList<AssistantKind> All { get; } = new AssistantKind[]
    {
        new("claude_desktop", "Claude Desktop", "claude", ClaudeDesktop) { WritesWhileRunning = true },
        new("claude_code", "Claude Code", "claude", ClaudeCode) { WritesWhileRunning = true },
        new("codex", "Codex", "codex", pc => InFolder(Moved(pc.Variable("CODEX_HOME")) ?? InHome(pc, ".codex"), "config.toml", "mcp_servers", f => f with { IsToml = true })),
        new("cursor", "Cursor", "Cursor", pc => InFolder(InHome(pc, ".cursor"), "mcp.json")),
        new("windsurf", "Windsurf", "Windsurf", pc => InFolder(InHome(pc, ".codeium", "windsurf"), "mcp_config.json")),
        new("vscode", "VS Code", "Code", pc => InFolder(Path.Combine(pc.AppData, "Code", "User"), "mcp.json", "servers", f => f with { Style = EntryStyle.WithType })),

        // Its file has another name, place and form from version to version.
        new("kilo", "Kilo Code", "Code", Kilo) { IsCertain = false },
        new("lm_studio", "LM Studio", "LM Studio", pc => InFolder(LmStudio(pc), "mcp.json")),
    };

    /// <summary>The Store version of Claude keeps its own copy of the file in its package folder.</summary>
    private static IReadOnlyList<AssistantFile> ClaudeDesktop(IPathSources pc)
    {
        var packages = Path.Combine(pc.LocalAppData, "Packages");
        var files = (Directory.Exists(packages) ? Directory.GetDirectories(packages, "Claude_*") : Array.Empty<string>())
            .Select(p => Path.Combine(p, "LocalCache", "Roaming", "Claude")).Append(Path.Combine(pc.AppData, "Claude"))
            .SelectMany(f => InFolder(f, "claude_desktop_config.json", with: a => a with { IsStrict = true })).ToList();
        return files.Where(f => IsThere(f.Path)).Concat(files).Take(1).ToList();
    }

    private static IReadOnlyList<AssistantFile> ClaudeCode(IPathSources pc)
    {
        var moved = Moved(pc.Variable("CLAUDE_CONFIG_DIR"));
        var file = new AssistantFile(Path.Combine(moved ?? pc.UserProfile, ".claude.json"), "mcpServers") { IsStrict = true, Style = EntryStyle.WithType };
        return IsThere(file.Path) || Directory.Exists(moved ?? InHome(pc, ".claude")) ? new[] { file } : Array.Empty<AssistantFile>();
    }

    private static IReadOnlyList<AssistantFile> Kilo(IPathSources pc)
    {
        var own = InHome(pc, ".config", "kilo");
        var earlier = Path.Combine(pc.AppData, "Code", "User", "globalStorage", "kilocode.kilo-code");
        return InFolder(own, "kilo.jsonc", "mcp", Listed).Concat(InFolder(own, "kilo.json", "mcp", Listed))
            .Concat(InFolder(earlier, Path.Combine("settings", "mcp_settings.json"))).ToList();

        static AssistantFile Listed(AssistantFile file) => file with { Style = EntryStyle.CommandList };
    }

    private static string LmStudio(IPathSources pc)
    {
        var pointer = InHome(pc, ".lmstudio-home-pointer"); // written when the user moved the folder
        return (File.Exists(pointer) ? Moved(File.ReadAllText(pointer).Trim()) : null) ?? InHome(pc, ".lmstudio");
    }

    /// <summary>The folder the user moved an assistant's settings to; null when none is named in full.</summary>
    private static string? Moved(string? folder) => folder != null && Path.IsPathFullyQualified(folder) ? Path.GetFullPath(folder) : null;

    /// <summary>One file, when the folder the assistant made for it is there.</summary>
    private static IReadOnlyList<AssistantFile> InFolder(string folder, string name, string section = "mcpServers", Func<AssistantFile, AssistantFile>? with = null)
    {
        var file = new AssistantFile(Path.Combine(folder, name), section);
        return Directory.Exists(folder) ? new[] { with?.Invoke(file) ?? file } : Array.Empty<AssistantFile>();
    }

    private static string InHome(IPathSources pc, params string[] parts) => Path.Combine(parts.Prepend(pc.UserProfile).ToArray());

    /// <summary>Whether a settings file is there, also when a write to it was cut short.</summary>
    private static bool IsThere(string file) => File.Exists(file) || File.Exists(file + PathText.OldEnding);
}
