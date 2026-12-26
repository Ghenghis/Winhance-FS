using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.Infrastructure.Features.Agent.Projects;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Access;
using Winhance.Tests.Agent.DriveCare;
using Winhance.Tests.Agent.Evidence;
using Winhance.Tests.Agent.Repairs;
using Winhance.Tests.Agent.Storage;
using Winhance.Tests.Agent.Toolchain;
using Xunit;

namespace Winhance.Tests.Agent;

/// <summary>What the areas of the agent contract do for each other: a drive's leases, HermesProof's locks, receipts of
/// one area judged by another, and plans of every page reaching the one place where they are approved.</summary>
public sealed class AgentTogetherTests
{
    [Fact]
    public async Task Long_Reads_Stop_When_The_Drive_Goes_And_Do_Not_Start_On_One_In_Trouble()
    {
        using var pc = new FakePc();
        var id = pc.Connect(@"Q:\", "Games", 5);
        var started = new TaskCompletionSource();
        var read = DriveWork.ReadAsync(pc.Leases, new[] { id, null, id }, "Project search", async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            return 1;
        }, CancellationToken.None);
        await started.Task;
        pc.Leases.Of(id).Should().ContainSingle().Which.Holder.Should().Be("Project search", "eject asks who reads the drive");

        pc.Disconnect(@"Q:\");
        await read.Awaiting(r => r.WaitAsync(TimeSpan.FromSeconds(20))).Should().ThrowAsync<DriveNotFoundException>("a removed drive is not a stop the user asked for");

        // A result made before anyone noticed is not handed out either.
        pc.Connect(@"Q:\", "Games", 5);
        await FluentActions.Awaiting(() => DriveWork.ReadAsync(pc.Leases, new[] { id }, "Project search", _ =>
        {
            pc.Disconnect(@"Q:\");
            return Task.FromResult("half read");
        }, CancellationToken.None)).Should().ThrowAsync<DriveNotFoundException>();
        pc.Leases.Of(id).Should().BeEmpty();

        using var stop = new CancellationTokenSource();
        pc.Connect(@"Q:\", "Games", 5);
        await FluentActions.Awaiting(() => DriveWork.ReadAsync(pc.Leases, new[] { id }, "Project search", token =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(1);
        }, stop.Token)).Should().ThrowAsync<OperationCanceledException>("this one is the user's");
    }

    [Fact]
    public async Task Every_Area_Leaves_A_Drive_With_Errors_Alone_And_An_Error_Elsewhere_Changes_Nothing()
    {
        using var pc = new FakePc();
        pc.Connect(pc.Home, "System", 0, external: false);
        var other = pc.Connect(@"Q:\", "Games", 5);
        var game = Directory.CreateDirectory(Path.Combine(pc.Root, "game")).FullName;
        await File.WriteAllTextAsync(Path.Combine(game, "project.godot"), "config/name=\"Harbor\"\n");
        var project = pc.Volumes.Pin(game);
        var inventory = new ProjectInventoryService(pc.Volumes, pc.Leases);
        var store = new EvidenceStore(Path.Combine(pc.Root, "evidence"));
        using var jobs = new AgentJobs();
        var checks = new EvidenceChecks(store, pc.Volumes, jobs, new SharedReadBudget(Path.Combine(pc.Root, "budget"), null, null, null, null), null, pc.Leases);
        using var log = new StorageSandbox();
        var planner = new StoragePlanner(new DuplicateFinderService(Mock.Of<ILogService>()), new ForensicsService(Mock.Of<ILogService>()), pc.Volumes, new WindowsStorageMeter(), log, new StoragePlanStore(Path.Combine(pc.Root, "splans")), null, pc.Leases);
        var toolchain = new ProjectChecks(pc.Volumes, store, new FeedbackInbox(Path.Combine(pc.Root, "feedback")), new ProjectSetups(Path.Combine(pc.Root, "setups")), Mock.Of<IAppRunSource>(), remember: false, () => new ToolMachine(), _ => 1L << 40, pc.Leases);
        var work = new Dictionary<string, Func<Task>>
        {
            ["inventory"] = () => inventory.ScanAsync(inventory.FindFolder(game)),
            ["evidence"] = () => checks.ReadAsync(pc.Volumes.Locate(project.Id)!, new[] { new EvidenceInput("file:project.godot", string.Empty) }),
            ["storage"] = () => planner.MakeAsync(new StorageRequest(StorageGoal.Inspect, new[] { game })),
            ["gates"] = () => Task.Run(() => toolchain.Gates(project.Id)),
            ["tools"] = () => Task.Run(() => toolchain.Tools(project.Id)),
        };

        pc.Say(StorageSignal.Error, 5);
        pc.Health.Of(other).State.Should().Be(VolumeIoState.Stop);
        foreach (var (name, run) in work)
        {
            await run.Should().NotThrowAsync($"{name} does not read the drive in trouble");
        }

        pc.Say(StorageSignal.Error, 0);
        pc.Now += TimeSpan.FromSeconds(10); // what the log said is kept for a few seconds
        foreach (var (name, run) in work)
        {
            (await run.Should().ThrowAsync<IOException>($"{name} would read it")).WithMessage("*left alone*");
        }
    }

    [Fact]
    public async Task A_Copy_Holds_Both_Drives_While_It_Runs_And_Goes_On_After_One_Went()
    {
        using var bench = new RepairsBench();
        for (var i = 0; i < 3; i++)
        {
            RepairsBench.Write(Path.Combine(bench.DriveA, "Work", $"scene{i}.bin"), 300_000, i + 1);
        }

        var health = new Mock<IVolumeHealth>();
        health.Setup(h => h.Of(It.IsAny<string>())).Returns(new VolumeHealth(VolumeIoState.Healthy, 0, 0, string.Empty));
        using var leases = new VolumeLeases(bench.Volumes, health.Object, Path.Combine(bench.Data, "leases"), TimeSpan.FromMilliseconds(20));
        RepairBroker Broker() => new(bench.Queue, bench.Plans, bench.Volumes, new[] { bench.Copy }, bench.Seal, root: bench.Data, clock: () => bench.Now, user: () => bench.User, isOff: bench.Off.Contains, leases: leases);
        var broker = Broker();
        broker.Allow("copy_verified", true);
        var seen = new List<string>();
        var gone = 0;
        broker.Progress += (_, _) =>
        {
            seen.AddRange(leases.Of(bench.Id("B")).Concat(leases.Of(bench.Id("A"))).Where(l => l.Kind == VolumeLeaseKind.Write).Select(l => l.VolumeId));
            if (Interlocked.Exchange(ref gone, 1) == 0)
            {
                bench.Detach("B");
                SpinWait.SpinUntil(() => leases.Of(bench.Id("B")).Count == 0 || bench.Volumes.Current().Volumes.All(v => v.Label != "Media B" || !v.IsOnline), 2000);
                Thread.Sleep(150); // the watch looks
            }
        };

        var outcome = await bench.ApproveAndRun(broker, bench.Propose(bench.Planner.PlanCopy(Path.Combine(bench.DriveA, "Work"), Path.Combine(bench.DriveB, "Backup"))));

        seen.Should().Contain(bench.Id("A"));
        outcome.Run!.State.Should().Be(RepairRunState.Stopped);
        outcome.Run.Problem.Should().NotBe("You stopped it.").And.NotBeNullOrEmpty();
        leases.Of(bench.Id("A")).Should().BeEmpty("eject may go on now");

        bench.Attach("B", bench.DriveB);
        broker = Broker();
        var run = broker.Runs().Single();
        run.Continue!.MayRun.Should().BeTrue(run.Continue.Reason);
        (await broker.ContinueAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Done);
        Directory.GetFiles(Path.Combine(bench.DriveB, "Backup", "Work")).Should().HaveCount(3);
    }

    [Fact]
    public async Task Nothing_Is_Changed_Where_Another_Agent_Holds_A_Lock()
    {
        using var bench = new RepairsBench();
        var game = Directory.CreateDirectory(Path.Combine(bench.DriveA, "Game")).FullName;
        await File.WriteAllTextAsync(Path.Combine(game, "project.godot"), "config/name=\"Harbor\"\n");
        var project = bench.Volumes.Pin(game);
        var locks = Directory.CreateDirectory(Path.Combine(game, HermesBridge.FolderName, "locks", "0a.lockdir")).FullName;
        var file = Path.Combine(locks, "metadata.json");
        await File.WriteAllTextAsync(file, """{"file":"Scenes","owner":"codex-astra","task_id":"WF-PHYS","expires_utc":"2100-01-01T00:00:00Z"}""");
        var hermes = new HermesBridge(bench.Volumes, bench.Evidence, () => bench.Now);
        var words = new WordOperation("patch_refs") { Words = { ["colour"] = "red" } };
        var broker = new RepairBroker(bench.Queue, bench.Plans, bench.Volumes, new IRepairOperation[] { words }, bench.Seal, root: bench.Data, clock: () => bench.Now, user: () => bench.User, isOff: bench.Off.Contains, coordinator: hermes);

        hermes.LockOn(Path.Combine(game, "Scenes", "harbor.tscn")).Should().Contain("codex-astra").And.Contain("WF-PHYS");
        hermes.LockOn(game).Should().NotBeNull("the whole project holds what is locked");
        hermes.LockOn(Path.Combine(game, "ScenesOld", "a.tscn")).Should().BeNull();
        hermes.LockOn(Path.Combine(bench.DriveA, "Elsewhere")).Should().BeNull();

        var free = bench.Propose("patch_refs", WordOperation.Step("colour", "red", "red", Path.Combine(game, "Art", "a.txt")));
        (await bench.ApproveAndRun(broker, free)).Run!.State.Should().Be(RepairRunState.Done);

        var held = bench.Propose("patch_refs", WordOperation.Step("colour", "red", "blue", VolumeRef.Of(bench.Id("A"), "Game/Scenes/harbor.tscn")));
        var outcome = await bench.ApproveAndRun(broker, held);
        outcome.Ruling.Decision.Should().Be(RepairDecision.NoChange);
        outcome.Ruling.Reason.Should().Contain("codex-astra");
        words.Words["colour"].Should().Be("red");

        // A lock that cannot be read may be on anything; one that ran out is on nothing.
        await File.WriteAllTextAsync(file, "{ damaged");
        hermes.LockOn(Path.Combine(game, "Art")).Should().Contain(project.Name);
        await File.WriteAllTextAsync(file, """{"file":"Scenes","owner":"codex-astra","task_id":"WF-PHYS","expires_utc":"2020-01-01T00:00:00Z"}""");
        (await bench.ApproveAndRun(broker, held)).Run!.State.Should().Be(RepairRunState.Done);
        words.Words["colour"].Should().Be("blue");
    }

    [Fact]
    public async Task A_Gate_The_App_Checked_Is_Reused_Until_Something_It_Depends_On_Changes()
    {
        using var lab = new ToolchainLab();
        lab.UnityGame("Controls", "Physics");
        lab.Write("README.md", "Harbor");
        lab.Pin();
        lab.Checks().Gates(lab.Id).Gates.Single(g => g.Id == "physics").State.Should().Be(GateState.Passed);
        using var jobs = new AgentJobs();
        var checks = new EvidenceChecks(lab.Evidence, lab.Volumes, jobs, new SharedReadBudget(lab.PathOf("budget"), null, null, null, null), new[] { new ToolInputs(lab.Setups, lab.Volumes, () => lab.Pc) });

        (await checks.LookAsync(lab.Id, "gate:physics")).Decision.Should().Be("reuse");
        lab.Write("README.md", "Harbor, edited");
        (await checks.LookAsync(lab.Id, "gate:physics")).Decision.Should().Be("reuse", "an unrelated README edit leaves a physics test valid");

        lab.Write("Assets/Scripts/Ground.cs", "public class Ground { public float friction; }");
        var physics = await checks.LookAsync(lab.Id, "gate:physics");
        physics.Decision.Should().Be("rerun_affected");
        physics.InvalidatedBy.Should().Contain(i => i.Contains("Ground.cs"));

        lab.Write("Assets/Scripts/Ground.cs", "public class Ground { }");
        (await checks.LookAsync(lab.Id, "gate:physics")).Decision.Should().Be("reuse", "only what is in the file counts");
        lab.Write("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.1f1\n");
        (await checks.LookAsync(lab.Id, "gate:physics")).Decision.Should().Be("rerun_affected", "it passed in another editor");
    }

    [Fact]
    public async Task The_Tools_And_The_Build_Of_A_Receipt_Are_Looked_At_Again()
    {
        using var lab = new ToolchainLab();
        lab.UnityGame("Controls");
        var exe = lab.Program(@"build\Harbor.exe", "Harbor", "1.0.0");
        lab.Pin();
        lab.Setups.Save(lab.Setups.Of(lab.Id) with { AppExe = exe });
        var inputs = new ToolInputs(lab.Setups, lab.Volumes, () => lab.Pc);
        var at = lab.Volumes.Locate(lab.Id)!;
        lab.Checks().Tools(lab.Id);
        using var jobs = new AgentJobs();
        var checks = new EvidenceChecks(lab.Evidence, lab.Volumes, jobs, new SharedReadBudget(lab.PathOf("budget"), null, null, null, null), new[] { inputs });
        if (lab.Evidence.Of(lab.Id).Any(r => r.CheckId == "toolchain" && r.Outcome == EvidenceOutcome.Passed))
        {
            (await checks.LookAsync(lab.Id, "toolchain")).Decision.Should().Be("reuse");
        }

        inputs.Read(at, "tool:engine").Should().Be("Unity 2022.3.10f1");
        inputs.Read(at, "tool:never-heard-of").Should().BeNull("it cannot be told");
        inputs.Read(at, "tool:rust").Should().Be("not there");
        var build = inputs.Read(at, "app:Harbor.exe");
        build.Should().NotBeNullOrEmpty();
        File.AppendAllText(exe, "another build");
        inputs.Read(at, "app:Harbor.exe").Should().NotBe(build);
        File.Delete(exe);
        inputs.Read(at, "app:Harbor.exe").Should().Be(EvidenceChecks.Missing);
        inputs.Reads("file:a").Should().BeFalse();
    }

    [Fact]
    public async Task A_Path_Fix_Goes_From_The_Page_To_The_Broker_And_Back()
    {
        using var bench = new RepairsBench();
        var home = Path.Combine(bench.Root, "home");
        var pc = new Mock<IPathSources>();
        pc.SetupGet(s => s.AppData).Returns(Path.Combine(home, "Roaming"));
        pc.SetupGet(s => s.LocalAppData).Returns(Path.Combine(home, "Local"));
        pc.SetupGet(s => s.UserProfile).Returns(home);
        pc.SetupGet(s => s.ShortcutFolders).Returns(Array.Empty<string>());
        pc.SetupGet(s => s.SeesAllTasks).Returns(true);
        pc.Setup(s => s.Tasks()).Returns(Array.Empty<ScheduledTaskText>());
        pc.Setup(s => s.UnityHistory()).Returns(Array.Empty<UnityHistoryValue>());
        var sources = pc.Object;
        var game = Directory.CreateDirectory(Path.Combine(bench.DriveA, "Game")).FullName;
        await File.WriteAllTextAsync(Path.Combine(game, "project.godot"), "config/name=\"Harbor\"\n");

        // The drive was at Q: when an app remembered the folder.
        var letter = Path.GetPathRoot(bench.Root)!;
        bench.Attach("PC", @"Q:\");
        _ = bench.Volumes.Current();
        bench.Attach("PC", letter);
        var there = @"Q:\" + Path.GetRelativePath(letter, game);
        var project = bench.Volumes.Pin(game);
        var settings = Path.Combine(sources.AppData, "Code", "User", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(settings)!);
        var old = $$"""{"cwd":"{{there.Replace(@"\", @"\\")}}","other":"{{there.Replace(@"\", @"\\")}}r"}""";
        await File.WriteAllTextAsync(settings, old);
        var audit = new PathAudit(bench.Volumes, sources, bench.Plans);
        var page = new WPF.Features.FileManager.Agent.PathsViewModel(bench.Volumes, audit, bench.Queue);
        await page.LoadCommand.ExecuteAsync(null);
        await page.CheckCommand.ExecuteAsync(null);
        page.SendCommand.CanExecute(null).Should().BeTrue(page.Status);
        await page.SendCommand.ExecuteAsync(null);

        var broker = new RepairBroker(bench.Queue, bench.Plans, bench.Volumes, new IRepairOperation[] { new PatchRefsOperation(bench.Volumes, sources) }, bench.Seal, root: bench.Data, clock: () => bench.Now, user: () => bench.User, isOff: bench.Off.Contains, coordinator: new HermesBridge(bench.Volumes, bench.Evidence));
        var review = broker.Waiting().Should().ContainSingle().Which;
        review.Proposal.Principal.Should().BeNull("the user asked for it");
        review.StepProblems.Should().OnlyContain(p => p == null);
        var outcome = await bench.ApproveAndRun(broker, review.Proposal);
        outcome.Run!.State.Should().Be(RepairRunState.Done, outcome.Run.Problem);
        (await File.ReadAllTextAsync(settings)).Should().Contain(game.Replace(@"\", @"\\")).And.Contain(there.Replace(@"\", @"\\") + "r", "a longer name is another folder");

        (await broker.UndoAsync(outcome.Run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        (await File.ReadAllTextAsync(settings)).Should().Be(old);
        project.Name.Should().NotBeEmpty();
    }

    [Fact]
    public void A_Folder_Mount_Names_The_Drive_Its_Library_Is_On()
    {
        using var pc = new FakePc();
        var data = pc.Connect(pc.Home, "System", 0, external: false);
        var games = pc.Connect(@"Q:\", "Games", 5);
        pc.Settings.SetLibraryFolder(Path.Combine(pc.Root, "Library"));

        var plan = pc.Mount.Plan(games).Plan!;

        plan.Volumes.Keys.Should().BeEquivalentTo(new[] { games, data }, "a folder is made on that drive, and the broker lets a plan touch only the drives it names");
        plan.Volumes[games].Should().Be(pc.Volumes.Current().Volumes.Single(v => v.Id == games).Generation);
    }

    [Fact]
    public async Task A_Texture_The_Project_Uses_Stays_Though_It_Lies_In_A_Cache()
    {
        using var box = new StorageSandbox();
        box.Text("game/project.godot", "config_version=5\n[application]\nconfig/name=\"Harbor\"\n");
        box.Text("game/scenes/dock.tscn", "[gd_scene load_steps=2 format=3]\n[ext_resource type=\"Texture2D\" path=\"res://.godot/imported/rust_custom.png\" id=\"1\"]\n");
        var texture = box.Write("game/.godot/imported/rust_custom.png", 4_000_000);
        box.Write("game/.godot/imported/hull.png-0123456789abcdef0123456789abcdef.ctex", 4_000_000);
        box.Text("game/.godot/uid_cache.bin", "cache");

        foreach (var goal in new[] { StorageGoal.Inspect, StorageGoal.Retire })
        {
            var plan = await box.Make(goal);
            plan.Candidates.Where(c => c.Blocked == null).SelectMany(c => c.Items).Should().NotContain(i => texture.StartsWith(i.Path, StringComparison.OrdinalIgnoreCase), goal.ToString());
        }
    }
}
