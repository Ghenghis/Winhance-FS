using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>The tool versions a project asks for, read from the small files that pin them.</summary>
internal static class ToolPins
{
    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>What the project asks for; null when it asks for no version of this tool.</summary>
    public static ToolPin? Of(string tool, string root) => tool switch
    {
        "node" => File(root, ".nvmrc") ?? File(root, ".node-version") ?? Asdf(root, "nodejs") ?? Asdf(root, "node") ?? Package(root, "volta") ?? Package(root, "engines"),
        "python" => File(root, ".python-version") ?? Asdf(root, "python") ?? PyProject(root),
        "java" => File(root, ".java-version") ?? Asdf(root, "java") ?? Sdkman(root),
        "rust" => RustChannel(root),
        _ => null,
    };

    /// <summary>Whether the project uses a tool at all, by the files it keeps at its top.</summary>
    public static bool Needs(string tool, string root) => Of(tool, root) != null || tool switch
    {
        "node" => Has(root, "package.json"),
        "python" => Has(root, "pyproject.toml", "requirements.txt", "setup.py", "Pipfile"),
        "dotnet" => Has(root, "global.json", "*.sln", "*.slnx", "*.csproj", "*.fsproj"),
        "rust" => Has(root, "Cargo.toml"),
        "java" => Has(root, "pom.xml", "build.gradle", "build.gradle.kts"),
        "git" => Directory.Exists(Path.Combine(root, ".git")) || Has(root, ".git"),
        "git-lfs" => ProjectFiles.Text(Path.Combine(root, ".gitattributes"), 256 * 1024)?.Contains("filter=lfs", StringComparison.Ordinal) == true,
        _ => false,
    };

    /// <summary>The channel or version a Rust project is built with.</summary>
    public static ToolPin? RustChannel(string root)
    {
        if (ToolLocator.Line(Path.Combine(root, "rust-toolchain.toml"), "channel") is { } channel)
        {
            return new ToolPin("rust-toolchain.toml", OutsideText.Short(channel.Trim(' ', '=', '"', '\'')));
        }

        var line = ToolLocator.Line(Path.Combine(root, "rust-toolchain"), "channel");
        return line != null ? new ToolPin("rust-toolchain", OutsideText.Short(line.Trim(' ', '=', '"', '\''))) : File(root, "rust-toolchain");
    }

    /// <summary>The global.json that decides the .NET SDK: the project's, or the nearest one above it, as dotnet looks.</summary>
    public static (string File, string? Version, string RollForward)? GlobalJson(string root)
    {
        for (var folder = root; folder != null; folder = Path.GetDirectoryName(folder))
        {
            var file = Path.Combine(folder, "global.json");
            if (Json(file) is not { } json)
            {
                continue;
            }

            using (json)
            {
                var sdk = Object(json.RootElement, "sdk");
                var version = sdk is { } s ? Said(s, "version") : null;
                return (folder == root ? "global.json" : file, version, (sdk is { } r ? Said(r, "rollForward") : null) ?? (version == null ? "latestMajor" : "latestPatch"));
            }
        }

        return null;
    }

    /// <summary>The first line of a small file that says something.</summary>
    public static string? FirstLine(string file) =>
        ProjectFiles.Text(file, 4096)?.Split('\n').Select(l => l.Split('#')[0].Trim()).FirstOrDefault(l => l.Length > 0);

    private static ToolPin? File(string root, string name) => FirstLine(Path.Combine(root, name)) is { Length: < 100 } wants ? new ToolPin(name, wants) : null;

    private static ToolPin? Asdf(string root, string tool) =>
        ToolLocator.Line(Path.Combine(root, ".tool-versions"), tool + " ") is { Length: > 0 } wants ? new ToolPin(".tool-versions", OutsideText.Short(wants.Split(' ')[0])) : null;

    private static ToolPin? Sdkman(string root) =>
        ToolLocator.Line(Path.Combine(root, ".sdkmanrc"), "java=") is { Length: > 0 } wants ? new ToolPin(".sdkmanrc", OutsideText.Short(wants)) : null;

    private static ToolPin? PyProject(string root) =>
        ToolLocator.Line(Path.Combine(root, "pyproject.toml"), "requires-python") is { } wants ? new ToolPin("pyproject.toml", OutsideText.Short(wants[(wants.IndexOf('=') + 1)..].Trim().Trim('"', '\''))) : null;

    private static ToolPin? Package(string root, string part)
    {
        using var json = Json(Path.Combine(root, "package.json"));
        return json != null && Object(json.RootElement, part) is { } section && Said(section, "node") is { Length: > 0 } wants ? new ToolPin("package.json", wants) : null;
    }

    private static bool Has(string root, params string[] names) => names.Any(n => ProjectFiles.Files(root, n).Count > 0);

    internal static JsonDocument? Json(string file)
    {
        try
        {
            return ProjectFiles.Text(file) is { } text ? JsonDocument.Parse(text, Lenient) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static JsonElement? Object(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

    /// <summary>A name or version a project's file gives, no longer than such a thing is.</summary>
    internal static string? Said(JsonElement json, string name) => String(json, name) is { } text ? OutsideText.Short(text) : null;

    internal static string? String(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
