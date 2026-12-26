using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// What a game writes about its own runs. Unity, Unreal and Godot handle a crash themselves, so Windows often records
/// nothing; the log or the crash folder of the engine is then the only witness.
/// </summary>
/// <param name="Logs">The logs the app may have written, those of earlier runs too.</param>
/// <param name="CrashFolders">The folder Unreal makes for each crash.</param>
/// <param name="KeepsCrashes">Whether the place where Unreal keeps such folders was found, so that none there means none.</param>
internal sealed partial record AppRecords(IReadOnlyList<string> Logs, IReadOnlyList<string> CrashFolders, bool KeepsCrashes)
{
    private static readonly string[] NotInNames = { ":", "*", "?", "\"", "<", ">", "|", ".." };

    /// <summary>The program files that are the app: the one chosen, and the game itself when that one is the small starter
    /// Unreal puts on top of a packaged build.</summary>
    public static IReadOnlyList<string> Programs(string exe) =>
        UnrealFolder(exe) is { } game && !IsUnrealProgram(exe)
            ? ProjectFiles.Folders(Path.Combine(game, "Binaries")).SelectMany(f => ProjectFiles.Files(f, Path.GetFileNameWithoutExtension(exe) + "*.exe")).Prepend(exe).ToList()
            : new[] { exe };

    /// <param name="root">The project, which names a Godot game.</param>
    public static AppRecords Of(string exe, string root, ToolMachine pc)
    {
        if (UnrealFolder(exe) is { } game)
        {
            // Beside the game, or for the user when it is a finished build.
            var saved = new[] { Path.Combine(game, "Saved"), Path.Combine(pc.LocalAppData, Path.GetFileName(game), "Saved") };
            return new AppRecords(
                saved.SelectMany(s => ProjectFiles.Files(Path.Combine(s, "Logs"), "*.log")).ToList(),
                saved.SelectMany(s => ProjectFiles.Folders(Path.Combine(s, "Crashes"))).ToList(),
                saved.Any(Directory.Exists));
        }

        return new AppRecords(Unity(exe, pc) ?? Godot(exe, root, pc), Array.Empty<string>(), false);
    }

    /// <summary>The crashes Unreal wrote down since a time. It also reports what it survived (an "ensure" or a stall).</summary>
    public IEnumerable<AppCrash> Crashes(DateTime sinceUtc) =>
        CrashFolders.Select(f => (Folder: f, TimeUtc: Directory.GetLastWriteTimeUtc(f))).Where(f => f.TimeUtc >= sinceUtc)
            .Where(f => ProjectFiles.Text(Path.Combine(f.Folder, "CrashContext.runtime-xml"), 256 * 1024) is not { } context || !SurvivedPattern().IsMatch(context))
            .Select(f => new AppCrash(f.TimeUtc, "crash", string.Empty, string.Empty));

    /// <summary>The game's folder in an Unreal build, which holds Binaries and mostly Saved; null for any other app.</summary>
    private static string? UnrealFolder(string exe)
    {
        var folder = Path.GetDirectoryName(exe)!;
        if (IsUnrealProgram(exe))
        {
            return Path.GetDirectoryName(Path.GetDirectoryName(folder));
        }

        var below = Path.Combine(folder, Path.GetFileNameWithoutExtension(exe));
        return Directory.Exists(Path.Combine(below, "Binaries")) ? below : null;
    }

    /// <summary>Whether it lies in Binaries\Win64, where Unreal puts the game itself.</summary>
    private static bool IsUnrealProgram(string exe) =>
        "Binaries".Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(exe))), StringComparison.OrdinalIgnoreCase);

    /// <summary>Where a Unity game writes its log: <c>app.info</c> in its data folder names the maker and the game.</summary>
    private static string[]? Unity(string exe, ToolMachine pc)
    {
        var info = ProjectFiles.Text(Path.Combine(Path.GetDirectoryName(exe)!, Path.GetFileNameWithoutExtension(exe) + "_Data", "app.info"), 4096)?.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        return info is { Count: >= 2 } && ProjectFiles.Inside(Path.Combine(pc.Home, "AppData", "LocalLow"), Path.Combine(info[0], info[1])) is { } folder
            ? new[] { Path.Combine(folder, "Player.log"), Path.Combine(folder, "Player-prev.log") }
            : null;
    }

    /// <summary>Where a Godot game writes its logs: a folder with the project's name, or one the project chose.</summary>
    private static IReadOnlyList<string> Godot(string exe, string root, ToolMachine pc)
    {
        var project = Path.Combine(root, "project.godot");
        string? Setting(string name) => ToolLocator.Line(project, name + "=")?.Trim('"') is { Length: > 0 } value ? value : null;
        if (!File.Exists(project) && !File.Exists(Path.ChangeExtension(exe, ".pck")))
        {
            return Array.Empty<string>();
        }

        var name = Setting("config/name") ?? Path.GetFileNameWithoutExtension(exe);
        var folder = Setting("config/use_custom_user_dir") == "true"
            ? Named(Setting("config/custom_user_dir_name") ?? name)
            : Path.Combine("Godot", "app_userdata", Named(name.Replace('/', '-').Replace('\\', '-')));
        return ProjectFiles.Inside(pc.AppData, Path.Combine(folder, "logs")) is { } logs ? ProjectFiles.Files(logs, "*.log") : Array.Empty<string>();
    }

    /// <summary>A folder name as Godot makes it from a game's name.</summary>
    private static string Named(string name) => NotInNames.Aggregate(name, (n, bad) => n.Replace(bad, "-", StringComparison.Ordinal));

    [GeneratedRegex("<Is(?:Ensure|Stall)>true<", RegexOptions.IgnoreCase)]
    private static partial Regex SurvivedPattern();
}
