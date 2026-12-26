using System;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>
/// What being in a folder says about the files below it. Known from the names on the way down, each proven by something
/// that lies beside it: <c>node_modules</c> only counts as rebuilt next to a <c>package.json</c>.
/// </summary>
internal sealed record FolderFacts(string Path)
{
    private static readonly string Profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Gets the judgement of everything below a folder of Windows, a program or the Recycle Bin.</summary>
    public Verdict? Whole { get; init; }

    /// <summary>Gets the folder that <see cref="Whole"/> or <see cref="Rebuilt"/> began at: it is summed up as one line.</summary>
    public string? Unit { get; init; }

    /// <summary>Gets the judgement of what a tool put into a folder it rebuilds; null in any other.</summary>
    public Verdict? Rebuilt { get; init; }

    /// <summary>Gets the rebuilt folder around a checkout: what is in the checkout keeps that folder from being offered.</summary>
    public FolderFacts? Around { get; init; }

    /// <summary>Gets a value indicating whether the rebuilt folder holds other people's packages.</summary>
    public bool Packages { get; init; }

    public bool InProject { get; init; }

    public bool InDownloads { get; init; }

    public OllamaStore? Ollama { get; init; }

    /// <summary>Gets a value indicating whether it is LM Studio's own folder.</summary>
    public bool InLmStudio { get; init; }

    /// <summary>Gets LM Studio's models folder it is in.</summary>
    public string? LmModels { get; init; }

    /// <summary>Gets a value indicating whether it holds the program files that run models.</summary>
    public bool Runtime { get; init; }

    public bool IsDrive => System.IO.Path.GetDirectoryName(Path) == null;

    /// <summary>The facts of a folder anywhere: those of its drive, then of each folder on the way.</summary>
    public static FolderFacts At(string folder)
    {
        var root = System.IO.Path.GetPathRoot(folder)!;
        return folder[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Aggregate(new FolderFacts(root), (at, name) => at.Enter(name));
    }

    public string Join(string name) => Path.EndsWith('\\') ? Path + name : Path + "\\" + name;

    public FolderFacts Enter(string name)
    {
        var path = Join(name);
        if (Whole != null)
        {
            return this with { Path = path };
        }

        if (WholeAt(name, path) is { } whole)
        {
            return new FolderFacts(path) { Whole = whole, Unit = path };
        }

        var next = this with { Path = path, InProject = InProject || IsProject(path), InDownloads = InDownloads || Is(name, "Downloads") };
        if (Rebuilt != null)
        {
            // A checkout inside a rebuilt folder is work, not something the tool made.
            return Exists(path, ".git") ? next with { Rebuilt = null, Unit = null, Around = this } : next with { Packages = Packages || Is(name, "PackageCache") };
        }

        // Inside a program's own folders nothing is the user's to rebuild: its caches and packages came with it.
        if (Ollama == null && !InLmStudio && !Runtime && RebuiltAt(name, path) is { } made && ChangeProposalRules.ProtectedSource(path) == null)
        {
            return next with { Rebuilt = new Verdict(StorageClass.Generated, made.Why), Unit = path, Packages = made.Packages };
        }

        if (Ollama == null && OllamaStore.IsAt(path))
        {
            return next with { Ollama = OllamaStore.Open(path) };
        }

        var lmStudio = InLmStudio || Is(name, ".lmstudio") || (Is(name, "lm-studio") && Is(System.IO.Path.GetFileName(Path), ".cache"));
        return next with
        {
            InLmStudio = lmStudio,
            LmModels = LmModels ?? (InLmStudio && Is(name, "models") ? path : null),
            Runtime = Runtime || (InLmStudio && Is(name, "backends")) || (Is(name, "Ollama") && File.Exists(path + "\\ollama.exe")),
        };
    }

    private Verdict? WholeAt(string name, string path)
    {
        if (Is(name, "$Recycle.Bin") || (IsDrive && Is(name, "RECYCLER")))
        {
            return new Verdict(StorageClass.RecycleBin, "already in the Recycle Bin; its space comes back when you empty it");
        }

        if (!IsDrive)
        {
            return null;
        }

        if (Is(name, "System Volume Information") || Is(name, "Recovery") || Is(name, "Config.Msi") || name.StartsWith("$Win", StringComparison.OrdinalIgnoreCase)
            || (Is(name, "Windows") && Directory.Exists(path + "\\System32")))
        {
            return new Verdict(StorageClass.System, "belongs to Windows") { Stays = true };
        }

        return Is(name, "Program Files") || Is(name, "Program Files (x86)") || Is(name, "ProgramData")
            ? new Verdict(StorageClass.Protected, "belongs to an installed program") { Stays = true }
            : null;
    }

    /// <summary>What makes a folder that tools rebuild, when its proof is there.</summary>
    private (string Why, bool Packages)? RebuiltAt(string name, string path) => name.ToLowerInvariant() switch
    {
        "node_modules" when Exists(Path, "package.json") => ("packages that the package manager installs again from package.json", true),
        ".venv" or "venv" or "env" when Exists(path, "pyvenv.cfg") => ("a Python environment; it is made again from the project's requirements", true),
        "__pycache__" or ".pytest_cache" or ".mypy_cache" or ".ruff_cache" => ("caches that Python tools make again", false),
        "bin" or "obj" when HasFile(Path, "*.*proj") => ("build output that the next build makes again", false),
        "target" when Exists(Path, "Cargo.toml") || Exists(Path, "pom.xml") => ("build output that the next build makes again", false),
        "build" when Exists(path, "CMakeCache.txt") || Exists(Path, "build.gradle") || Exists(Path, "build.gradle.kts") => ("build output that the next build makes again", false),
        ".gradle" when Exists(Path, "build.gradle") || Exists(Path, "build.gradle.kts") || Exists(Path, "settings.gradle") || Exists(Path, "settings.gradle.kts") => ("build output that the next build makes again", false),
        ".next" or ".nuxt" when Exists(Path, "package.json") => ("build output that the next build makes again", false),
        "library" or "temp" when Exists(Path, "ProjectSettings") && Exists(Path, "Assets") => ("a Unity cache that opening the project makes again", false),
        ".godot" when Exists(Path, "project.godot") => ("a Godot cache that opening the project makes again", false),
        "intermediate" or "deriveddatacache" when HasFile(Path, "*.uproject") => ("an Unreal cache that opening the project makes again", false),
        _ => null,
    };

    /// <summary>A stray <c>package.json</c> in the user's own folder does not make everything in it a project.</summary>
    private static bool IsProject(string path) => !Is(path, Profile) &&
        (Exists(path, ".git") || Exists(path, "package.json") || Exists(path, "Cargo.toml") || Exists(path, "project.godot") || Exists(path, "ProjectSettings")
        || HasFile(path, "*", f => System.IO.Path.GetExtension(f).ToLowerInvariant() is ".sln" or ".slnx" or ".uproject" or ".csproj" or ".vbproj" or ".fsproj" or ".vcxproj"));

    private static bool Exists(string folder, string name)
    {
        var path = System.IO.Path.Combine(folder, name);
        return File.Exists(path) || Directory.Exists(path);
    }

    private static bool HasFile(string folder, string pattern, Func<string, bool>? only = null)
    {
        try
        {
            return Directory.EnumerateFiles(folder, pattern).Any(only ?? (_ => true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool Is(string? name, string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
}
