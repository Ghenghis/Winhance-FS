using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Xunit;

namespace Winhance.Tests.Agent.Toolchain;

/// <summary>Agent contract WF-42 to WF-45, WF-48 and WF-49: gates, replays, assets, performance, the app and feedback.</summary>
public sealed class ToolchainGateTests : IDisposable
{
    private static readonly string[] AllGates = { "Input", "Controls", "Camera", "Geometry", "Collision", "Physics", "GameLoop" };

    private readonly ToolchainLab _lab = new();

    public void Dispose() => _lab.Dispose();

    private GateSummary Gates() => _lab.Checks().Gates(_lab.Id);

    private void Decide(FeedbackState decision, params string[] about)
    {
        var item = _lab.Feedback.Add(_lab.Id, "Look at this", about, Array.Empty<string>());
        _lab.Now += TimeSpan.FromMinutes(1);
        _lab.Feedback.Decide(_lab.Id, item.Id, decision, string.Empty, Gates().Gates.ToDictionary(g => g.Id, g => g.Evidence));
    }

    // ------------------------------------------------------------ WF-43, WF-49

    [Theory]
    [InlineData("CASE-33", false, null, "hold_art")]
    [InlineData("CASE-34", true, null, "provisional_continue")]
    [InlineData("CASE-35", true, FeedbackState.Accepted, "continue")]
    [InlineData("CASE-36", true, FeedbackState.Changes, "reopen_affected")]
    public void The_Gates_Follow_The_Kits_Cases(string kitCase, bool collision, FeedbackState? review, string expected)
    {
        _lab.UnityGame(AllGates.Where(g => collision || g != "Collision").ToArray());
        _lab.Pin();
        if (review == null)
        {
            _lab.Feedback.Add(_lab.Id, "Is this fine?", GateChecks.Ids, Array.Empty<string>());
        }
        else
        {
            Decide(review.Value, review == FeedbackState.Accepted ? GateChecks.Ids.ToArray() : new[] { "collision" });
        }

        Gates().Decision.Decision.Should().Be(expected, kitCase);
    }

    [Fact]
    public void A_Missing_Collision_Test_Holds_The_Looks_While_Other_Work_Goes_On()
    {
        _lab.UnityGame(AllGates.Where(g => g != "Collision").ToArray());
        _lab.Pin();
        Decide(FeedbackState.Accepted, GateChecks.Ids.ToArray());

        var summary = Gates();

        summary.Gates.Single(g => g.Id == "collision").State.Should().Be(GateState.Missing);
        summary.Gates.Where(g => g.Id != "collision").Should().OnlyContain(g => g.State == GateState.Passed && g.ReceiptId != null);
        summary.Decision.Decision.Should().Be("hold_art", "a yes does not make a missing gate pass");
        summary.Decision.Allows(GateChecks.Polish).Should().BeFalse();
        summary.Decision.Allows("audio").Should().BeTrue();
        _lab.Evidence.Of(_lab.Id).Select(r => r.CheckId).Should().Contain("gate:physics").And.NotContain("gate:collision");

        _lab.Results(ToolchainLab.Later, "Input", "Controls", "Camera", "Geometry", "!Collision", "Physics", "GameLoop");
        Gates().Gates.Single(g => g.Id == "collision").State.Should().Be(GateState.Failed);
        _lab.Evidence.Of(_lab.Id).First(r => r.CheckId == "gate:collision").Outcome.Should().Be(EvidenceOutcome.Failed);
    }

    [Theory]
    [InlineData("godot")]
    [InlineData("unreal")]
    public void Godot_And_Unreal_Results_Are_Read_Too(string engine)
    {
        if (engine == "godot")
        {
            _lab.Write("project.godot", "config/features=PackedStringArray(\"4.3\")\n");
            _lab.Write("test/unit/test_collision.gd", "extends GutTest\nvar floor = preload(\"res://floor.gd\")\n");
            _lab.Write("floor.gd", "extends Node\n");
            _lab.Write("test_results.xml", "<testsuites name=\"GutTests\"><testsuite name=\"res://test/unit/test_collision.gd\"><testcase name=\"test_floor_stops_player\" status=\"pass\" classname=\"res://test/unit/test_collision.gd\"/></testsuite>"
                + "<testsuite name=\"res://test/unit/test_camera.gd\"><testcase name=\"test_follow\" classname=\"res://test/unit/test_camera.gd\"><failure message=\"x\"/></testcase><testcase name=\"test_zoom\"><skipped/></testcase></testsuite></testsuites>", ToolchainLab.Tested);
        }
        else
        {
            _lab.Write("Harbor.uproject", "{ \"EngineAssociation\": \"5.4\" }");
            _lab.Write("Source/Harbor/CollisionTest.cpp", "#include \"Floor.h\"\nIMPLEMENT_SIMPLE_AUTOMATION_TEST(FFloor, \"Harbor.Collision.Floor\", EAutomationTestFlags::EditorContext)\n");
            _lab.Write("Source/Harbor/Floor.h", "class HARBOR_API AFloor {};");
            _lab.Write("Saved/Automation/index.json", "\uFEFF{ \"reportCreatedOn\": \"" + ToolchainLab.Tested.ToString("yyyy.MM.dd-HH.mm.ss") + "\", \"tests\": [ { \"fullTestPath\": \"Harbor.Collision.Floor\", \"state\": \"Success\" }, { \"fullTestPath\": \"Harbor.Camera.Follow\", \"state\": \"InProcess\" } ] }", ToolchainLab.Later);
        }

        _lab.Pin();
        var gates = Gates().Gates.ToDictionary(g => g.Id, g => g.State);
        gates["collision"].Should().Be(GateState.Passed);
        gates["camera"].Should().Be(GateState.Failed, "it failed, or never finished");
        gates["physics"].Should().Be(GateState.Missing);

        _lab.Write(engine == "godot" ? "floor.gd" : "Source/Harbor/Floor.h", "changed", ToolchainLab.Later);
        Gates().Gates.Single(g => g.Id == "collision").Should().Match<GateResult>(g => g.State == GateState.Stale && g.Changed.Single().Contains("loor."));
    }

    [Fact]
    public void A_Result_That_Is_Damaged_Skipped_Or_Older_Than_The_Code_Passes_Nothing()
    {
        _lab.UnityGame(AllGates);
        _lab.Pin();
        _lab.Write("Assets/Scripts/Ground.cs", "public class Ground { int friction; }", ToolchainLab.Later);
        var stale = Gates();
        stale.Gates.Where(g => g.State == GateState.Stale).Select(g => g.Id).Should().Equal(new[] { "input", "controls", "geometry", "collision", "physics", "loop" }, "the camera does not use the ground");
        stale.Decision.Decision.Should().Be("hold_art");

        // The same content under a newer date is no change, once it is known what was tested.
        _lab.Results(ToolchainLab.Later.AddMinutes(5), AllGates);
        Gates().Decision.Decision.Should().Be("provisional_continue");
        File.SetLastWriteTimeUtc(Path.Combine(_lab.Project, "Assets", "Scripts", "Ground.cs"), DateTime.UtcNow);
        Gates().Decision.Decision.Should().Be("provisional_continue");

        var results = Path.Combine(_lab.Project, "TestResults", "results.xml");
        var text = File.ReadAllText(results);
        _lab.Write("TestResults/results.xml", text.Replace("Passed", "Skipped", StringComparison.Ordinal), DateTime.UtcNow);
        Gates().Gates.Should().OnlyContain(g => g.State == GateState.Missing);
        _lab.Write("TestResults/results.xml", text[..^20], DateTime.UtcNow);
        var damaged = Gates();
        damaged.Gates.Should().OnlyContain(g => g.State == GateState.Missing);
        damaged.Notes.Should().ContainSingle(n => n.Contains("results.xml"));
    }

    [Fact]
    public void Silence_Never_Approves_And_Later_Feedback_Opens_Only_What_It_Is_About()
    {
        _lab.UnityGame(AllGates);
        _lab.Pin();
        var asked = _lab.Feedback.Add(_lab.Id, "Does the jump feel right?", new[] { "controls", "physics" }, new[] { @"C:\shots\jump.png" });

        // Work goes on for a year without a word.
        _lab.Feedback.ContinueMeanwhile(_lab.Id, asked.Id)!.State.Should().Be(FeedbackState.Pending);
        _lab.Now += TimeSpan.FromDays(365);
        var waiting = Gates();
        waiting.Decision.Decision.Should().Be("provisional_continue");
        waiting.Gates.Should().OnlyContain(g => g.Review == FeedbackState.Pending);
        waiting.Feedback.Single().ContinuedUtc.Should().NotBeNull();

        Decide(FeedbackState.Accepted, GateChecks.Ids.ToArray());
        Gates().Decision.Decision.Should().Be("continue");

        _lab.Now += TimeSpan.FromMinutes(1);
        _lab.Feedback.Decide(_lab.Id, asked.Id, FeedbackState.Changes, "Too floaty", Gates().Gates.ToDictionary(g => g.Id, g => g.Evidence));
        var reopened = Gates();
        reopened.Decision.Decision.Should().Be("reopen_affected");
        reopened.Decision.Reopened.Should().Equal("controls", "physics");
        reopened.Gates.Where(g => g.Review == FeedbackState.Accepted).Select(g => g.Id).Should().Equal("input", "camera", "geometry", "collision", "loop");

        // Running the same tests on the same files answers nothing; new work, tested, waits for a new word.
        _lab.Results(ToolchainLab.Later, AllGates);
        Gates().Decision.Reopened.Should().Equal("controls", "physics");
        _lab.Write("Assets/Scripts/PlayerController.cs", "public class PlayerController { float gravity = 30; }", ToolchainLab.Later);
        _lab.Results(ToolchainLab.Later.AddMinutes(10), AllGates);
        Gates().Gates.Single(g => g.Id == "controls").Review.Should().Be(FeedbackState.Pending);

        _lab.Feedback.Invoking(f => f.Decide(_lab.Id, asked.Id, FeedbackState.Pending, string.Empty, new Dictionary<string, string>())).Should().Throw<ArgumentException>();
        _lab.Feedback.Invoking(f => f.Add(_lab.Id, "x", new[] { "everything" }, Array.Empty<string>())).Should().Throw<ArgumentException>();
        _lab.Feedback.Remove(_lab.Id, "fbk-..\\..\\x").Should().BeFalse();
    }

    // ------------------------------------------------------------ WF-44

    private void Replay(string name, string controller, string end = "end-1", string? extra = null) => _lab.Write($"Replays/{name}.replay.json",
        $"{{ \"name\": \"{name}\", \"engine\": \"Unity 2022.3.10f1\", \"build\": \"b12\", \"seed\": 42, \"stepMs\": 16.6, \"controllers\": [\"{controller}\"], \"gates\": [\"controls\"], \"endState\": \"end-1\", "
        + $"\"samples\": [\"{name}.png\", \"../../outside.png\"], \"inputs\": [ {{ \"t\": 0, \"a\": \"move\", \"v\": 1 }}, {{ \"t\": 480, \"a\": \"jump\" }} ], {extra} \"played\": {{ \"endState\": \"{end}\", \"atUtc\": \"{ToolchainLab.Tested:yyyy-MM-ddTHH:mm:ssZ}\" }} }}",
        ToolchainLab.Tested);

    [Fact]
    public void A_Changed_Controller_Puts_Only_Its_Own_Replays_Gates_And_Comparisons_Out_Of_Date()
    {
        _lab.UnityGame(AllGates);
        Replay("lap", "PlayerController");
        Replay("menu", "Assets/Scripts/MenuScreen.cs");
        _lab.Write("Replays/lap.png", "picture");
        foreach (var replay in new[] { "lap", "menu" })
        {
            Run($"{replay}-1", ToolchainLab.Long, replay: replay, route: replay);
            Run($"{replay}-2", ToolchainLab.Tested, replay: replay, route: replay);
        }

        _lab.Pin();
        var before = Gates();
        before.Replays.Should().OnlyContain(r => r.State == ReplayState.Valid && r.Seed == 42 && r.Inputs == 2 && r.DurationMs == 480);
        before.Replays.Single(r => r.Name == "lap").Samples.Should().Equal("Replays/lap.png");

        _lab.Write("Assets/Scripts/PlayerController.cs", "public class PlayerController { float speed = 9; }", ToolchainLab.Later);
        var after = Gates();

        after.Replays.Single(r => r.Name == "lap").Should().Match<ReplayResult>(r => r.State == ReplayState.Stale && r.Changed.Single() == "Assets/Scripts/PlayerController.cs");
        after.Replays.Single(r => r.Name == "menu").State.Should().Be(ReplayState.Valid);
        after.Gates.Where(g => g.State == GateState.Stale).Select(g => g.Id).Should().Equal("controls");
        _lab.Checks().Compare(_lab.Id, "perf/lap-1.perf.json", "perf/lap-2.perf.json").Verdict.Should().Be("stale");
        _lab.Checks().Compare(_lab.Id, "perf/menu-1.perf.json", "perf/menu-2.perf.json").Verdict.Should().Be("pass");
    }

    [Fact]
    public void A_Replay_That_Cannot_Repeat_Or_Ends_Differently_Proves_Nothing()
    {
        _lab.UnityGame();
        Replay("differs", "PlayerController", end: "end-2");
        Replay("gone", "OldController");
        _lab.Write("Replays/loose.replay.json", "{ \"engine\": \"Unity 2022.3.10f1\", \"build\": \"b\", \"stepMs\": 16, \"endState\": \"x\", \"controllers\": [\"PlayerController\"], \"inputs\": [ { \"t\": 0 } ] }");
        _lab.Write("Replays/mixed.replay.json", "{ \"engine\": \"Unity 2022.3.10f1\", \"build\": \"b\", \"seed\": 1, \"stepMs\": 16, \"endState\": \"x\", \"controllers\": [\"PlayerController\"], \"inputs\": [ { \"t\": 9 }, { \"t\": 3 } ] }");
        _lab.Write("Replays/vague.replay.json", "{ \"engine\": \"Unity 2022.3.10f1\", \"build\": \"b\", \"seed\": 1.5, \"stepMs\": 16, \"endState\": \"x\", \"controllers\": [\"PlayerController\"], \"inputs\": [ { \"t\": 0 } ] }");
        _lab.Write("Replays/half.replay.json", "{ \"engine\": ");
        _lab.Pin();

        var replays = Gates().Replays.ToDictionary(r => r.Name);

        replays["differs"].State.Should().Be(ReplayState.Failed);
        replays["gone"].State.Should().Be(ReplayState.Stale);
        replays["loose"].Should().Match<ReplayResult>(r => r.State == ReplayState.Unusable && r.Reason.Contains("seed"));
        replays["vague"].State.Should().Be(ReplayState.Unusable, "half a seed is no seed");
        replays["mixed"].Reason.Should().Contain("order");
        replays["half"].State.Should().Be(ReplayState.Unusable);

        _lab.Write("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.1f1\n");
        Gates().Replays.Single(r => r.Name == "differs").Should().Match<ReplayResult>(r => r.State == ReplayState.Stale && r.Changed.Contains("the engine version"));
    }

    // ------------------------------------------------------------ WF-45

    [Fact]
    public void A_Custom_Texture_That_Is_Used_Stays_Protected_Inside_A_Cache_Folder()
    {
        const string skin = "0123456789abcdef0123456789abcdef";
        _lab.UnityGame();
        _lab.Write("Assets/Cache/skin.png", "custom paint");
        _lab.Write("Assets/Cache/skin.png.meta", $"fileFormatVersion: 2\nguid: {skin}\n");
        _lab.Write("Assets/Level.unity", $"%YAML 1.1\nm_Texture: {{fileID: 2800000, guid: {skin}, type: 3}}\n");
        _lab.Write("Assets/Art/rock.png", "rock");
        _lab.Write("Assets/Cache/rock copy.png", "rock");
        _lab.Write("Library/baked/sky.png", "nobody knows where this is from");
        _lab.Pin();

        AssetRecord Asset(string file) => Gates().Assets.Assets.Single(a => a.File == file);

        Asset("Assets/Cache/skin.png").Should().Match<AssetRecord>(a => a.InCache && a.Protected && a.UsedBy.Single() == "Assets/Level.unity" && a.ProtectedBecause.Contains("Level.unity"));
        Asset("Assets/Cache/rock copy.png").Should().Match<AssetRecord>(a => !a.Protected && a.ProtectedBecause.Contains("Assets/Art/rock.png"));
        Asset("Library/baked/sky.png").Protected.Should().BeTrue("nothing proves it can be made again");

        // Names with brackets, blanks and apostrophes, in code, styles and materials.
        _lab.Write("tmp/Bob's rock (1).png", "one");
        _lab.Write("tmp/paper.png", "two");
        _lab.Write("tmp/bark.png", "three");
        _lab.Write("Assets/Load.cs", "class Load { string a = \"tmp/Bob's rock (1).png\"; }");
        _lab.Write("ui/page.css", "body { background: url(/tmp/paper.png) }");
        _lab.Write("tmp/tree.mtl", "newmtl Bark\nmap_Kd -s 1 1 1 bark.png\n");
        Gates().Assets.Assets.Where(a => a.File.StartsWith("tmp/", StringComparison.Ordinal)).Select(a => a.UsedBy.Single()).Should().BeEquivalentTo("Assets/Load.cs", "ui/page.css", "tmp/tree.mtl");

        // A scene that cannot be read may use anything, so then nothing in a cache is spare.
        _lab.Write("Assets/Other.unity", "\0\0binary");
        Gates().Assets.Complete.Should().BeFalse();
        Asset("Assets/Cache/rock copy.png").Protected.Should().BeTrue();
    }

    [Fact]
    public void An_Assets_Source_Licence_And_Later_Changes_Are_Told()
    {
        _lab.UnityGame();
        _lab.Write("LICENSE", "The project's own licence");
        _lab.Write("Assets/Music/theme.ogg", "la la");
        _lab.Write("Assets/Pack/CREDITS.txt", "By others");
        _lab.Write("Assets/Pack/Models/tree.fbx", "tree");
        _lab.Write("Assets/Pack/Models/tree.fbx.meta", "guid: ffffffffffffffffffffffffffffffff\nAssetOrigin:\n  packageName: Low Poly Trees\n");
        _lab.Write("Assets/ship.glb", "ship");
        _lab.Write("Assets/ship.glb.license", "SPDX-FileCopyrightText: 2025 Ada\nSPDX-License-Identifier: CC-BY-4.0\n");
        var web = _lab.Write("Assets/web.png", "web");
        File.WriteAllText(web + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://cdn.example.org/a.png?token=hunter2\r\n");
        _lab.Pin();
        _lab.Setups.Record(_lab.Id, _lab.Project, new AssetNote("Assets/Music/theme.ogg", "Made by me", "own", "cut to 30 s", null));

        var assets = Gates().Assets.Assets.ToDictionary(a => a.File);

        assets["Assets/Music/theme.ogg"].Should().Match<AssetRecord>(a => a.Source == "Made by me" && a.Licence == "own" && a.Changes == "cut to 30 s" && a.Kind == "sound");
        assets["Assets/Pack/Models/tree.fbx"].Should().Match<AssetRecord>(a => a.Source == "Unity Asset Store: Low Poly Trees" && a.Licence == "See Assets/Pack/CREDITS.txt");
        assets["Assets/ship.glb"].Should().Match<AssetRecord>(a => a.Source == "Copyright 2025 Ada" && a.Licence == "CC-BY-4.0");
        assets["Assets/web.png"].Should().Match<AssetRecord>(a => a.Source == "Downloaded from cdn.example.org" && a.Licence == null);

        _lab.Write("Assets/Music/theme.ogg", "la la la");
        Gates().Assets.Assets.Single(a => a.Kind == "sound").Changes.Should().Contain("changed since this was recorded");
    }

    // ------------------------------------------------------------ WF-48

    private void Run(string name, DateTime at, double frame = 10, string? gpu = "RTX 4070", string? route = "harbor", double? memory = 900, int frames = 200, string? replay = null) => _lab.Write(
        $"perf/{name}.perf.json",
        $"{{ \"capturedUtc\": \"{at:yyyy-MM-ddTHH:mm:ssZ}\", \"machine\": {{ {(gpu == null ? string.Empty : $"\"gpu\": \"{gpu}\"")} }}, {(route == null ? string.Empty : $"\"route\": \"{route}\", ")}{(replay == null ? string.Empty : $"\"replay\": \"{replay}\", ")}{(memory == null ? string.Empty : $"\"peakMemoryMb\": {memory}, ")}\"stallsMs\": [5], "
        + $"\"frameTimesMs\": [{string.Join(',', Enumerable.Range(0, frames).Select(i => (frame + (i % 10 == 0 ? 2 : 0)).ToString(System.Globalization.CultureInfo.InvariantCulture)))}] }}",
        at);

    [Theory]
    [InlineData(10.0, "RTX 4070", "harbor", 900.0, 200, "pass")]
    [InlineData(12.0, "RTX 4070", "harbor", 900.0, 200, "regression")]
    [InlineData(10.0, "RTX 4070", "harbor", 1300.0, 200, "regression")]
    [InlineData(8.0, "RTX 5090", "harbor", 900.0, 200, "incomparable")]
    [InlineData(8.0, "RTX 4070", "tunnel", 900.0, 200, "incomparable")]
    [InlineData(8.0, null, "harbor", 900.0, 200, "incomparable")]
    [InlineData(8.0, "RTX 4070", "harbor", 900.0, 30, "incomparable")]
    [InlineData(10.0, "RTX 4070", "harbor", null, 200, "partial")]
    public void Another_Graphics_Card_Or_Route_Is_Incomparable_And_Never_A_Pass(double frame, string? gpu, string? route, double? memory, int frames, string verdict)
    {
        _lab.UnityGame();
        Run("before", ToolchainLab.Long);
        Run("after", ToolchainLab.Tested, frame, gpu, route, memory, frames);
        _lab.Pin();

        var result = Gates().Performance;

        result.Verdict.Should().Be(verdict);
        result.Metrics.Should().HaveCount(verdict == "incomparable" ? 0 : memory == null ? 4 : 5);
        _lab.Evidence.Of(_lab.Id).Single(r => r.CheckId.StartsWith("perf:", StringComparison.Ordinal)).Outcome.Should().Be(verdict switch { "pass" => EvidenceOutcome.Passed, "regression" => EvidenceOutcome.Failed, _ => EvidenceOutcome.Partial });
    }

    [Fact]
    public void New_Runs_Are_Held_Against_The_Baseline_And_A_Bare_Csv_Is_Not_Trusted()
    {
        _lab.UnityGame();
        Run("first", ToolchainLab.Long.AddMinutes(-9), 10);
        Run("second", ToolchainLab.Long, 10.4);
        Run("third", ToolchainLab.Tested, 10.8);
        _lab.Pin();
        Gates().Performance.Should().Match<PerformanceComparison>(p => p.Verdict == "pass" && p.Before!.Name == "second");
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { PerformanceBaseline = "perf/first.perf.json" });
        Gates().Performance.Should().Match<PerformanceComparison>(p => p.Verdict == "regression" && p.Before!.Name == "first", "small steps add up");

        _lab.Write("perf/presentmon.csv", "Application,ProcessID,MsBetweenPresents\n" + string.Concat(Enumerable.Repeat("game.exe,1,5.0\n", 300)), ToolchainLab.Later);
        Gates().Performance.Should().Match<PerformanceComparison>(p => p.Verdict == "incomparable" && p.After!.Frames == 300 && p.Reasons.Count >= 2);
    }

    // ------------------------------------------------------------ WF-42

    [Fact]
    public void An_App_That_Opened_And_Then_Crashed_Fails_Even_With_A_Screenshot()
    {
        var exe = _lab.PathOf(@"build\Game.exe");
        _lab.Write(exe, "program", ToolchainLab.Long);
        _lab.Write(_lab.PathOf(@"build\Game_Data\app.info"), "Studio\nHarbor", ToolchainLab.Long);
        _lab.UnityGame();
        _lab.Pin();
        Gates().App.State.Should().Be("not_set_up");
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { AppExe = exe, AppVolumeId = _lab.Volumes.VolumeIdOf(exe), AppSamples = _lab.PathOf("shots") });
        Gates().App.Should().Match<AppSmokeResult>(a => a.State == "unknown" && !a.Launched);

        var log = _lab.Write(_lab.PathOf(@"home\AppData\LocalLow\Studio\Harbor\Player.log"), "Initialize engine version\nERROR: no gamepad\n", ToolchainLab.Tested);
        Gates().App.Should().Match<AppSmokeResult>(a => a.State == "unknown" && a.Launched && !a.WindowSeen && a.LogErrors == 1);
        _lab.Write(_lab.PathOf(@"shots\menu.png"), "picture", ToolchainLab.Tested);
        Gates().App.State.Should().Be("passed");

        _lab.Records!.Add(new AppCrash(ToolchainLab.Later, "crash", "Game.exe", "c0000005"));
        var crashed = Gates().App;
        crashed.Should().Match<AppSmokeResult>(a => a.State == "failed" && a.Launched && a.WindowSeen && a.Screenshots == 1);
        _lab.Evidence.Of(_lab.Id).First(r => r.CheckId == "app-smoke").Outcome.Should().Be(EvidenceOutcome.Failed);

        _lab.Records = null;
        Gates().App.State.Should().Be("unknown", "without Windows' records a crash cannot be ruled out");
        File.AppendAllText(log, "Crash!!!\n");
        Gates().App.State.Should().Be("failed");

        // A new build starts afresh: the old crash, log and picture say nothing about it.
        _lab.Records = new() { new AppCrash(ToolchainLab.Later, "crash", "Game.exe", "c0000005") };
        File.SetLastWriteTimeUtc(exe, DateTime.UtcNow.AddMinutes(1));
        Gates().App.Should().Match<AppSmokeResult>(a => a.State == "unknown" && !a.Launched);
    }

    [Fact]
    public void Windows_Crash_Reports_Are_Read_For_This_Program_Only()
    {
        const string exe = @"C:\Games\Harbor\Game.exe";
        string Report(string path, string kind) => $"Version=1\r\nEventType={kind}\r\nEventTime={ToolchainLab.Later.ToFileTimeUtc()}\r\nSig[0].Name=Application Name\r\nSig[0].Value=Game.exe\r\nSig[3].Name=Fault Module Name\r\nSig[3].Value=physics.dll\r\nSig[6].Name=Exception Code\r\nSig[6].Value=c0000005\r\nAppPath={path}\r\n";
        void Put(string folder, string text)
        {
            Directory.CreateDirectory(_lab.PathOf(folder));
            File.WriteAllText(Path.Combine(_lab.PathOf(folder), "Report.wer"), text, System.Text.Encoding.Unicode);
        }

        Put(@"wer\ReportArchive\AppCrash_Game.exe_1", Report(exe, "APPCRASH"));
        Put(@"wer\ReportArchive\AppCrash_Game.exe_2", Report(@"D:\Other\Game.exe", "APPCRASH"));
        Put(@"wer\ReportQueue\Critical_Game.exe_3", Report(exe, "AppHangB1"));
        Put(@"wer\ReportQueue\Kernel_4", "EventType=LiveKernelEvent\r\n");
        var runs = new SystemAppRuns(new[] { _lab.PathOf("wer") }, readLog: false);

        var crashes = runs.Crashes(exe, ToolchainLab.Long)!;

        crashes.Select(c => c.Kind).Should().BeEquivalentTo("crash", "hang");
        crashes.Single(c => c.Kind == "crash").Should().Match<AppCrash>(c => c.Module == "physics.dll" && c.Code == "c0000005");
        runs.Crashes(exe, DateTime.UtcNow).Should().BeEmpty();
        new SystemAppRuns(new[] { _lab.PathOf("none") }, readLog: false).Crashes(exe, ToolchainLab.Long).Should().BeNull("nothing could be read");
        new SystemAppRuns(Array.Empty<string>(), readLog: true).Crashes(exe, ToolchainLab.Long).Should().BeEmpty("the Application log can be read, and this program never ran");
        SystemAppRuns.Crash(1000, new[] { "Game.exe", "1.0", "0", "ntdll.dll", "10", "0", "c0000374", "0", "1a", "0", exe }, exe, ToolchainLab.Later)!.Module.Should().Be("ntdll.dll");
        runs.Running(Environment.ProcessPath!).Should().NotBeEmpty("this test is running");
    }

    // ------------------------------------------------------------ Edges

    [Fact]
    public void A_Drive_Removed_During_A_Check_Leaves_No_Result_And_No_Receipt()
    {
        _lab.UnityGame(AllGates);
        _lab.Write(_lab.PathOf(@"build\Game.exe"), "program", ToolchainLab.Long);
        _lab.Pin();
        _lab.Setups.Save(new ProjectSetup(_lab.Id) { AppExe = _lab.PathOf(@"build\Game.exe") });
        _lab.OnCrashes = () => _lab.Drives(ToolchainLab.Drive(ToolchainLab.Home, "bbbb", "Media B"));

        _lab.Invoking(l => l.Checks().Gates(l.Id)).Should().Throw<DirectoryNotFoundException>();
        _lab.Evidence.Of(_lab.Id).Should().BeEmpty();
        _lab.Invoking(l => l.Checks().Gates(l.Id)).Should().Throw<InvalidOperationException>().WithMessage("*not connected*");
        _lab.Invoking(l => l.Checks().Tools("prj-none")).Should().Throw<InvalidOperationException>();

        using var stop = new CancellationTokenSource();
        stop.Cancel();
        _lab.OnCrashes = null;
        _lab.Drives(ToolchainLab.Drive(ToolchainLab.Home, "aaaa", "Media A"));
        _lab.Invoking(l => l.Checks().Gates(l.Id, stop.Token)).Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public void A_Project_That_Is_No_Game_Has_No_Gates_And_Links_Are_Not_Followed()
    {
        _lab.Write("package.json", "{ }");
        _lab.Write("logo.png", "logo");
        Directory.CreateDirectory(_lab.PathOf("elsewhere"));
        File.WriteAllText(_lab.PathOf(@"elsewhere\private.png"), "private");
        _lab.Link("linked", _lab.PathOf("elsewhere"));
        _lab.Pin();

        var summary = Gates();

        summary.Decision.Decision.Should().Be("not_a_game");
        summary.Gates.Should().BeEmpty();
        summary.Assets.Assets.Select(a => a.File).Should().Equal("logo.png");
    }
}
