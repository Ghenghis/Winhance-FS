using System.Text.RegularExpressions;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>
/// A folder that a tool makes again, and how to tell what the tool put there. Whatever it is not known to write is
/// somebody's file until shown otherwise.
/// </summary>
/// <param name="Why">What the tool makes, and how it comes back.</param>
/// <param name="Files">The names of the files it writes.</param>
/// <param name="Folders">The names of the subfolders it fills by itself: what is in them came from the tool unless it looks
/// handmade. Null when there are none.</param>
/// <param name="Packages">It holds other people's packages. A subfolder that is not its own is no part of it.</param>
internal sealed record RebuiltFolder(string Why, Regex Files, Regex? Folders = null, bool Packages = false)
{
    private const string BuildOutput = "build output that the next build makes again";
    private const string PythonCaches = "caches that Python tools make again";
    private const string Binaries = @".+\.(dll|exe|pdb|lib|exp|obj|o|a|so|dylib|ilk|idb|iobj|ipdb|pch|ipch|res|tlb|winmd)";

    public static readonly RebuiltFolder NodeModules = new(
        "packages that the package manager installs again from package.json",
        Names(@"\.package-lock\.json|\.yarn-integrity|\.yarn-state\.yml|\.modules\.yaml"),
        Names(".+"),
        Packages: true);

    public static readonly RebuiltFolder PythonEnvironment = new(
        "a Python environment; it is made again from the project's requirements",
        Names(@"pyvenv\.cfg|\.gitignore|CACHEDIR\.TAG|\.lock"),
        Names("Lib|Lib64|Scripts|bin|Include|share"),
        Packages: true);

    public static readonly RebuiltFolder PythonCode = new(PythonCaches, Names(@".+\.(pyc|pyo|pyc\.\d+|nbi|nbc)"));

    public static readonly RebuiltFolder PythonTests = new(PythonCaches, Names(@"\.gitignore|CACHEDIR\.TAG|README\.md"), Names("v"));

    public static readonly RebuiltFolder PythonChecks = new(PythonCaches, Names(@"\.gitignore|CACHEDIR\.TAG|missing_stubs"), Names(@"\d+(\.\d+)+|content"));

    public static readonly RebuiltFolder DotNet = new(BuildOutput, Names(Binaries
        + @"|.+\.(cache|baml|lref|resources|pri|up2date|CopyComplete|tlog|lastbuildstate|recipe|(dll|exe)\.config)"
        + @"|.+\.(deps|runtimeconfig|runtimeconfig\.dev|sourcelink|nuget\.dgspec)\.json|project\.(assets|packagespec)\.json|staticwebassets\..+\.json"
        + @"|.+\.(AssemblyInfo|AssemblyAttributes|g|g\.i)\.cs|.+\.GeneratedMSBuildEditorConfig\.editorconfig|.+\.nuget\.g\.(props|targets)"
        + @"|.+\.FileListAbsolute\.txt|PublishOutputs\.[0-9a-f]+\.txt"));

    public static readonly RebuiltFolder Cargo = new(
        BuildOutput,
        Names(Binaries + @"|.+\.(rlib|rmeta|d|wasm)|CACHEDIR\.TAG|\.rustc_info\.json|\.cargo-(\w+-)?lock"),
        Names(@"\.fingerprint|build|deps|incremental|tmp|flycheck\d+"));

    public static readonly RebuiltFolder Maven = new(
        BuildOutput,
        Names(@".+\.(class|jar|jar\.original|war|ear)"),
        Names(@"classes|test-classes|maven-\w+|generated-(test-)?sources|surefire-reports"));

    public static readonly RebuiltFolder CMake = new(
        BuildOutput,
        Names(Binaries + @"|.+\.(tlog|lastbuildstate|recipe|sln|slnx|vcxproj|vcxproj\.filters)|CMakeCache\.txt|(cmake_install|CTestTestfile)\.cmake|Makefile|compile_commands\.json|install_manifest\.txt|(build|rules)\.ninja|\.ninja_(log|deps|lock)"),
        Names(@"CMakeFiles|_deps|\.cmake|Testing"));

    public static readonly RebuiltFolder Gradle = new(
        BuildOutput,
        Names(@".+\.(class|jar|war|aar|apk|aab|dex)"),
        Names("classes|generated|intermediates|kotlin|reports|resources|test-results|tmp"));

    public static readonly RebuiltFolder GradleCache = new(
        BuildOutput,
        Names(@".+\.(lock|bin|properties|probe)"),
        Names(@"\d[\w.-]*|buildOutputCleanup|checksums|configuration-cache|kotlin|noVersion|vcs-\d+"));

    public static readonly RebuiltFolder Next = new(
        BuildOutput,
        Names(@"BUILD_ID|trace|package\.json|.+-(manifest|marker|detail|files)\.js(on)?|.+\.nft\.json"),
        Names("build|cache|diagnostics|server|standalone|static|types"));

    public static readonly RebuiltFolder Nuxt = new(
        BuildOutput,
        Names(@".+\.(d\.ts|mjs)|tsconfig(\.\w+)*\.json|nitro\.json"),
        Names("dev|dist|manifest|schema|types"));

    public static readonly RebuiltFolder Unity = new(
        "a Unity cache that opening the project makes again",
        Names(@".+\.(dll|pdb|rsp)|(ArtifactDB|SourceAssetDB)(-lock)?|(ShaderCache|AssetVersioning)\.db|AssetImportState|ScriptMapper|guidmapper|expandedItems|ilpp\.pid|BuildPlayer\.prefs|Current\w+(-\w+)?\.dwlt"
            + @"|\w+(Settings|Manager|Items|Database)\.asset|EditorOnly\w+\.json|(LastSceneManagerSetup|LibraryFormatVersion)\.txt|UnityLockfile|UnityTempFile-\w+"),
        Names("APIUpdater|Artifacts|AtlasCache|Bee|BuildPlayerData|BurstCache|Il2cppBuildCache|metadata|PackageCache|PackageManager|PlayerDataCache|ScriptAssemblies|Search|ShaderCache|SplashScreenCache|StateCache|TempArtifacts|UIElements"));

    // Not export_credentials.cfg: that one holds the user's own keys.
    public static readonly RebuiltFolder Godot = new(
        "a Godot cache that opening the project makes again",
        Names(@"\.gdignore|uid_cache\.bin|(extension_list|global_script_class_cache|scene_groups_cache)\.cfg"),
        Names("editor|exported|imported|mono|shader_cache"));

    public static readonly RebuiltFolder Unreal = new(
        "an Unreal cache that opening the project makes again",
        Names(@"CachedAssetRegistry.*\.bin|TargetInfo\.json|.+\.(udd|ddc|ddp)"),
        Names("[0-9A-F]{1,2}|Build|PipelineCaches|ProjectFiles|ReimportCache|ShaderAutogen|Shaders|VT"));

    /// <summary>Whether it fills a subfolder of this name by itself.</summary>
    public bool Owns(string folder) => Folders?.IsMatch(folder) == true;

    private static Regex Names(string names) => new($@"\A(?:{names})\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}
