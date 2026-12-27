using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Evidence;
using Winhance.Tests.Agent.Toolchain;
using Xunit;

namespace Winhance.Tests.Agent.Acceptance;

/// <summary>
/// The acceptance texts of evidence, shared jobs, the read budget, app checks and exports on the services the app and the
/// MCP server really register. Each provider stands for a program of its own; only the drives, the USB links, Windows'
/// logs and its list of processes are made up.
/// </summary>
public sealed class AcceptanceBTests : IDisposable
{
    private readonly SharedPc _pc = new();
    private readonly ServiceProvider _app;
    private readonly ServiceProvider _assistant;

    public AcceptanceBTests()
    {
        _app = _pc.Program(inApp: true);
        _assistant = _pc.Program(inApp: false);
    }

    public void Dispose()
    {
        _app.GetRequiredService<IReadBudget>().Limits = new ReadingLimits();
        _app.Dispose();
        _assistant.Dispose();
        _pc.Dispose();
    }

    private static T Of<T>(IServiceProvider program)
        where T : notnull => program.GetRequiredService<T>();

    private string Pin(string folder) => Of<IVolumeIdentityService>(_app).Pin(folder).Id;

    private Task<EvidenceDecision> Ask(string project, string check) => Of<IEvidenceChecks>(_assistant).LookAsync(project, check);

    // ------------------------------------------------------------ WF-05

    [Fact]
    public async Task WF_05_Gates_And_Evidence_Tell_The_Same_Whatever_Changes()
    {
        using var lab = new ToolchainLab();
        lab.UnityGame("Physics", "Camera");
        lab.Write("Assets/Scripts/Ground.cs", "public partial class Ground { }");
        lab.Write("README.md", "Harbor");
        var id = Pin(lab.Project);
        Of<IProjectChecks>(_app).Gates(id).Gates.Single(g => g.Id == "physics").State.Should().Be(GateState.Passed);

        async Task Tells(string gate, GateState state, string decision, string because)
        {
            Of<IProjectChecks>(_assistant).Gates(id).Gates.Single(g => g.Id == gate).State.Should().Be(state, because);
            (await Ask(id, "gate:" + gate)).Decision.Should().Be(decision, because);
        }

        await Tells("physics", GateState.Passed, "reuse", "nothing changed");
        lab.Write("README.md", "Harbor, edited", ToolchainLab.Later);
        lab.Write("Assets/Scripts/Unrelated.cs", "public class Unrelated { }", ToolchainLab.Later);
        await Tells("physics", GateState.Passed, "reuse", "neither the README nor a script nothing uses is part of the test");

        var walls = lab.Write("Assets/Scripts/Ground.Walls.cs", "public partial class Ground { int walls; }", ToolchainLab.Later);
        await Tells("physics", GateState.Stale, "rerun_affected", "the ground has a part that was never tested, though no tested file changed");
        await Tells("camera", GateState.Passed, "reuse", "the camera does not use the ground");
        File.Delete(walls);
        await Tells("physics", GateState.Passed, "reuse", "it is what was tested again");

        lab.Write("Assets/Scripts/Ground.cs", "public partial class Ground { public float friction; }", ToolchainLab.Later);
        await Tells("physics", GateState.Stale, "rerun_affected", "the collider itself was edited");
        (await Ask(id, "gate:physics")).InvalidatedBy.Should().Equal("file:Assets/Scripts/Ground.cs");

        var camera = Of<IEvidenceStore>(_app).Of(id).First(r => r.CheckId == "gate:camera");
        Of<IEvidenceStore>(_app).Record(camera with { Inputs = camera.Inputs.Select(i => i.Name == "policy" ? i with { Fingerprint = "0" } : i).ToList() });
        await Tells("camera", GateState.Stale, "rerun_affected", "it was judged by the rules of an older Winhance");
    }

    [Fact]
    public async Task WF_05_A_Very_Large_File_Is_Compared_As_It_Was_Recorded()
    {
        var game = _pc.Folder("Huge");
        var file = Path.Combine(game, "world.fbx");
        using (var stream = File.Create(file))
        {
            stream.SetLength(257L << 20);
        }

        var id = Pin(game);
        var at = DateTime.UtcNow;
        Of<IEvidenceStore>(_app).Record(new EvidenceReceipt("rcp-huge", id, "gate:geometry", EvidenceOutcome.Passed, new[] { new EvidenceInput("file:world.fbx", ProjectFiles.Fingerprint(file)!) }, at, at));

        (await Ask(id, "gate:geometry")).Decision.Should().Be("reuse");
        using (var stream = File.OpenWrite(file))
        {
            stream.WriteByte(1);
        }

        (await Ask(id, "gate:geometry")).InvalidatedBy.Should().Equal("file:world.fbx");
    }

    [Fact]
    public async Task WF_39_A_Tool_Check_Ends_When_The_Project_Asks_For_Another_Version()
    {
        using var lab = new ToolchainLab();
        lab.Pc = lab.Pc with { PathEntries = new[] { Path.GetDirectoryName(lab.Program(@"new\node.exe", "Node.js", "20.11.1"))! } };
        lab.Write(".nvmrc", "v20\n");
        lab.Pin();
        lab.Checks().Tools(lab.Id).Tools.Single().State.Should().Be(ToolState.Ok);
        using var jobs = new AgentJobs();
        var checks = new EvidenceChecks(lab.Evidence, lab.Volumes, jobs, new SharedReadBudget(lab.PathOf("budget"), null, null, null, null), new[] { new ToolInputs(lab.Setups, lab.Volumes, () => lab.Pc) });
        (await checks.LookAsync(lab.Id, "toolchain")).Decision.Should().Be("reuse");

        lab.Write(".nvmrc", "v22\n");
        lab.Checks(remember: false).Tools(lab.Id).Tools.Single().State.Should().Be(ToolState.Conflict);
        (await checks.LookAsync(lab.Id, "toolchain")).Decision.Should().Be("rerun_affected", "the same Node is the wrong one now");
    }

    // ------------------------------------------------------------ WF-06, WF-07

    [Fact]
    public async Task WF_06_A_Program_That_Joined_An_Inventory_Can_Read_All_Of_It()
    {
        var work = _pc.Folder("Work");
        foreach (var name in new[] { "Harbor", "Lagoon", "Quay" })
        {
            _pc.Write($"Work/{name}/project.godot", $"config_version=5\n[application]\nconfig/name=\"{name}\"\n");
        }

        var first = Of<IProjectInventory>(_assistant);
        var scan = await first.ScanAsync(first.FindFolder(work));
        scan.Projects.Should().HaveCount(3);

        using var second = _pc.Program(inApp: false);
        Of<IProjectInventory>(second).Recent(scan.Id).Should().BeEquivalentTo(scan, "whoever waited for the same scan asks its own server for the next page");
        Of<IProjectInventory>(second).Recent("inv-..\\..\\x").Should().BeNull();
    }

    [Fact]
    public void WF_06_Work_Of_Another_Version_Is_Not_Joined()
    {
        using var old = new AgentJobs(_pc.Folder("jobs")) { Version = "Winhance-FS 2.3.2" };
        using var now = new AgentJobs(_pc.Folder("jobs"));
        static async Task<object> Work(IAgentJobProgress progress, CancellationToken stop)
        {
            await Task.Delay(Timeout.Infinite, stop);
            return new object();
        }

        old.Start("project_inventory", "vol-a:Game|4", Work);
        now.Start("project_inventory", "vol-a:Game|4", Work).Joined.Should().BeFalse("an old server that still runs may read or answer differently");
        now.Start("project_inventory", "vol-a:Game|4", Work).Joined.Should().BeTrue();
    }

    // ------------------------------------------------------------ WF-29

    [Fact]
    public void WF_29_Locks_That_Cannot_Be_Read_Hold_A_Change_Back()
    {
        var game = _pc.Folder("Harbor");
        Pin(game);
        var hermes = Of<IHermesBridge>(_app);
        hermes.LockOn(Path.Combine(game, "a.txt")).Should().BeNull("without HermesProof nobody else can have a lock, and the user decides");

        Directory.CreateDirectory(Path.Combine(game, HermesBridge.FolderName));
        _pc.Folder("elsewhere");
        _pc.Link(Path.Combine(game, HermesBridge.FolderName, "locks"), "elsewhere");
        hermes.LockOn(Path.Combine(game, "a.txt")).Should().Contain("not certain", "the locks behind the link are not read, so there may be one");
    }

    // ------------------------------------------------------------ WF-41

    [Fact]
    public async Task WF_41_Two_Clients_On_One_Hub_Stay_Below_The_Limit_Pause_For_A_Build_And_Resume_Fairly()
    {
        const int limit = 10;
        Of<IReadBudget>(_app).Limits = new ReadingLimits(External: limit);
        using var other = _pc.Program(inApp: false);
        var clients = new[] { _assistant, other };
        var tickets = clients.Select((program, i) =>
        {
            var game = _pc.Folder("Game" + i);
            File.WriteAllBytes(Path.Combine(game, "world.bin"), new byte[20 << 20]);
            var id = Pin(game);
            var at = DateTime.UtcNow;
            Of<IEvidenceStore>(_app).Record(new EvidenceReceipt("rcp-world" + i, id, "world", EvidenceOutcome.Passed, new[] { new EvidenceInput("file:world.bin", new string('a', 64)) }, at, at));
            return (Program: program, Project: id);
        }).ToList().Select(c => (c.Program, Ticket: Of<IAgentJobs>(c.Program).Start("evidence_lookup", c.Project, async (progress, stop) => await Of<IEvidenceChecks>(c.Program).LookAsync(c.Project, "world", ReadPriority.Background, progress, stop)))).ToList();
        var clock = Stopwatch.StartNew();
        double[] Read() => tickets.Select(t => Of<IAgentJobs>(t.Program).Status(t.Ticket.JobId)!.Completed / (double)(1 << 20)).ToArray();

        await Task.Delay(1000);
        var (one, seconds) = (Read(), clock.Elapsed.TotalSeconds);
        one.Sum().Should().BeInRange(4, (seconds * limit) + 3, "both together stay below the limit");
        (one[0] / one[1]).Should().BeInRange(0.5, 2, "they take turns");

        _pc.Building = true;
        await Task.Delay(700);
        var held = Read();
        await Task.Delay(500);
        Read().Should().Equal(held, "background reading waits for the build");
        Of<IReadBudget>(_assistant).BackgroundPause.Should().Be("build");

        _pc.Building = false;
        await Task.Delay(600); // each looks for the end of the build every half second
        held = Read();
        clock.Restart();
        await Task.Delay(1000);
        var two = Read().Zip(held, (now, before) => now - before).ToArray();
        two.Sum().Should().BeInRange(3, (clock.Elapsed.TotalSeconds * limit) + 3);
        (two[0] / two[1]).Should().BeInRange(0.5, 2, "they resume fairly");
        foreach (var (program, ticket) in tickets)
        {
            (await EvidencePc.EndOf(Of<IAgentJobs>(program), ticket.JobId)).State.Should().Be(AgentJobState.Done);
        }
    }

    [Fact]
    public async Task WF_41_Every_Long_Read_Keeps_To_The_Limit()
    {
        var big = new byte[4 << 20];
        new Random(1).NextBytes(big);
        foreach (var name in new[] { "Harbor", "Harbor copy" })
        {
            _pc.Write($"copies/{name}/project.godot", "config_version=5\n[application]\nconfig/name=\"Harbor\"\n");
            _pc.Write($"copies/{name}/hull.blend", big);
        }

        _pc.Write("films/Films/film.mp4", big);
        _pc.Write("films/Downloads/film.mp4", big);
        using var lab = new ToolchainLab();
        lab.UnityGame("Collision");
        lab.Write("ProjectSettings/TagManager.asset", string.Concat(Enumerable.Repeat("# a comment that says nothing at all about any tag\n", 90_000)));
        lab.Write("Assets/Main.unity", "%YAML 1.1\n" + string.Concat(Enumerable.Repeat("  m_LocalPosition: {x: 0, y: 0, z: 0}\n", 120_000)));
        var game = Pin(lab.Project);
        var inventory = Of<IProjectInventory>(_assistant);
        var work = new Dictionary<string, Func<Task>>
        {
            ["project_inventory"] = () => inventory.ScanAsync(inventory.FindFolder(Path.Combine(_pc.Root, "copies"))),
            ["storage_plan"] = () => Of<IStoragePlanner>(_assistant).MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { Path.Combine(_pc.Root, "films") })),
            ["gate_summary"] = () => Task.Run(() => Of<IProjectChecks>(_assistant).Gates(game)),
            ["path_audit"] = () => Of<IPathAudit>(_assistant).AuditAsync(game),
        };

        Of<IReadBudget>(_app).Limits = new ReadingLimits(External: 4);
        await Task.Delay(2100); // every program reads the limits again after two seconds
        var fast = new List<string>();
        foreach (var (tool, run) in work)
        {
            var clock = Stopwatch.StartNew();
            await run();
            if (clock.Elapsed < TimeSpan.FromSeconds(0.7))
            {
                fast.Add($"{tool}: {clock.ElapsedMilliseconds} ms");
            }
        }

        fast.Should().BeEmpty("each reads at least 4 MB, and all programs together may read 4 MB a second from this hub");
    }

    // ------------------------------------------------------------ WF-42, WF-50

    [Fact]
    public async Task WF_42_A_Crash_After_The_App_Was_Checked_Ends_Its_Pass_And_The_Release()
    {
        var (built, opened) = (DateTime.UtcNow.AddHours(-5), DateTime.UtcNow.AddHours(-2));
        var game = _pc.Folder("Harbor");
        _pc.Write("Harbor/.git/HEAD", "ref: refs/heads/main\n");
        _pc.Write("Harbor/.git/refs/heads/main", EvidencePc.Commit + "\n");
        var exe = _pc.Write("build/Harbor.exe", "program", built);
        var log = _pc.Write("build/harbor.log", "started\n", opened);
        _pc.Write("shots/menu.png", "picture", opened);
        var id = Pin(game);
        Of<IProjectSetups>(_app).Save(new ProjectSetup(id) { AppExe = exe, AppVolumeId = Of<IVolumeIdentityService>(_app).VolumeIdOf(exe), AppLog = log, AppSamples = Path.Combine(_pc.Root, "shots") });
        Of<IProjectChecks>(_app).Gates(id).App.State.Should().Be("passed");
        var releases = Of<IReleaseBundles>(_app);
        releases.Save(new ReleaseDraft(id, "2.4.0", "WF-42: app-smoke", "none", "none", "Install 2.3.2"), signOff: true);
        releases.RecordDrill(id, true, "Went back to 2.3.2").Should().BeTrue();
        (await Ask(id, "app-smoke")).Decision.Should().Be("reuse");
        (await releases.BuildAsync(id))!.Blockers.Should().BeEmpty();

        _pc.Crashes.Add(new AppCrash(DateTime.UtcNow, "crash", "Harbor.exe", "c0000005"));

        Of<IProjectChecks>(_assistant).Gates(id).App.Should().Match<AppSmokeResult>(a => a.State == "failed" && a.WindowSeen && a.Screenshots == 1);
        (await Ask(id, "app-smoke")).Decision.Should().Be("rerun_affected", "the build crashed after it was checked");
        (await releases.BuildAsync(id))!.Ready.Should().BeFalse("nobody may call a build ready that crashes");
    }

    [Fact]
    public async Task WF_50_A_Failure_Of_What_The_Project_Has_No_More_Does_Not_Hold_The_Release_For_Ever()
    {
        _pc.Write("Harbor/.git/HEAD", "ref: refs/heads/main\n");
        _pc.Write("Harbor/.git/refs/heads/main", EvidencePc.Commit + "\n");
        _pc.Write("Harbor/project.godot", "config_version=5\n[application]\nconfig/name=\"Harbor\"\nconfig/features=PackedStringArray(\"9.9\")\n");
        _pc.Write("Harbor/player.gd", "class_name Player\n");
        var presets = _pc.Write("Harbor/export_presets.cfg", "[preset.0]\nname=\"Browser\"\nplatform=\"Web\"\nexport_path=\"index.html\"\n[preset.0.options]\n");
        var replay = _pc.Write("Harbor/lap.replay.json", "{\"engine\":\"Godot 9.9\",\"build\":\"1\",\"seed\":1,\"stepMs\":16,\"controllers\":[\"Player\"],\"inputs\":[{\"t\":0}],\"endState\":\"a\",\"played\":{\"endState\":\"b\"}}");
        var id = Pin(Path.Combine(_pc.Root, "Harbor"));
        var (checks, releases, now) = (Of<IProjectChecks>(_app), Of<IReleaseBundles>(_app), DateTime.UtcNow);
        async Task<IEnumerable<string>> Blockers()
        {
            checks.Tools(id);
            checks.Gates(id);
            return (await releases.BuildAsync(id))!.Blockers.Select(b => b.Code);
        }

        Of<IEvidenceStore>(_app).Record(new EvidenceReceipt("rcp-units", id, "unit-tests", EvidenceOutcome.Passed, new[] { new EvidenceInput("commit", EvidencePc.Commit) }, now, now));
        releases.Save(new ReleaseDraft(id, "2.4.0", "WF-50: unit-tests", "none", "none", "Install 2.3.2"), signOff: true);
        releases.RecordDrill(id, true, "Went back to 2.3.2");
        (await Blockers()).Count(b => b == "test_not_passed").Should().BeGreaterOrEqualTo(2, "the export would fail and the replay ended differently");

        File.Delete(presets);
        File.Delete(replay);
        (await Blockers()).Count().Should().BeLessThanOrEqualTo(1, "only the tools of this PC may still not fit");
        Of<IEvidenceStore>(_app).Of(id).DistinctBy(r => r.CheckId).Where(r => r.Outcome == EvidenceOutcome.Failed).Select(r => r.CheckId).Should().BeSubsetOf(new[] { "toolchain" });
    }

    // ------------------------------------------------------------ WF-47

    [Fact]
    public async Task WF_47_A_Missing_Template_Stops_The_Export_And_The_Result_Is_Judged_By_What_It_Depends_On()
    {
        _pc.Folder("Harbor/out");
        _pc.Write("Harbor/project.godot", "config_version=5\n[application]\nconfig/name=\"Harbor\"\nconfig/features=PackedStringArray(\"9.9\")\n");
        _pc.Write("Harbor/export_presets.cfg", "[preset.0]\nname=\"Browser\"\nplatform=\"Web\"\nexport_path=\"out/index.html\"\n[preset.0.options]\ncustom_template/release=\"res://template.zip\"\n");
        var id = Pin(Path.Combine(_pc.Root, "Harbor"));

        var export = Of<IProjectChecks>(_app).Tools(id).Exports.Single();
        export.State.Should().Be(PreflightState.Stop);
        export.Checks.Single(c => c.State == PreflightState.Stop).Id.Should().Be("template");

        var receipt = Of<IEvidenceStore>(_app).Of(id).Single(r => r.CheckId.StartsWith("export:", StringComparison.Ordinal));
        receipt.Outcome.Should().Be(EvidenceOutcome.Failed);
        var look = await Ask(id, receipt.CheckId);
        look.InvalidatedBy.Should().BeEmpty("neither the drive nor anything else changed");
        look.InputsMissing.Should().BeEmpty();

        _pc.Write("Harbor/template.zip", "x");
        Of<IProjectChecks>(_assistant).Tools(id).Exports.Single().State.Should().NotBe(PreflightState.Stop);
        (await Ask(id, receipt.CheckId)).InvalidatedBy.Should().ContainSingle().Which.Should().Contain("template");
    }

    /// <summary>One PC. Its temporary folder lies on a made-up external drive, on one USB controller.</summary>
    private sealed class SharedPc : IVolumeObservationSource, IUsbLinkSource, IStorageSignalSource, IBuildActivity, IAppRunSource, IDisposable
    {
        private readonly string _controller = "xHCI " + Guid.NewGuid().ToString("N");
        private readonly List<string> _links = new();

        public string Root { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "winhance-accept-b-" + Guid.NewGuid().ToString("N"))).FullName;

        public bool Building { get; set; }

        public List<AppCrash> Crashes { get; } = new();

        public ServiceProvider Program(bool inApp)
        {
            var paths = new Mock<IPathSources>();
            foreach (var place in new System.Linq.Expressions.Expression<Func<IPathSources, string>>[] { s => s.AppData, s => s.LocalAppData, s => s.UserProfile })
            {
                paths.SetupGet(place).Returns(Path.Combine(Root, "home"));
            }

            paths.SetupGet(s => s.ShortcutFolders).Returns(Array.Empty<string>());
            paths.SetupGet(s => s.SeesAllTasks).Returns(true);
            paths.Setup(s => s.Tasks()).Returns(Array.Empty<ScheduledTaskText>());
            paths.Setup(s => s.UnityHistory()).Returns(Array.Empty<UnityHistoryValue>());

            var services = new ServiceCollection();
            services.AddSingleton<IVolumeObservationSource>(this).AddSingleton<IUsbLinkSource>(this).AddSingleton<IStorageSignalSource>(this).AddSingleton(paths.Object);
            services.AddSingleton<IVolumeIdentityService>(new VolumeIdentityService(this, new VolumeIdentityStore(Path.Combine(Root, "library")), null, remember: inApp));
            services.AddSingleton(Mock.Of<ILogService>());
            services.AddSingleton<IDuplicateFinderService>(new DuplicateFinderService(Mock.Of<ILogService>()));
            services.AddSingleton<IForensicsService>(new ForensicsService(Mock.Of<ILogService>()));
            services.AddAgentContract(inApp);
            return services.AddSingleton<IBuildActivity>(this).AddSingleton<IAppRunSource>(this).BuildServiceProvider();
        }

        public string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name.Replace('/', '\\'))).FullName;

        public string Write(string file, string text, DateTime? changed = null) => Write(file, System.Text.Encoding.UTF8.GetBytes(text), changed);

        public string Write(string file, byte[] bytes, DateTime? changed = null)
        {
            var path = Path.Combine(Root, file.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
            File.SetLastWriteTimeUtc(path, changed ?? DateTime.UtcNow);
            return path;
        }

        public void Link(string link, string target)
        {
            using var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.Combine(Root, target)}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            made.WaitForExit();
            _links.Add(link);
        }

        string IVolumeObservationSource.Fingerprint() => "1";

        IReadOnlyList<VolumeObservation> IVolumeObservationSource.Observe() => new[]
        {
            new VolumeObservation(Path.GetPathRoot(Root)!) { PartitionId = "gpt:1111222233334444", PartitionLength = 5, Serial = "A1B2-C3D4", Label = "Media A", VolumeName = "a", FileSystem = "NTFS", TotalBytes = 1L << 40, IsExternal = true, DiskNumber = 7 },
        };

        UsbLinkReading IUsbLinkSource.Read(int diskNumber) => new(true) { Controller = _controller, Speed = 3, Flags = 3, Hubs = new[] { new UsbHubStep("hub-root", "USB Root Hub", 1, true), new UsbHubStep("hub-desk", "Desk hub", 2, false) } };

        IReadOnlyList<AttachedDisk> IStorageSignalSource.Disks() => new[] { new AttachedDisk(7, @"\Device\Harddisk7\DR7", DateTime.UtcNow.AddDays(-1), null) };

        IReadOnlyList<StorageEvent> IStorageSignalSource.Events(DateTime sinceUtc) => Array.Empty<StorageEvent>();

        string? IStorageSignalSource.DeviceOf(string root) => @"\Device\HarddiskVolume7";

        bool IBuildActivity.IsBuilding() => Building;

        IReadOnlyList<AppRun> IAppRunSource.Running(string exe) => Array.Empty<AppRun>();

        IReadOnlyList<AppCrash> IAppRunSource.Crashes(string exe, DateTime sinceUtc) => Crashes.Where(c => c.TimeUtc >= sinceUtc).ToList();

        public void Dispose()
        {
            try
            {
                _links.ForEach(Directory.Delete); // the junction itself
                Directory.Delete(Root, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file is still being closed; the folder is in the temporary folder.
            }
        }
    }
}
