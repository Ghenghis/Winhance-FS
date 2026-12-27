using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>A tool the doctor knows: what it is called and how its program file names itself.</summary>
/// <param name="Product">What the product name in its version details holds.</param>
internal sealed record ToolKind(string Id, string Name, string Command, params string[] Product);

/// <summary>
/// Finds what Windows would run for a typed name, by walking PATH as Windows does, and tells its version from files:
/// version details, release files and folder names. Nothing that is found is started.
/// </summary>
internal sealed class ToolLocator(ToolMachine pc)
{
    public static readonly IReadOnlyList<ToolKind> Kinds = new ToolKind[]
    {
        new("node", "Node.js", "node", "Node.js"),
        new("python", "Python", "python", "Python"),
        new("dotnet", ".NET SDK", "dotnet", ".NET"),
        new("rust", "Rust", "rustc", "Rust", "rustup"),
        new("java", "Java", "java", "OpenJDK", "Java"),
        new("git", "Git", "git", "Git"),
        new("git-lfs", "Git LFS", "git-lfs", "Git"),
    };

    /// <summary>Gets what was left out of the search.</summary>
    public List<string> Notes { get; } = new();

    /// <summary>Every copy PATH leads to, in order: the first one runs.</summary>
    public IReadOnlyList<string> Find(string command)
    {
        var found = new List<string>();
        foreach (var entry in pc.PathEntries)
        {
            var folder = Environment.ExpandEnvironmentVariables(entry.Trim('"'));
            if (!Path.IsPathFullyQualified(folder))
            {
                Note($"PATH has an entry that is not a full path (\"{Short(entry)}\"): what it finds depends on the folder you are in.");
                continue;
            }

            if (folder.StartsWith(@"\\", StringComparison.Ordinal) || IsNetwork(folder))
            {
                Note($"The network folder {Short(folder)} on PATH was not looked at.");
                continue;
            }

            var hit = pc.Extensions.Select(e => Path.Combine(folder, command + e.ToLowerInvariant())).FirstOrDefault(File.Exists);
            if (hit != null && !found.Contains(hit, StringComparer.OrdinalIgnoreCase))
            {
                found.Add(hit);
            }
        }

        return found;
    }

    /// <summary>The version of one copy, or why it cannot be told.</summary>
    /// <param name="root">The project, whose own pin files some launchers follow.</param>
    public (string? Version, string? Reason) Version(ToolKind kind, string path, string root)
    {
        var folder = Path.GetDirectoryName(path)!;
        if (kind.Id == "python" && folder.EndsWith(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "This is Windows' shortcut to the Microsoft Store. It opens the Store, or a Python installed from it.");
        }

        if (kind.Id == "python" && Path.GetFileName(folder).Equals("shims", StringComparison.OrdinalIgnoreCase))
        {
            return Pyenv(Path.GetDirectoryName(folder)!, root);
        }

        if (kind.Id == "rust")
        {
            return Rust(folder, root);
        }

        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (null, "This is a script, so its version cannot be told without running it.");
        }

        var (product, version) = Details(path);
        if (kind.Id == "git-lfs" && (product.Length == 0 || product == "Git"))
        {
            return (null, "The file does not say its version.");
        }

        if (!kind.Product.Any(p => product.Contains(p, StringComparison.OrdinalIgnoreCase)))
        {
            return (null, product.Length == 0
                ? $"The file does not say what it is, so it may not be {kind.Name}."
                : $"The file says it is {OutsideText.Name(product)}, not {kind.Name}.");
        }

        if (kind.Id == "java" && Line(Path.Combine(folder, "..", "release"), "JAVA_VERSION=") is { } java)
        {
            return (java.Trim('"'), null);
        }

        return VersionRule.Numbers(version).Length == 0 ? (null, "The file does not say its version.") : (version.Split(' ', '_')[0], null);
    }

    /// <summary>The SDKs installed beside a dotnet program, newest last.</summary>
    public static IReadOnlyList<string> Sdks(string dotnet) =>
        ProjectFiles.Folders(Path.Combine(Path.GetDirectoryName(dotnet)!, "sdk")).Select(f => Path.GetFileName(f))
            .Where(v => VersionRule.Numbers(v).Length >= 3).OrderBy(VersionRule.Numbers, Comparer<int[]>.Create(VersionRule.Compare)).ToList();

    /// <summary>The .NET runtimes beside a dotnet program.</summary>
    public static IReadOnlyList<string> Runtimes(string dotnet) =>
        ProjectFiles.Folders(Path.Combine(Path.GetDirectoryName(dotnet)!, "shared", "Microsoft.NETCore.App")).Select(f => Path.GetFileName(f)).ToList();

    /// <summary>Other copies of a tool: found on PATH further down, kept by a version manager, or registered.</summary>
    public IEnumerable<ToolCopy> Others(ToolKind kind, IReadOnlyList<string> onPath, string root)
    {
        foreach (var path in onPath)
        {
            yield return new ToolCopy(path, Version(kind, path, root).Version);
        }

        if (kind.Id == "node")
        {
            var managers = new[] { (pc.Variable("NVM_HOME") ?? Path.Combine(pc.AppData, "nvm"), string.Empty), (Path.Combine(pc.AppData, "fnm", "node-versions"), "installation") };
            foreach (var (folder, inside) in managers)
            {
                foreach (var version in ProjectFiles.Folders(folder).Where(f => VersionRule.Numbers(Path.GetFileName(f)).Length == 3))
                {
                    var exe = Path.Combine(version, inside, "node.exe");
                    if (File.Exists(exe))
                    {
                        yield return new ToolCopy(exe, Path.GetFileName(version).TrimStart('v'));
                    }
                }
            }
        }

        if (kind.Id == "python")
        {
            foreach (var venv in new[] { ".venv", "venv" }.Select(v => Path.Combine(root, v)))
            {
                var exe = Path.Combine(venv, "Scripts", "python.exe");
                if (File.Exists(exe) && Line(Path.Combine(venv, "pyvenv.cfg"), "version") is { } version)
                {
                    yield return new ToolCopy(exe, version[(version.IndexOf('=') + 1)..].Trim());
                }
            }

            foreach (var python in pc.Registered("python"))
            {
                yield return python;
            }
        }
    }

    /// <summary>The Rust toolchain folder a channel names; null when it is not installed.</summary>
    public string? RustToolchain(string channel) =>
        ProjectFiles.Folders(Path.Combine(pc.Variable("RUSTUP_HOME") ?? Path.Combine(pc.Home, ".rustup"), "toolchains"))
            .FirstOrDefault(f => Path.GetFileName(f) is var name && (name.Equals(channel, StringComparison.OrdinalIgnoreCase) || name.StartsWith(channel + "-", StringComparison.OrdinalIgnoreCase)));

    /// <summary>The version of a Rust toolchain folder, from the list of parts rustup keeps in it.</summary>
    public static string? RustVersion(string toolchain)
    {
        var parts = ProjectFiles.Text(Path.Combine(toolchain, "lib", "rustlib", "multirust-channel-manifest.toml"));
        var at = parts?.IndexOf("[pkg.rustc]", StringComparison.Ordinal) ?? -1;
        var line = at < 0 ? null : parts![at..Math.Min(parts.Length, at + 300)].Split('\n').FirstOrDefault(l => l.StartsWith("version", StringComparison.Ordinal));
        return line?.Split('"').ElementAtOrDefault(1)?.Split(' ')[0];
    }

    /// <summary>The rest of the first line that starts so; null when there is none.</summary>
    public static string? Line(string file, string start) =>
        ProjectFiles.Text(file, 256 * 1024)?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith(start, StringComparison.Ordinal))?[start.Length..].Trim();

    private (string? Version, string? Reason) Rust(string folder, string root)
    {
        var own = Path.GetDirectoryName(folder);
        if (own != null && RustVersion(own) is { } direct)
        {
            return (direct, null);
        }

        // Beside rustup, rustc is a launcher: the project's pin, a variable or the default says which toolchain runs.
        if (!File.Exists(Path.Combine(folder, "rustup.exe")))
        {
            return (null, "The file does not say its version.");
        }

        var channel = pc.Variable("RUSTUP_TOOLCHAIN") ?? ToolPins.RustChannel(root)?.Wants
            ?? Line(Path.Combine(pc.Variable("RUSTUP_HOME") ?? Path.Combine(pc.Home, ".rustup"), "settings.toml"), "default_toolchain")?.Trim(' ', '=', '"');
        return channel == null
            ? (null, "No default Rust toolchain is set.")
            : RustToolchain(channel) is not { } toolchain
                ? (null, $"The Rust toolchain {OutsideText.Name(channel)} is not installed; rustup would download it at the next build.")
                : RustVersion(toolchain) is { } version ? (version, null) : (null, $"The Rust toolchain {OutsideText.Name(channel)} does not say its version.");
    }

    private static (string? Version, string? Reason) Pyenv(string pyenv, string root)
    {
        var version = ToolPins.FirstLine(Path.Combine(root, ".python-version")) ?? ToolPins.FirstLine(Path.Combine(pyenv, "version"));
        return version == null ? (null, "pyenv has no version chosen.")
            : ProjectFiles.Inside(Path.Combine(pyenv, "versions"), version) is { } folder && Directory.Exists(folder) ? (version, null)
            : (null, $"pyenv is asked for {OutsideText.Name(version)}, which is not installed.");
    }

    /// <summary>The product name and version in a program file's details. The file is read, not started.</summary>
    internal static (string Product, string Version) Details(string path)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(path);
            return (info.ProductName ?? string.Empty, info.ProductVersion ?? info.FileVersion ?? string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (string.Empty, string.Empty);
        }
    }

    private static bool IsNetwork(string folder)
    {
        try
        {
            return new DriveInfo(folder[..2]).DriveType == DriveType.Network;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }

    private void Note(string text)
    {
        if (!Notes.Contains(text))
        {
            Notes.Add(text);
        }
    }

    private static string Short(string text) => text.Length <= 80 ? text : text[..77] + "...";
}
