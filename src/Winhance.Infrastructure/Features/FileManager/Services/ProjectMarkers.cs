using System;
using System.IO;
using System.Linq;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// What a project folder is recognised by, and where its Git checkout is. Reads a few small files by name: no folder is
/// walked, and no Git command, hook or project code is run.
/// </summary>
internal static class ProjectMarkers
{
    private const int MaxRead = 256 * 1024;

    /// <summary>The files in a project's own folder that say what it is built from.</summary>
    private static readonly string[] DependencyFiles =
    {
        @"Packages\manifest.json", @"Packages\packages-lock.json", @"ProjectSettings\ProjectVersion.txt", ".gitmodules", "global.json", "Directory.Packages.props",
        "package.json", "package-lock.json", "pnpm-lock.yaml", "yarn.lock", "Cargo.toml", "Cargo.lock", "pyproject.toml", "requirements.txt", "poetry.lock", "uv.lock", "go.mod", "go.sum",
    };

    /// <summary>The kind of project, and one hash of what identifies it (stays the same as its files are edited).</summary>
    public static (string Engine, string Marker) Read(string folder)
    {
        var origin = Origin(folder);
        var unity = Line(Path.Combine(folder, "ProjectSettings", "ProjectSettings.asset"), "productGUID:");
        var godot = Line(Path.Combine(folder, "project.godot"), "config/name");
        var unreal = Unreal(folder);
        var engine = unity != null || File.Exists(Path.Combine(folder, "ProjectSettings", "ProjectVersion.txt")) ? "Unity"
            : File.Exists(Path.Combine(folder, "project.godot")) ? "Godot"
            : unreal != null ? "Unreal"
            : GitFolder(folder) != null ? "Git"
            : "Folder";
        return (engine, VolumeIdentityService.Hash(string.Join('\n', engine, origin, unity, godot, unreal)));
    }

    /// <summary>The branch and commit checked out; null parts when unknown.</summary>
    public static (string? Branch, string? Commit) Head(string folder)
    {
        if (GitFolder(folder) is not { } git || Text(Path.Combine(git, "HEAD"))?.Trim() is not { Length: > 0 } head)
        {
            return (null, null);
        }

        const string prefix = "ref: ";
        if (!head.StartsWith(prefix, StringComparison.Ordinal))
        {
            return (null, head);
        }

        var name = head[prefix.Length..].Trim();
        var branch = name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name["refs/heads/".Length..] : name;
        var common = Common(git);
        var commit = name.Contains("..", StringComparison.Ordinal) ? null
            : Text(Path.Combine(git, name))?.Trim()
              ?? Text(Path.Combine(common, name))?.Trim()
              ?? Text(Path.Combine(common, "packed-refs"))?.Split('\n').FirstOrDefault(l => l.TrimEnd().EndsWith(" " + name, StringComparison.Ordinal))?.Split(' ')[0];
        return (branch, commit);
    }

    /// <summary>Git's own folder, which all worktrees of a repository share, and the address of origin; null parts when there is none.</summary>
    public static (string? Folder, string? Origin) Repository(string folder) => (GitFolder(folder) is { } git ? Path.TrimEndingDirectorySeparator(Common(git)) : null, Origin(folder));

    /// <summary>When the staged state last changed; null without Git.</summary>
    public static DateTime? StagedUtc(string folder)
    {
        var index = GitFolder(folder) is { } git ? Path.Combine(git, "index") : null;
        return index != null && File.Exists(index) ? File.GetLastWriteTimeUtc(index) : null;
    }

    /// <summary>What the files that name its packages, engine and submodules look like now: which there are, their size and time.</summary>
    public static string Dependencies(string folder) =>
        string.Join('|', DependencyFiles.Select(f => new FileInfo(Path.Combine(folder, f))).Where(f => f.Exists).Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));

    /// <summary>The checkout's Git folder; for a linked worktree, the one its <c>.git</c> file names.</summary>
    private static string? GitFolder(string folder)
    {
        var git = Path.Combine(folder, ".git");
        if (Directory.Exists(git))
        {
            return git;
        }

        const string prefix = "gitdir:";
        var line = Text(git)?.Trim();
        if (line?.StartsWith(prefix, StringComparison.Ordinal) != true)
        {
            return null;
        }

        try
        {
            var target = Path.GetFullPath(line[prefix.Length..].Trim(), folder);
            return target.StartsWith(@"\\", StringComparison.Ordinal) || !Directory.Exists(target) ? null : target;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string Common(string git)
    {
        try
        {
            return Text(Path.Combine(git, "commondir"))?.Trim() is { Length: > 0 } common && Path.GetFullPath(common, git) is var at && !at.StartsWith(@"\\", StringComparison.Ordinal) ? at : git;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return git;
        }
    }

    /// <summary>The address of the remote named origin.</summary>
    private static string? Origin(string folder)
    {
        if (GitFolder(folder) is not { } git || Text(Path.Combine(Common(git), "config")) is not { } config)
        {
            return null;
        }

        var inside = false;
        foreach (var line in config.Split('\n').Select(l => l.Trim()))
        {
            if (line.StartsWith('['))
            {
                inside = line.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
            }
            else if (inside && line.StartsWith("url", StringComparison.OrdinalIgnoreCase) && line.Contains('='))
            {
                return line[(line.IndexOf('=') + 1)..].Trim();
            }
        }

        return null;
    }

    private static string? Unreal(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder, "*.uproject").Select(Path.GetFileName).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Line(string file, string start) =>
        Text(file)?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(start, StringComparison.Ordinal));

    private static string? Text(string file)
    {
        try
        {
            if (!File.Exists(file))
            {
                return null;
            }

            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            var buffer = new char[MaxRead];
            return new string(buffer, 0, reader.ReadBlock(buffer, 0, buffer.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
