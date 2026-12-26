using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Xunit;

namespace Winhance.Tests.Agent.Toolchain;

/// <summary>Agent contract WF-39 and WF-47: which tools a project really gets, and whether its export can start.</summary>
public sealed class ToolchainTests : IDisposable
{
    private readonly ToolchainLab _lab = new();

    public void Dispose() => _lab.Dispose();

    // ------------------------------------------------------------ WF-39

    [Fact]
    public void An_Unexpected_Node_Gives_The_Path_That_Resolves_And_A_Suggestion_That_Can_Be_Undone()
    {
        var old = _lab.Program(@"old\node.exe", "Node.js", "18.19.0");
        var right = _lab.Program(@"new\node.exe", "Node.js", "20.11.1");
        _lab.Pc = _lab.Pc with { PathEntries = new[] { @".\bin", @"\\server\tools", Path.GetDirectoryName(old)!, Path.GetDirectoryName(right)! } };
        _lab.Write(".nvmrc", "v20\n");
        _lab.Pin();

        var report = _lab.Checks().Tools(_lab.Id);

        var node = report.Tools.Single(t => t.Tool == "node");
        node.State.Should().Be(ToolState.Conflict);
        node.Path.Should().Be(old);
        node.Version.Should().Be("18.19.0");
        node.Pin.Should().Be(new ToolPin(".nvmrc", "v20"));
        node.Hidden.Should().Equal(new ToolCopy(right, "20.11.1"));
        node.Suggestion.Should().Contain(Path.GetDirectoryName(right)).And.Contain("Closing the terminal undoes it");
        report.Notes.Should().HaveCount(2, "a relative entry and a network folder are named, not followed");
        Started().Should().BeEmpty("no tool found on PATH is ever run");

        _lab.Pc = _lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(right)! } };
        _lab.Checks().Tools(_lab.Id).Tools.Single(t => t.Tool == "node").State.Should().Be(ToolState.Ok);
    }

    [Fact]
    public void An_Unexpected_Python_Points_To_The_Projects_Own_Environment()
    {
        var python = _lab.Program(@"python\python.exe", "Python", "3.12.2");
        var own = _lab.Program(@"game\.venv\Scripts\python.exe", "Python", "3.10.11");
        _lab.Write(@".venv\pyvenv.cfg", "home = C:\\Python310\nversion = 3.10.11\n");
        _lab.Write("pyproject.toml", "[project]\nrequires-python = \">=3.9, <3.11\"\n");
        _lab.Pc = _lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(python)! } };
        _lab.Pin();

        var found = _lab.Checks().Tools(_lab.Id).Tools.Single(t => t.Tool == "python");

        found.State.Should().Be(ToolState.Conflict);
        found.Path.Should().Be(python);
        found.Reason.Should().Contain("pyproject.toml").And.Contain("3.12.2");
        found.Suggestion.Should().Contain(own);
    }

    [Fact]
    public void A_Planted_Program_Is_Not_Run_And_Not_Taken_For_The_Tool()
    {
        var planted = _lab.Program(@"game\tools\git.exe", "Totally Helpful Setup", "2.45.0");
        var script = Path.Combine(_lab.PathOf("shims"), "node.cmd");
        Directory.CreateDirectory(Path.GetDirectoryName(script)!);
        File.WriteAllText(script, $"@echo started > \"{script}.started\"");
        _lab.Pc = _lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(planted)!, Path.GetDirectoryName(script)! } };
        _lab.Pin();

        var tools = _lab.Checks().Tools(_lab.Id).Tools;

        tools.Select(t => t.State).Should().Equal(ToolState.Unknown, ToolState.Unknown);
        tools.Single(t => t.Tool == "git").Reason.Should().Contain("Totally Helpful Setup");
        tools.Should().OnlyContain(t => t.Version == null);
        Started().Should().BeEmpty();
    }

    [Fact]
    public void Rust_Java_And_DotNet_Are_Told_From_Their_Own_Files()
    {
        var cargo = _lab.PathOf(@"home\.cargo\bin");
        Directory.CreateDirectory(cargo);
        File.WriteAllText(Path.Combine(cargo, "rustc.exe"), string.Empty);
        File.WriteAllText(Path.Combine(cargo, "rustup.exe"), string.Empty);
        _lab.Write(_lab.PathOf(@"home\.rustup\toolchains\1.79.0-x86_64-pc-windows-msvc\lib\rustlib\multirust-channel-manifest.toml"), "[pkg.rust]\nversion = \"9.9.9\"\n[pkg.rustc]\nversion = \"1.79.0 (129f3b996 2024-06-10)\"\n");
        _lab.Write("rust-toolchain.toml", "[toolchain]\nchannel = \"1.79.0\"\n");
        var java = _lab.Program(@"jdk\bin\java.exe", "OpenJDK Platform 21", "21.0.2.0");
        _lab.Write(_lab.PathOf(@"jdk\release"), "IMPLEMENTOR=\"Eclipse\"\nJAVA_VERSION=\"21.0.2\"\n");
        _lab.Write(".sdkmanrc", "java=17.0.9-tem\n");
        var dotnet = _lab.Program(@"dotnet\dotnet.exe", ".NET", "9.0.1");
        foreach (var sdk in new[] { "8.0.204", "9.0.100", "9.0.310" })
        {
            Directory.CreateDirectory(_lab.PathOf($@"dotnet\sdk\{sdk}"));
        }

        _lab.Write("global.json", "{ // pinned\n \"sdk\": { \"version\": \"9.0.200\", \"rollForward\": \"latestFeature\" } }");
        _lab.Pc = _lab.Pc with { PathEntries = new[] { cargo, Path.GetDirectoryName(java)!, Path.GetDirectoryName(dotnet)! } };
        _lab.Pin();

        var tools = _lab.Checks().Tools(_lab.Id).Tools.ToDictionary(t => t.Tool);

        tools["rust"].Should().Match<ToolFinding>(t => t.State == ToolState.Ok && t.Version == "1.79.0");
        tools["java"].Should().Match<ToolFinding>(t => t.State == ToolState.Conflict && t.Version == "21.0.2" && t.Pin!.File == ".sdkmanrc");
        tools["dotnet"].Should().Match<ToolFinding>(t => t.State == ToolState.Ok && t.Version == "9.0.310");

        _lab.Write("rust-toolchain.toml", "[toolchain]\nchannel = \"1.60.0\"\n");
        _lab.Write("global.json", "{ \"sdk\": { \"version\": \"10.0.100\" } }");
        tools = _lab.Checks().Tools(_lab.Id).Tools.ToDictionary(t => t.Tool);
        tools["rust"].State.Should().Be(ToolState.Missing);
        tools["rust"].Suggestion.Should().Contain("toolchain uninstall 1.60.0");
        tools["dotnet"].Should().Match<ToolFinding>(t => t.State == ToolState.Conflict && t.Reason!.Contains("8.0.204"));
    }

    [Theory]
    [InlineData("8", "1.8.0_392", ToolState.Ok)]
    [InlineData("1.8", "1.8.0_392", ToolState.Ok)]
    [InlineData("temurin-8.0.392", "1.8.0_392", ToolState.Ok)]
    [InlineData("8.0.392-tem", "1.8.0_392", ToolState.Ok)]
    [InlineData("1.8.0_392", "1.8.0_392", ToolState.Ok)]
    [InlineData("8.0.402-tem", "1.8.0_392", ToolState.Conflict)]
    [InlineData("11", "1.8.0_392", ToolState.Conflict)]
    [InlineData("1.8", null, ToolState.Ok)]
    [InlineData("8.0.392-tem", null, ToolState.Ok)]
    [InlineData("8.0.39", null, ToolState.Conflict)]
    [InlineData("1.8", "21.0.2", ToolState.Conflict)]
    [InlineData("17.0.9-tem", "17.0.9", ToolState.Ok)]
    public void Java_8_Is_Known_By_Both_Of_Its_Names(string pin, string? release, ToolState state)
    {
        var java = _lab.Program(@"jdk\bin\java.exe", "OpenJDK Platform 8", "8.0.3920.8");
        if (release != null)
        {
            _lab.Write(_lab.PathOf(@"jdk\release"), $"JAVA_VERSION=\"{release}\"\n");
        }

        _lab.Write(".java-version", pin + "\n");
        _lab.Pc = _lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(java)! } };
        _lab.Pin();

        var found = _lab.Checks().Tools(_lab.Id).Tools.Single(t => t.Tool == "java");

        found.State.Should().Be(state);
        found.Version.Should().Be(release ?? "8.0.3920.8", "it is told as the program tells it");
    }

    [Theory]
    [InlineData("20", "20.11.1", true)]
    [InlineData("v20.10.0", "20.11.1", false)]
    [InlineData("lts/iron", "20.11.1", true)]
    [InlineData("lts/jod", "20.11.1", false)]
    [InlineData("^18.12 || >=20", "20.11.1", true)]
    [InlineData("^18.12 || >=21", "20.11.1", false)]
    [InlineData(">= 18 < 20", "20.11.1", false)]
    [InlineData("18 - 20", "20.11.1", true)]
    [InlineData("~20.10.0", "20.11.1", false)]
    [InlineData("20.x", "20.11.1", true)]
    [InlineData(">=3.10,<3.13", "3.12.2", true)]
    [InlineData("~=3.11.4", "3.12.2", false)]
    [InlineData("!=3.12.*", "3.12.2", false)]
    [InlineData("==3.12.*", "3.12.2", true)]
    [InlineData("latest", "20.11.1", null)]
    [InlineData("20", null, null)]
    public void A_Version_Is_Held_Against_What_The_Project_Asks_For(string rule, string? version, bool? fits) => VersionRule.Fits(rule, version).Should().Be(fits);

    [Theory]
    [InlineData("9.0.100", "disable", "9.0.100")]
    [InlineData("9.0.101", "disable", null)]
    [InlineData("9.0.100", "latestPatch", "9.0.112")]
    [InlineData("9.0.100", "patch", "9.0.100")]
    [InlineData("9.0.200", "feature", "9.0.310")]
    [InlineData("9.0.200", "latestPatch", null)]
    [InlineData("8.0.300", "minor", null)]
    [InlineData("8.0.300", "latestMajor", "9.0.310")]
    [InlineData("8.0.300", "major", "9.0.112")]
    [InlineData(null, "latestMajor", "9.0.310")]
    public void The_Sdk_Is_Chosen_As_Dotnet_Does(string? version, string rollForward, string? chosen) =>
        ToolchainDoctor.Choose(new[] { "8.0.204", "9.0.100", "9.0.112", "9.0.310" }, version, rollForward).Should().Be(chosen);

    [Fact]
    public void A_Tool_That_Changed_Since_The_Last_Check_Is_Named_And_Only_The_App_Writes_It_Down()
    {
        _lab.Pc = _lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(_lab.Program(@"a\node.exe", "Node.js", "18.19.0"))! } };
        _lab.Pin();
        _lab.Checks(remember: false).Tools(_lab.Id);
        _lab.Evidence.Of(_lab.Id).Should().BeEmpty("the MCP server only reads");
        _lab.Checks().Tools(_lab.Id).Drift.Should().BeEmpty();
        _lab.Checks().Tools(_lab.Id);
        _lab.Evidence.Of(_lab.Id).Where(r => r.CheckId == "toolchain").Should().ContainSingle("the same result is not written twice");

        _lab.Pc = _lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(_lab.Program(@"b\node.exe", "Node.js", "22.3.0"))! } };
        _lab.Checks(remember: false).Tools(_lab.Id).Drift.Should().Equal(new ToolDrift("node", "18.19.0", "22.3.0"));
    }

    // ------------------------------------------------------------ WF-47

    private void GodotGame(string path)
    {
        _lab.Write("project.godot", "config_version=5\n[application]\nconfig/name=\"Harbor\"\nconfig/features=PackedStringArray(\"4.3\", \"Forward Plus\")\n[editor_plugins]\nenabled=PackedStringArray(\"res://addons/gut/plugin.cfg\")\n");
        _lab.Write("addons/gut/plugin.cfg", "[plugin]\nname=\"Gut\"\n");
        _lab.Write("export_presets.cfg", $"[preset.0]\nname=\"Browser\"\nplatform=\"Web\"\nexport_path=\"{path}\"\nscript_encryption_key=\"hunter2-secret\"\n[preset.0.options]\nvariant/thread_support=false\nkeystore/release_password=\"hunter2-secret\"\n");
    }

    [Fact]
    public void An_Export_Template_That_Is_Not_There_Stops_The_Export_Before_Anything_Long_Runs()
    {
        GodotGame("out/index.html");
        Directory.CreateDirectory(Path.Combine(_lab.Project, "out"));
        var godot = _lab.Program(@"godot\Godot_v4.3-stable_win64.exe", "Godot Engine", "4.3.stable");
        _lab.Pc = _lab.Pc with { Variable = name => name == "GODOT" ? godot : null };
        _lab.Pin();

        var export = _lab.Checks().Tools(_lab.Id).Exports.Single();
        export.State.Should().Be(PreflightState.Stop);
        export.Checks.Where(c => c.State != PreflightState.Ok).Select(c => c.Id).Should().Equal("template");
        export.Checks.Single(c => c.Id == "template").Next.Should().Contain("Manage Export Templates");
        _lab.Evidence.Of(_lab.Id).Single(r => r.CheckId.StartsWith("export:", StringComparison.Ordinal)).Outcome.Should().Be(EvidenceOutcome.Failed);

        // Another version's templates do not help; the right version without this platform's file does not either.
        _lab.Write(_lab.PathOf(@"roaming\Godot\export_templates\4.2.stable\web_nothreads_release.zip"), "x");
        _lab.Write(_lab.PathOf(@"roaming\Godot\export_templates\4.3.stable\web_release.zip"), "x");
        _lab.Checks().Tools(_lab.Id).Exports.Single().State.Should().Be(PreflightState.Stop);

        _lab.Write(_lab.PathOf(@"roaming\Godot\export_templates\4.3.stable\web_nothreads_release.zip"), "x");
        var ready = _lab.Checks().Tools(_lab.Id);
        ready.Exports.Single().State.Should().Be(PreflightState.Ok);
        Directory.CreateDirectory(_lab.PathOf("shared"));
        _lab.Link("shared", _lab.PathOf("shared"));
        _lab.Checks().Tools(_lab.Id).Exports.Single().Should().Match<ExportPreflight>(e => e.State == PreflightState.Ok && e.Checks.Single(c => c.Id == "staging").Detail.Contains("shared is a link"), "a link is said, and stops nothing");
        (JsonSerializer.Serialize(ready) + string.Concat(_lab.Evidence.Of(_lab.Id).Select(r => r.Summary))).Should().NotContain("hunter2");
    }

    [Fact]
    public void An_Export_Stops_Without_Room_Or_Add_Ons_Or_Its_Folder()
    {
        GodotGame("missing/index.html");
        _lab.Write(_lab.PathOf(@"roaming\Godot\export_templates\4.3.stable\web_nothreads_release.zip"), "x");
        _lab.Write("Art/big.bin", new string('x', 200_000));
        File.Delete(Path.Combine(_lab.Project, "addons", "gut", "plugin.cfg"));
        _lab.Free = 100_000;
        _lab.Pin();

        var checks = _lab.Checks().Tools(_lab.Id).Exports.Single().Checks.ToDictionary(c => c.Id, c => c.State);

        checks["packages"].Should().Be(PreflightState.Stop);
        checks["staging"].Should().Be(PreflightState.Stop);
        checks["destination"].Should().Be(PreflightState.Stop);
        checks["template"].Should().Be(PreflightState.Ok);
        checks["editor"].Should().Be(PreflightState.Unknown, "Godot was not found, and that is not the same as fine");

        _lab.Free = null;
        _lab.Checks().Tools(_lab.Id).Exports.Single().Checks.Single(c => c.Id == "staging").State.Should().Be(PreflightState.Unknown);
    }

    [Fact]
    public void A_Preset_That_Names_A_Letter_Stops_When_Another_Drive_Has_It()
    {
        GodotGame("Q:/out/index.html");
        _lab.Pin();
        PreflightCheck Destination(bool remember = true) => _lab.Checks(remember).Tools(_lab.Id).Exports.Single().Checks.Single(c => c.Id == "destination");
        var home = ToolchainLab.Drive(ToolchainLab.Home, "aaaa", "Media A");
        _lab.Drives(home, ToolchainLab.Drive(@"Q:\", "bbbb", "Builds"));
        foreach (var remember in new[] { false, true, true })
        {
            Destination(remember).Should().Match<PreflightCheck>(c => c.State == PreflightState.Unknown && c.Detail.Contains("Builds") && c.Next!.Contains("Choose folder"), "a letter alone does not say which drive is meant");
        }

        _lab.Checks().Tools(_lab.Id).Exports.Single().VolumeId.Should().BeNull();
        _lab.Evidence.Of(_lab.Id).SelectMany(r => r.Inputs).Should().NotContain(i => i.Name == "volume", "nobody confirmed that drive");
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { ExportVolumeId = _lab.Volumes.VolumeIdOf(@"Q:\x"), ExportFolder = "out" });
        Destination().Detail.Should().Contain("does not exist", "the drive is known now, only the folder is missing");

        _lab.Drives(home, ToolchainLab.Drive(@"Q:\", "cccc", "Photos"));
        Destination().Detail.Should().Contain("Builds").And.Contain("Photos");
        Destination().Should().Match<PreflightCheck>(c => c.State == PreflightState.Stop && c.Detail.Contains("a different drive"), "asking twice does not make it right");
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { ExportVolumeId = _lab.Volumes.VolumeIdOf(@"Q:\x"), ExportFolder = "out" });
        Destination().Detail.Should().Contain("does not exist", "the user said this drive is right");
    }

    [Theory]
    [InlineData("1.2.1", "1.3.1", "registry", @"Library\PackageCache\com.unity.mathematics@1.3.1", PreflightState.Ok)]
    [InlineData("1.2.1", "1.3.1", "registry", @"Library\PackageCache\com.unity.mathematics@8017b507cc74", PreflightState.Ok)]
    [InlineData("1.2.1", "file:com.unity.mathematics", "embedded", @"Packages\com.unity.mathematics", PreflightState.Ok)]
    [InlineData("https://example.org/m.git#v1", "https://example.org/m.git#v1", "git", @"Library\PackageCache\com.unity.mathematics@8017b507cc", PreflightState.Ok)]
    [InlineData("1.0.0", "2.0.0", "builtin", null, PreflightState.Ok)]
    [InlineData("1.0.0-pre.4", "1.0.0", "registry", @"Library\PackageCache\com.unity.mathematics@1.0.0", PreflightState.Ok)]
    [InlineData("1.0.0-pre.6", "1.0.0-pre.4", "registry", @"Library\PackageCache\com.unity.mathematics@1.0.0-pre.4", PreflightState.Unknown)]
    [InlineData("1.4.0", "1.3.1", "registry", @"Library\PackageCache\com.unity.mathematics@1.3.1", PreflightState.Unknown)]
    [InlineData("1.2.1", "1.3.1", "registry", @"Library\PackageCache\com.unity.mathematics@1.2.1", PreflightState.Unknown)]
    [InlineData("1.2.1", "1.3.1", "registry", null, PreflightState.Unknown)]
    [InlineData("https://example.org/m.git#v2", "https://example.org/m.git#v1", "git", @"Library\PackageCache\com.unity.mathematics@8017b507cc", PreflightState.Unknown)]
    [InlineData("1.2.1", null, null, @"Library\PackageCache\com.unity.mathematics@1.2.1", PreflightState.Unknown)]
    public void A_Unity_Package_Is_Settled_When_The_Lock_Has_It_And_It_Is_There(string wanted, string? locked, string? source, string? folder, PreflightState state)
    {
        _lab.UnityGame();
        _lab.Write("Packages/manifest.json", $"{{ \"dependencies\": {{ \"com.unity.mathematics\": \"{wanted}\" }} }}");
        _lab.Write("Packages/packages-lock.json", locked == null ? "{ \"dependencies\": { } }" : $"{{ \"dependencies\": {{ \"com.unity.mathematics\": {{ \"version\": \"{locked}\", \"depth\": 0, \"source\": \"{source}\" }} }} }}");
        if (folder != null)
        {
            Directory.CreateDirectory(Path.Combine(_lab.Project, folder));
        }

        _lab.Pin();

        _lab.Checks().Tools(_lab.Id).Exports.Single().Checks.Single(c => c.Id == "packages").State.Should().Be(state);
    }

    [Fact]
    public void A_Unity_Export_Needs_The_Pinned_Editor_Its_Module_And_The_Drive_That_Was_Chosen()
    {
        _lab.UnityGame();
        _lab.Write("Packages/manifest.json", "{ \"dependencies\": { \"com.unity.textmeshpro\": \"3.0.6\", \"com.studio.tools\": \"file:../../tools\", \"com.unity.modules.physics\": \"1.0.0\" } }");
        _lab.Write("Packages/packages-lock.json", "{ \"dependencies\": { \"com.unity.textmeshpro\": { \"version\": \"3.0.6\", \"source\": \"registry\" } } }");
        Directory.CreateDirectory(Path.Combine(_lab.Project, "Library", "PackageCache", "com.unity.textmeshpro@3.0.6"));
        _lab.Program(@"programs\Unity\Hub\Editor\2021.3.45f2\Editor\Unity.exe", "Unity", "2021.3.45f2");
        _lab.Pin();
        _lab.Drives(ToolchainLab.Drive(ToolchainLab.Home, "aaaa", "Media A"), ToolchainLab.Drive(@"Q:\", "bbbb", "Builds"));
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { ExportTarget = "Web", ExportVolumeId = _lab.Volumes.VolumeIdOf(@"Q:\x"), ExportFolder = "out" });

        ExportPreflight Export() => _lab.Checks().Tools(_lab.Id).Exports.Single();
        PreflightState State(string id) => Export().Checks.Single(c => c.Id == id).State;

        State("editor").Should().Be(PreflightState.Stop);
        Export().Checks.Single(c => c.Id == "editor").Detail.Should().Contain("2022.3.10f1").And.Contain("2021.3.45f2");
        State("packages").Should().Be(PreflightState.Stop, "a package on this PC is gone");

        _lab.Program(@"programs\Unity\Hub\Editor\2022.3.10f1\Editor\Unity.exe", "Unity", "2022.3.10f1");
        Directory.CreateDirectory(_lab.PathOf("tools"));
        State("editor").Should().Be(PreflightState.Ok);
        State("packages").Should().Be(PreflightState.Ok);
        State("template").Should().Be(PreflightState.Stop);
        Directory.CreateDirectory(_lab.PathOf(@"programs\Unity\Hub\Editor\2022.3.10f1\Editor\Data\PlaybackEngines\WebGLSupport"));
        Export().State.Should().Be(PreflightState.Ok);

        // The disk is swapped: another one has the letter. The export must not land on it.
        _lab.Drives(ToolchainLab.Drive(ToolchainLab.Home, "aaaa", "Media A"), ToolchainLab.Drive(@"Q:\", "cccc", "Photos"));
        State("destination").Should().Be(PreflightState.Stop);
        Export().Checks.Single(c => c.Id == "destination").Detail.Should().Contain("Builds").And.Contain("Photos");

        // It comes back under another letter and is found there.
        _lab.Drives(ToolchainLab.Drive(ToolchainLab.Home, "aaaa", "Media A"), ToolchainLab.Drive(@"R:\", "bbbb", "Builds"));
        Export().Checks.Single(c => c.Id == "destination").Should().Match<PreflightCheck>(c => c.State == PreflightState.Ok && c.Detail.Contains(@"R:\out"));
    }

    [Fact]
    public void A_Unity_Game_Built_With_Il2Cpp_Needs_Its_Module()
    {
        _lab.UnityGame();
        _lab.Write("ProjectSettings/ProjectSettings.asset", "PlayerSettings:\r\n  productGUID: 1\r\n  scriptingBackend:\r\n    Android: 1\r\n    Standalone: 1\r\n  il2cppCompilerConfiguration: {}\r\n");
        _lab.Program(@"programs\Unity\Hub\Editor\2022.3.10f1\Editor\Unity.exe", "Unity", "2022.3.10f1");
        var module = @"programs\Unity\Hub\Editor\2022.3.10f1\Editor\Data\PlaybackEngines\windowsstandalonesupport\Variations\";
        Directory.CreateDirectory(_lab.PathOf(module + "win64_player_nondevelopment_mono"));
        _lab.Pin();
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { ExportTarget = "Windows" });
        PreflightCheck Template() => _lab.Checks().Tools(_lab.Id).Exports.Single().Checks.Single(c => c.Id == "template");

        Template().Should().Match<PreflightCheck>(c => c.State == PreflightState.Stop && c.Next!.Contains("IL2CPP"));
        Directory.CreateDirectory(_lab.PathOf(module + "win64_player_nondevelopment_il2cpp"));
        Template().State.Should().Be(PreflightState.Ok);
    }

    [Fact]
    public void An_Unreal_Export_Needs_The_Engine_Its_Platform_And_Its_Plugins()
    {
        _lab.Write("Harbor.uproject", "{ \"EngineAssociation\": \"5.4\", \"Plugins\": [ { \"Name\": \"Water\", \"Enabled\": true }, { \"Name\": \"Dock\", \"Enabled\": true }, { \"Name\": \"Off\", \"Enabled\": false } ] }");
        _lab.Write("Plugins/Dock/Dock.uplugin", "{ }");
        _lab.Pin();
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { ExportTarget = "Android" });
        Dictionary<string, PreflightState> States() => _lab.Checks().Tools(_lab.Id).Exports.Single().Checks.ToDictionary(c => c.Id, c => c.State);

        States().Should().Contain("editor", PreflightState.Stop).And.Contain("template", PreflightState.Stop).And.Contain("packages", PreflightState.Unknown);

        const string engine = @"elsewhere\UE_5.4\Engine\";
        _lab.Write(_lab.PathOf(engine + @"Build\Build.version"), "{ \"MajorVersion\": 5, \"MinorVersion\": 4, \"PatchVersion\": 4 }");
        _lab.Write(_lab.PathOf(engine + @"Build\InstalledBuild.txt"), "x");
        _lab.Write(_lab.PathOf(@"programdata\Epic\UnrealEngineLauncher\LauncherInstalled.dat"), JsonSerializer.Serialize(new { InstallationList = new[] { new { AppName = "UE_5.4", InstallLocation = _lab.PathOf(@"elsewhere\UE_5.4") } } }));
        States().Should().Contain("editor", PreflightState.Ok).And.Contain("template", PreflightState.Stop).And.Contain("packages", PreflightState.Stop);

        _lab.Write(_lab.PathOf(engine + @"Binaries\Android\UnrealGame-Android-Shipping.target"), "x");
        _lab.Write(_lab.PathOf(engine + @"Plugins\Runtime\Water\Water.uplugin"), "{ }");
        States().Should().Contain("template", PreflightState.Ok).And.Contain("packages", PreflightState.Ok);
    }

    private string[] Started() => Directory.GetFiles(_lab.PathOf("."), "*.started", SearchOption.AllDirectories);
}
