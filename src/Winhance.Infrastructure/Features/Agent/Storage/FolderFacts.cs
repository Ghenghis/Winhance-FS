using System;
using System.Collections.Generic;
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
    /// <summary>Folders of the user where unrelated things lie side by side: a stray <c>package.json</c> or program in them says nothing about the rest.</summary>
    private static readonly HashSet<string> Personal = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop), System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()),
        }.Select(f => f.TrimEnd('\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> Stores = new(StringComparer.OrdinalIgnoreCase) { ".nuget", ".cargo", ".rustup", ".m2", ".gradle", ".npm", ".pnpm-store", ".conda", ".cache" };

    private static readonly string[] ProjectFiles = { ".sln", ".slnx", ".uproject", ".csproj", ".vbproj", ".fsproj", ".vcxproj" };

    private static readonly Verdict InProgram = new(StorageClass.Protected, "part of a program that runs from its folder");
    private static readonly Verdict InRepository = new(StorageClass.Protected, "part of a Git repository");
    private static readonly Verdict InStore = new(StorageClass.Protected, "packages that tools on this PC keep and use");

    /// <summary>Gets the judgement of everything below a folder of Windows, a program or the Recycle Bin.</summary>
    public Verdict? Whole { get; init; }

    /// <summary>Gets the folder that <see cref="Whole"/> or <see cref="Rebuilt"/> began at: it is summed up as one line.</summary>
    public string? Unit { get; init; }

    /// <summary>Gets the kind of folder that a tool rebuilds; null in any other.</summary>
    public RebuiltFolder? Tool { get; init; }

    /// <summary>Gets a value indicating whether it is in a subfolder that <see cref="Tool"/> fills by itself.</summary>
    public bool Own { get; init; }

    /// <summary>Gets a value indicating whether it holds other people's packages.</summary>
    public bool Packages { get; init; }

    /// <summary>Gets the judgement of what <see cref="Tool"/> put here; null outside such a folder.</summary>
    public Verdict? Rebuilt => Tool == null ? null : new Verdict(StorageClass.Generated, Tool.Why);

    /// <summary>Gets the rebuilt folder around one that is no part of it (a checkout, say): what is in here keeps that
    /// folder from being offered.</summary>
    public FolderFacts? Around { get; init; }

    public bool InProject { get; init; }

    /// <summary>Gets the innermost Git checkout it is in.</summary>
    public string? Checkout { get; init; }

    /// <summary>Gets why its files are needed where they are, whatever they hold: a program, a repository or a tool uses them.</summary>
    public Verdict? Relied { get; init; }

    /// <summary>Gets a value indicating whether it is below a folder <c>models</c> of something: programs for AI look for their models there.</summary>
    public bool InModels { get; init; }

    public bool InDownloads { get; init; }

    public OllamaStore? Ollama { get; init; }

    /// <summary>Gets a value indicating whether it is LM Studio's own folder.</summary>
    public bool InLmStudio { get; init; }

    /// <summary>Gets LM Studio's models folder it is in.</summary>
    public string? LmModels { get; init; }

    /// <summary>Gets the folders LM Studio was told to keep its models in, wherever they are.</summary>
    public IReadOnlyList<string> LmFolders { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether it holds the program files that run models.</summary>
    public bool Runtime { get; init; }

    /// <summary>Gets a value indicating whether a file here is never a spare copy.</summary>
    public bool Needed => InProject || Relied != null || Ollama != null || InLmStudio || Runtime;

    public bool IsDrive => System.IO.Path.GetDirectoryName(Path) == null;

    /// <summary>The facts of a folder anywhere: those of its drive, then of each folder on the way.</summary>
    /// <param name="lmFolders">See <see cref="LmFolders"/>.</param>
    public static FolderFacts At(string folder, IReadOnlyList<string> lmFolders)
    {
        var root = System.IO.Path.GetPathRoot(folder)!;
        var drive = new FolderFacts(root) { LmFolders = lmFolders };
        return folder[root.Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries).Aggregate(HasGit(root) ? drive with { InProject = true, Checkout = root } : drive, (at, name) => at.Enter(name));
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

        // A checkout inside a rebuilt folder is work, and what lies beside the packages is no part of them.
        var git = HasGit(path);
        if (Tool != null && !git && (Own || !Tool.Packages || Tool.Owns(name)))
        {
            return this with { Path = path, Own = Own || Tool.Owns(name), Packages = Packages || Is(name, "PackageCache") || Is(name, "_deps") };
        }

        var next = this with
        {
            Path = path,
            Tool = null,
            Unit = null,
            Own = false,
            Packages = false,
            Around = Tool != null ? this : Around,
            InProject = InProject || git,
            Checkout = git ? path : Checkout,
            InDownloads = InDownloads || Is(name, "Downloads"),
            InModels = InModels || (!IsDrive && Is(name, "models")),
        };

        // Inside a program's own folders nothing is there to be rebuilt: its caches and packages came with it.
        if (!git && Ollama == null && !InLmStudio && !Runtime && Relied == null && RebuiltAt(name, path) is { } tool && ChangeProposalRules.ProtectedSource(path) == null)
        {
            return next with { Tool = tool, Unit = path, Packages = tool.Packages };
        }

        if (!next.InProject && Relied == null)
        {
            var (project, program) = Look(name, path);
            next = next with { InProject = project, Relied = program ? InProgram : null };
        }

        next = next with { Relied = next.Relied ?? ReliedAt(name, path) };
        if (Ollama == null && OllamaStore.IsAt(path))
        {
            return next with { Ollama = OllamaStore.Open(path) };
        }

        var chosen = LmFolders.Contains(path, StringComparer.OrdinalIgnoreCase);
        var lmStudio = InLmStudio || chosen || Is(name, ".lmstudio") || (Is(name, "lm-studio") && Is(System.IO.Path.GetFileName(Path), ".cache"));
        return next with
        {
            InLmStudio = lmStudio,
            LmModels = LmModels ?? (chosen || (InLmStudio && Is(name, "models")) ? path : null),
            Runtime = Runtime || (InLmStudio && Is(name, "backends")) || (Is(name, "Ollama") && File.Exists(path + "\\ollama.exe")),
        };
    }

    /// <summary>Whether a tool put a file of this name here, as far as it is known what that tool writes.</summary>
    public bool Made(string name) => Tool != null && (Tool.Files.IsMatch(name) || (Own && !StorageRules.LooksHandmade(name, Packages)));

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
    private RebuiltFolder? RebuiltAt(string name, string path) => name.ToLowerInvariant() switch
    {
        "node_modules" when Exists(Path, "package.json") => RebuiltFolder.NodeModules,
        ".venv" or "venv" or "env" when Exists(path, "pyvenv.cfg") => RebuiltFolder.PythonEnvironment,
        "__pycache__" => RebuiltFolder.PythonCode,
        ".pytest_cache" => RebuiltFolder.PythonTests,
        ".mypy_cache" or ".ruff_cache" => RebuiltFolder.PythonChecks,
        "bin" or "obj" when Extensions(Path).Any(e => e.EndsWith("proj", StringComparison.Ordinal)) => RebuiltFolder.DotNet,
        "target" when Exists(Path, "Cargo.toml") => RebuiltFolder.Cargo,
        "target" when Exists(Path, "pom.xml") => RebuiltFolder.Maven,
        "build" when Exists(path, "CMakeCache.txt") => RebuiltFolder.CMake,
        "build" when Exists(Path, "build.gradle") || Exists(Path, "build.gradle.kts") => RebuiltFolder.Gradle,
        ".gradle" when Exists(Path, "build.gradle") || Exists(Path, "build.gradle.kts") || Exists(Path, "settings.gradle") || Exists(Path, "settings.gradle.kts") => RebuiltFolder.GradleCache,
        ".next" when Exists(Path, "package.json") => RebuiltFolder.Next,
        ".nuxt" when Exists(Path, "package.json") => RebuiltFolder.Nuxt,
        "library" or "temp" when Exists(Path, "ProjectSettings") && Exists(Path, "Assets") => RebuiltFolder.Unity,
        ".godot" when Exists(Path, "project.godot") => RebuiltFolder.Godot,
        "intermediate" or "deriveddatacache" when Extensions(Path).Contains(".uproject") => RebuiltFolder.Unreal,
        _ => null,
    };

    /// <summary>What needs the files of a folder where they are, besides a program that lies in it.</summary>
    private Verdict? ReliedAt(string name, string path)
    {
        var above = System.IO.Path.GetFileName(Path);
        return File.Exists(path + "\\HEAD") && Directory.Exists(path + "\\objects") && Directory.Exists(path + "\\refs") ? InRepository
            : Stores.Contains(name) || (Is(name, "pkg") && Is(above, "go")) || (Is(name, "extensions") && above.StartsWith('.')) ? InStore
            : null;
    }

    /// <summary>What the files in a folder make of it, listed once: a project, or a program that runs from there. Among the
    /// downloads programs lie side by side, so those make nothing of it.</summary>
    private static (bool Project, bool Program) Look(string name, string path)
    {
        if (Personal.Contains(path))
        {
            return default;
        }

        var kinds = Extensions(path);
        if (Exists(path, "Cargo.toml") || Exists(path, "project.godot") || Exists(path, "ProjectSettings") || kinds.Overlaps(ProjectFiles))
        {
            return (true, false);
        }

        var program = kinds.Contains(".exe") && (kinds.Contains(".dll") || kinds.Contains(".pck") || Directory.Exists(path + "\\Engine"));
        return (Exists(path, "package.json"), program && !Is(name, "Downloads") && !Is(name, "Desktop"));
    }

    /// <summary>A home folder that is kept in Git does not make everything in it a project.</summary>
    private static bool HasGit(string path) => !Personal.Contains(path) && Exists(path, ".git");

    private static bool Exists(string folder, string name)
    {
        var path = System.IO.Path.Combine(folder, name);
        return File.Exists(path) || Directory.Exists(path);
    }

    /// <summary>The endings of the files in a folder, in small letters, each once; none when it cannot be read.</summary>
    private static HashSet<string> Extensions(string folder)
    {
        try
        {
            return Directory.EnumerateFiles(folder).Select(f => System.IO.Path.GetExtension(f).ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HashSet<string>();
        }
    }

    private static bool Is(string? name, string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
}
