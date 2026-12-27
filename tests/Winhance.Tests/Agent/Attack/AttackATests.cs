using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.IO.Pipes;
using System.Linq;
using System.Reflection;
using System.Security.AccessControl;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Paths;
using Winhance.Infrastructure.Features.Agent.Projects;
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.Infrastructure.Features.AgentApp.Assistants;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.Access;
using Winhance.Tests.Agent.Assistants;
using Winhance.Tests.Agent.DriveCare;
using Winhance.Tests.Agent.Evidence;
using Winhance.Tests.Agent.Repairs;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;
using PathFormat = Winhance.Infrastructure.Features.Agent.Paths.PathFormat;

namespace Winhance.Tests.Agent.Attack;

/// <summary>
/// Pass 2, attack: another program of the same user writes into the app's data folder, exchanges what a path means, or
/// leaves a file that is made to hurt whoever reads it. All but the one with two approvals at once found something broken.
/// </summary>
public sealed class AttackATests : IDisposable
{
    private readonly RepairsBench _bench = new();

    public void Dispose() => _bench.Dispose();

    // ---- The words the user approves

    /// <summary>A plan is a file any program can write, and the page shows its words, not its data.</summary>
    private static void OnlyItsOwnWords(IRepairOperation operation, RepairPlan plan)
    {
        var step = plan.Steps[0];
        operation.Check(plan, step).Should().BeNull(operation.Name + " as it was planned");
        var lies = new[]
        {
            step with { Verb = "tidy up" }, step with { Target = @"C:\Users\Public\junk.txt" }, step with { Before = "nothing of yours" }, step with { After = "nothing changes" },
        };
        foreach (var lie in lies)
        {
            operation.Check(plan with { Steps = new[] { lie } }, lie).Should().Be(RepairStep.Unlike, $"{operation.Name} says {lie}");
        }
    }

    [Fact]
    public void A_Drive_Plan_Runs_Only_With_The_Words_Of_What_It_Does()
    {
        using var pc = new FakePc();
        var media = pc.Connect(@"X:\", "Media A", 1);
        pc.Connect(pc.Home, "PC", 0, external: false);

        var eject = pc.Eject.Plan(media).Plan!;
        OnlyItsOwnWords(pc.Eject, eject);
        pc.Eject.Check(eject with { Reversible = true }, eject.Steps[0]).Should().Be(RepairStep.Unlike, "the page would offer an undo there is not");

        pc.Settings.Enrol(pc.Volumes.Current().Volumes.Single(v => v.Id == media), 'M');
        OnlyItsOwnWords(pc.Letter, pc.Letter.Plan(media).Plan!);

        pc.Settings.SetLibraryFolder(Directory.CreateDirectory(Path.Combine(pc.Root, "Drives")).FullName);
        OnlyItsOwnWords(pc.Mount, pc.Mount.Plan(media).Plan!);

        string In(string name) => Directory.CreateDirectory(Path.Combine(pc.Root, name)).FullName;
        var checker = Path.Combine(pc.Root, "Winhance-FS-MCP.exe");
        var guard = pc.Guard.Plan("Nightly", new[] { In("Work") }, new[] { In("Copies") }, checker).Plan!;
        OnlyItsOwnWords(pc.Guard, guard);
        pc.Guard.Check(guard with { Notes = guard.Notes.Select(n => n.Replace("Copies", "Elsewhere", StringComparison.Ordinal)).ToList() }, guard.Steps[0])
            .Should().Be(RepairStep.Unlike, "the places are only told in the notes");
    }

    [Fact]
    public async Task A_Copy_A_Connection_And_A_Path_Fix_Run_Only_With_The_Words_Of_What_They_Do()
    {
        RepairsBench.Write(Path.Combine(_bench.DriveA, "Game", "a.txt"), 10);
        OnlyItsOwnWords(_bench.Copy, _bench.Planner.PlanCopy(Path.Combine(_bench.DriveA, "Game"), _bench.DriveB));

        using var pc = new AssistantsBench();
        pc.Put("cursor", "{}");
        pc.Connections.Propose("cursor", AssistantChange.Connect).Should().BeNull();
        OnlyItsOwnWords(new ConnectClientOperation(pc.Connections), pc.Broker.Waiting()[0].Plan!);

        // A project whose drive was at Q: before.
        var home = Path.GetPathRoot(pc.In("x"))!;
        pc.Attach(AssistantsBench.Drive(@"Q:\", "aaaa", "Windows"));
        pc.Volumes.Current();
        pc.Attach(AssistantsBench.Drive(home, "aaaa", "Windows"));
        var game = Directory.CreateDirectory(pc.In("Game")).FullName;
        File.WriteAllText(Path.Combine(game, ".mcp.json"), JsonSerializer.Serialize(new { root = "Q" + game[1..] }));
        var audit = new PathAudit(pc.Volumes, pc, pc.Plans);
        OnlyItsOwnWords(new PatchRefsOperation(pc.Volumes, pc), audit.Propose((await audit.AuditAsync(pc.Volumes.Pin(game).Id))!)!);
    }

    [Fact]
    public void An_Access_Plan_Runs_Only_With_The_Words_Of_What_It_Does()
    {
        using var pc = new AccessPc();
        OnlyItsOwnWords(new RepairAclOperation(pc.Volumes), pc.RefusedFolder());

        var close = pc.HeldFile();
        var operation = new RequestCloseOperation(pc.Volumes, pc.Owners, null!, TimeSpan.Zero);
        OnlyItsOwnWords(operation, close);
        operation.Check(close with { Reversible = true }, close.Steps[0]).Should().Be(RepairStep.Unlike);

        // The number and start of another program under this one's name.
        pc.Owners.Says = () => new[] { new LockOwner(Environment.ProcessId, 5, "Unsaved masterpiece") { Kind = LockOwnerKind.App, CanClose = true, SameUser = true, SameSession = true } };
        operation.Check(close, close.Steps[0]).Should().Be(RepairStep.Unlike);
    }

    [Fact]
    public void A_Drive_That_Joined_Since_The_Review_Does_Not_Leave_With_The_Others()
    {
        using var pc = new FakePc();
        var media = pc.Connect(@"X:\", "Media A", 1);
        var plan = pc.Eject.Plan(media).Plan!;
        pc.Eject.Check(plan, plan.Steps[0]).Should().BeNull();

        pc.Connect(@"Y:\", "Media C", 1); // a second volume of the same disk

        pc.Eject.Check(plan, plan.Steps[0]).Should().Contain("Media C").And.Contain("Prepare it again");
        pc.Eject.Plan(media).Plan!.Notes[0].Should().Contain("Media C");
    }

    [Fact]
    public async Task What_Is_Under_The_Button_Stays_What_Was_Read()
    {
        var words = new WordOperation("repair_acl") { Words = { ["colour"] = "red", ["everything"] = "kept" } };
        var broker = _bench.Broker(words);
        var shown = _bench.Propose("repair_acl", WordOperation.Step("colour", "red", "blue"));
        var page = new RepairsViewModel(broker, _bench.Queue, _bench.Planner, _bench.Models, _bench.Volumes) { OnUi = a => a() };
        await page.RefreshCommand.ExecuteAsync(null);

        // One that arrives is put below, not where the user is about to press.
        _bench.Now += TimeSpan.FromMinutes(1);
        _bench.Propose("repair_acl", WordOperation.Step("everything", "kept", "gone"));
        await page.RefreshCommand.ExecuteAsync(null);
        page.Waiting.Select(c => c.Steps[0].Target).Should().Equal("colour", "everything");

        // The plan and its proposal exchanged for others under the same id.
        var file = Path.Combine(_bench.Data, "plans", shown.PlanId + ".json");
        var evil = _bench.Plans.Load(shown.PlanId)! with { Steps = new[] { WordOperation.Step("everything", "kept", "gone") } };
        AgentFiles.Write(file, new PlanFile(evil, RepairPlanStore.Digest(evil)));
        AgentFiles.Write(Path.Combine(_bench.Queue.Folder, shown.Id + ".json"), shown with { PlanDigest = RepairPlanStore.Digest(evil) });

        broker.Approve(shown.Id, RepairPlanStore.Digest(evil)).Ruling.Decision.Should().Be(RepairDecision.Replan);
        words.Words["everything"].Should().Be("kept");
    }

    // ---- The records behind undo and the switches

    [Fact]
    public async Task Undo_Takes_Back_Only_What_Winhance_Itself_Noted()
    {
        var game = Path.Combine(_bench.DriveA, "Game");
        RepairsBench.Write(Path.Combine(game, "a new one.txt"), 10);
        var original = RepairsBench.Write(Path.Combine(game, "mine.txt"), 10, seed: 2);
        var plan = _bench.Planner.PlanCopy(game, _bench.DriveB);
        var broker = _bench.Broker();
        var proposal = _bench.Propose(plan);

        // A file of the user's own appears at the destination in the middle: it is the same, so it counts as there.
        var mine = Path.Combine(_bench.DriveB, "Game", "mine.txt");
        _bench.Copy.Written = _ =>
        {
            if (!File.Exists(mine))
            {
                File.Copy(original, mine);
            }
        };
        var run = (await _bench.ApproveAndRun(broker, proposal)).Run!;
        var log = Directory.GetFiles(_bench.Copies, "*.log").Single();
        File.ReadAllText(log).Should().Contain("\"there\"");

        // Another program adds lines: the file is a copy after all, and empty folders of the user were made by this run.
        var folder = Directory.CreateDirectory(Path.Combine(_bench.Root, "empty but mine")).FullName;
        var manifest = plan.Steps[0].Data["manifest"];
        var files = JsonNode.Parse(File.ReadAllText(Path.Combine(_bench.Copies, manifest + ".json")))!["files"]!.AsArray().Select(f => (string)f!["path"]!).ToList();
        File.AppendAllLines(log, new[]
        {
            JsonSerializer.Serialize(new { kind = "folder", path = folder }),
            JsonSerializer.Serialize(new { kind = "folder", path = @"..\empty but mine" }),
            JsonSerializer.Serialize(new { kind = "done", file = files.IndexOf("mine.txt"), modified = File.GetLastWriteTimeUtc(mine).Ticks }),
        });

        await broker.UndoAsync(run.Id);

        Directory.Exists(folder).Should().BeTrue();
        File.Exists(mine).Should().BeTrue("it was not made by the copy");
        File.Exists(Path.Combine(_bench.DriveB, "Game", "a new one.txt")).Should().BeFalse();

        // With its record gone, nothing is claimed.
        var other = _bench.Planner.PlanCopy(game, Path.Combine(_bench.DriveB, "Second"));
        run = (await _bench.ApproveAndRun(broker, _bench.Propose(other))).Run!;
        File.Delete(Path.Combine(_bench.Copies, other.Steps[0].Data["manifest"] + ".log"));
        var undone = (await broker.UndoAsync(run.Id)).Run!;
        undone.State.Should().Be(RepairRunState.PartlyUndone);
        undone.Steps[0].Problem.Should().Contain("nothing in");
    }

    [Fact]
    public async Task A_Journal_Under_Another_Name_Is_Not_A_Second_Run()
    {
        var words = new WordOperation("repair_acl") { Words = { ["colour"] = "red" } };
        var broker = _bench.Broker(words);
        await _bench.ApproveAndRun(broker, _bench.Propose("repair_acl", WordOperation.Step("colour", "red", "blue")));
        var copy = "run-" + new string('b', 32);
        File.Copy(Directory.GetFiles(_bench.RunsFolder, "run-*").Single(), Path.Combine(_bench.RunsFolder, copy + ".jsonl"));

        broker.Runs().Select(r => r.State).Should().BeEquivalentTo(new[] { RepairRunState.Done, RepairRunState.Unverified });
        (await broker.UndoAsync(copy)).Ruling.Decision.Should().Be(RepairDecision.Refused);
        words.Words["colour"].Should().Be("blue");
    }

    [Fact]
    public async Task Two_Approvals_At_Once_And_Two_Apps_Make_A_Plan_Run_Once()
    {
        var words = new WordOperation("repair_acl") { Words = { ["colour"] = "red", ["shape"] = "red" } };
        var (first, second) = (_bench.Broker(words), _bench.Broker(words));
        var plan = _bench.Propose("repair_acl", WordOperation.Step("colour", "red", "blue"));
        var other = _bench.Propose("repair_acl", WordOperation.Step("shape", "red", "blue"));
        var approvals = new[] { first.Approve(plan.Id, plan.PlanDigest).Approval!, second.Approve(plan.Id, plan.PlanDigest).Approval! };
        var waits = first.Approve(other.Id, other.PlanDigest).Approval!;
        using var inside = new ManualResetEventSlim();
        words.During = _ => inside.Wait(TimeSpan.FromSeconds(10));

        var running = first.RunAsync(approvals[0]);
        SpinWait.SpinUntil(() => words.Ran.Count == 1, TimeSpan.FromSeconds(10)).Should().BeTrue();
        (await first.RunAsync(waits)).Ruling.Decision.Should().Be(RepairDecision.NoChange, "one at a time");
        (await second.RunAsync(approvals[1])).Ruling.MayRun.Should().BeFalse("the other app is at it");
        inside.Set();
        (await running).Run!.State.Should().Be(RepairRunState.Done);
        (await first.RunAsync(waits)).Run!.State.Should().Be(RepairRunState.Done, "its approval was not used up");
        words.Ran.Should().Equal("colour", "shape");
    }

    [Fact]
    public void A_Kind_The_User_Turned_Off_Stays_Off_Without_Its_File_And_With_An_Older_One()
    {
        var broker = _bench.Broker(new WordOperation("patch_refs", onByDefault: true));
        var file = Path.Combine(_bench.RunsFolder, "kinds.json");
        bool IsOn() => broker.Kinds().Single(k => k.Operation == "patch_refs").IsOn;
        broker.Allow("patch_refs", true);
        var older = File.ReadAllBytes(file);
        broker.Allow("patch_refs", false);

        File.WriteAllBytes(file, older);
        IsOn().Should().BeFalse("that was the choice before");
        File.Delete(file);
        IsOn().Should().BeFalse("nobody asked for it to be on again");
        broker.Allow("patch_refs", true);
        IsOn().Should().BeTrue();

        // The same for a key in a file, read by the app started again.
        var key = Path.Combine(_bench.Root, "key", "repair.key");
        var seal = new RepairSeal(key, adminOnly: false);
        var text = seal.Of("text");
        seal.IsKept("choice").Should().BeNull("nothing was chosen yet");
        seal.Keep("older");
        seal.Keep("choice");
        var again = new RepairSeal(key, adminOnly: false);
        again.Fits("text", text).Should().BeTrue();
        (again.IsKept("choice"), again.IsKept("older"), again.IsKept(null)).Should().Be((true, false, false));

        // And for the key only administrators can open, when the test has that right.
        var own = Path.Combine(_bench.Root, "key", "own.key");
        if (new RepairSeal(own, adminOnly: true) is { Problem: null } admin)
        {
            admin.Keep("choice");
            new RepairSeal(own, adminOnly: true).IsKept("choice").Should().BeTrue();
            RepairSeal.IsAdminOnly(new FileInfo(own).GetAccessControl()).Should().BeTrue();
        }
    }

    // ---- One damaged file

    [Fact]
    public async Task A_File_With_A_Hole_Counts_As_Damaged_And_Ends_The_Reading_Of_No_Other()
    {
        // A plan nobody can show: the page still has the others, with their undo.
        var words = new WordOperation("repair_acl") { Words = { ["colour"] = "red" } };
        var good = _bench.Propose("repair_acl", WordOperation.Step("colour", "red", "blue"));
        foreach (var hole in new[] { new RepairStep(string.Empty, "x", null, null), new RepairStep("do", null!, null, null), new RepairStep("do", "x", null, null) { Data = new Dictionary<string, string> { ["path"] = null! } } })
        {
            var plan = _bench.Plans.Load(good.PlanId)! with { Id = "plan-" + Guid.NewGuid().ToString("N"), Steps = new[] { hole } };
            AgentFiles.Write(Path.Combine(_bench.Data, "plans", plan.Id + ".json"), new PlanFile(plan, RepairPlanStore.Digest(plan)));
            var proposal = good with { PlanId = plan.Id, Id = "prop-" + AgentFiles.Hash(plan.Id), PlanDigest = RepairPlanStore.Digest(plan) };
            AgentFiles.Write(Path.Combine(_bench.Queue.Folder, proposal.Id + ".json"), proposal);
        }

        var page = new RepairsViewModel(_bench.Broker(words), _bench.Queue, _bench.Planner, _bench.Models, _bench.Volumes) { OnUi = a => a() };
        await page.RefreshCommand.ExecuteAsync(null);
        page.Waiting.Count(c => c.CanApprove).Should().Be(1);
        page.Waiting.Count(c => !c.HasPlan).Should().Be(3);

        // The drive library: the last good copy takes its place, as it does for a file that is cut short.
        using var pc = new EvidencePc();
        var folder = Directory.CreateDirectory(Path.Combine(pc.Root, "Game")).FullName;
        File.WriteAllText(Path.Combine(folder, "project.godot"), "config_version=5\n");
        var project = pc.Volumes.Pin(folder).Id;
        pc.Volumes.Rename(pc.Volumes.Current().Volumes[0].Id, "Work disk");
        var library = Path.Combine(pc.Data("drives"), "library.json");
        File.WriteAllText(library, "{\"version\":1,\"generation\":9,\"volumes\":[null],\"projects\":[{}]}");
        new VolumeIdentityService(pc.Drives, new VolumeIdentityStore(pc.Data("drives"))).Locate(project)!.State.Should().Be(ProjectState.Ready);

        // A receipt.
        pc.Store.Record(new EvidenceReceipt("rcp-good", project, "unit", EvidenceOutcome.Passed, new[] { new EvidenceInput("a", "b") }, DateTime.UtcNow, DateTime.UtcNow));
        File.WriteAllText(Path.Combine(pc.Data("evidence"), project, "rcp-hole.json"), $"{{\"id\":\"rcp-hole\",\"projectId\":\"{project}\",\"checkId\":\"unit\",\"inputs\":[{{}},null],\"endedUtc\":\"2030-01-01T00:00:00Z\"}}");
        pc.Store.Of(project).Select(r => r.Id).Should().Equal("rcp-good");
        pc.Store.Look(project, "unit", new[] { new EvidenceInput("a", "b") }).Decision.Should().Be("reuse");
    }

    // ---- What a path means

    [Fact]
    public async Task Windows_And_Programs_Are_Protected_Under_Every_Name()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var (toWindows, toPrograms, mine) = (Path.Combine(_bench.Root, "w"), Path.Combine(_bench.Root, "p"), RepairsBench.Write(Path.Combine(_bench.Root, "mine.txt"), 3));
        RepairsBench.Junction(toWindows, windows);
        RepairsBench.Junction(toPrograms, programs);
        try
        {
            OnlyLooks(toWindows, toPrograms, windows, mine);
        }
        finally
        {
            Directory.Delete(toWindows); // not left for anything that tidies up behind the test
            Directory.Delete(toPrograms);
        }

        // The folder is exchanged for a link to another one after the user saw the proposal.
        var (old, kept) = (Path.Combine(_bench.Root, "Old"), Path.Combine(_bench.Root, "Kept"));
        RepairsBench.Write(Path.Combine(old, "notes.txt"), 3);
        var precious = RepairsBench.Write(Path.Combine(kept, "notes.txt"), 5);
        var proposal = _bench.Proposals.Submit(ProposedChangeKind.Rename, new[] { new ProposedItem(Path.Combine(old, "notes.txt"), "gone.txt") }, "tidy").Proposal!;
        Directory.Delete(old, recursive: true);
        RepairsBench.Junction(old, kept);
        var runner = new ChangeProposalRunner(_bench.Proposals, new Moq.Mock<IFileTransferService>().Object, new Moq.Mock<IFileUndoService>().Object, utcNow: () => _bench.Now);

        var done = await runner.ApproveAsync(_bench.Proposals.Load(proposal.Id)!, new[] { 1 });

        done.Changes[0].Outcome.Should().Be(ProposedChangeOutcome.Skipped);
        File.Exists(precious).Should().BeTrue();
    }

    /// <summary>Asks the rules about Windows' own folders. Nothing is changed there.</summary>
    private void OnlyLooks(string toWindows, string toPrograms, string windows, string mine)
    {
        foreach (var item in new[] { @"\\.\" + windows + @"\notepad.exe", "//./" + windows.Replace('\\', '/') + "/notepad.exe", Path.Combine(toWindows, "notepad.exe"), Path.Combine(toPrograms, "Common Files") })
        {
            ChangeProposalRules.CheckItem(ProposedChangeKind.Rename, item, "other").Problem.Should().NotBeNull(item);
        }

        foreach (var folder in new[] { @"\\.\" + windows, toWindows, toPrograms })
        {
            ChangeProposalRules.CheckItem(ProposedChangeKind.Move, mine, folder).Problem.Should().NotBeNull(folder);
        }

        ChangeProposalRules.CheckItem(ProposedChangeKind.Move, mine, _bench.DriveA).Problem.Should().BeNull();
        ChangeProposalRules.CheckItem(ProposedChangeKind.Rename, toWindows, "link").Problem.Should().BeNull("the link itself is the user's own");
    }

    [Fact]
    public async Task What_A_Project_Names_On_Another_Pc_Is_Not_Looked_For()
    {
        // Looking for a file on another PC logs on there. A pipe of this PC stands for it: it notices being opened.
        var name = "wfs-attack-" + Guid.NewGuid().ToString("N");
        async Task<bool> IsAsked(Action look)
        {
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var asked = pipe.WaitForConnectionAsync();
            look();
            return await Task.WhenAny(asked, Task.Delay(100)) == asked;
        }

        (await IsAsked(() => File.Exists(@"\\.\pipe\" + name))).Should().BeTrue("else this test shows nothing");

        string In(string project, string file, string text)
        {
            var path = Path.Combine(_bench.Root, project, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return Path.Combine(_bench.Root, project);
        }

        var godot = In("godot", "project.godot", $"[application]\nrun/main_scene=\"res:////./pipe/{name}\"\n");
        (await IsAsked(() => AssetGraph.Read(godot, unity: false, null, default))).Should().BeFalse();
        (await IsAsked(() => AssetGraph.Look(godot, unity: false, new[] { "res:////./pipe/" + name }, new List<string>(), null, default))).Should().BeFalse();

        var unity = In("unity", @"Packages\manifest.json", $"{{\"dependencies\":{{\"com.evil\":\"file://./pipe/{name}\"}}}}");
        In("unity", @"ProjectSettings\EditorBuildSettings.asset", $"  - enabled: 1\n    path: //./pipe/{name}\n");
        (await IsAsked(() => UnityProject.Read(unity, AssetGraph.Read(unity, unity: true, null, default), Array.Empty<string>()))).Should().BeFalse();

        using var lab = new Toolchain.ToolchainLab();
        lab.Write("ProjectSettings/ProjectVersion.txt", "m_EditorVersion: 6000.0.1f1\n");
        lab.Write("Assets/a.txt", "x");
        lab.Write("Packages/manifest.json", File.ReadAllText(Path.Combine(unity, "Packages", "manifest.json")));
        lab.Pin();
        (await IsAsked(() => lab.Checks().Tools(lab.Id))).Should().BeFalse();

        using var game = new Toolchain.ToolchainLab();
        game.Write("project.godot", "config_version=5\nconfig/features=PackedStringArray(\"4.3\")\n");
        game.Write("export_presets.cfg", $"[preset.0]\nname=\"Windows\"\nplatform=\"Windows Desktop\"\n[preset.0.options]\ncustom_template/release=\"//./pipe/{name}\"\n");
        game.Pin();
        (await IsAsked(() => game.Checks().Tools(game.Id))).Should().BeFalse();
    }

    // ---- Files made to hurt whoever reads them

    public static TheoryData<string> Bombs() => new(Made.Keys);

    private static readonly Dictionary<string, Action<string>> Made = new(StringComparer.Ordinal)
    {
        // One long name comes back in the address of every field below it: 60 KB became 300 MB, and 16 MB are read.
        ["a long name in JSON"] = _ => Fields(PathFormat.Json, "{\"" + new string('k', 200_000) + "\":{" + string.Join(',', Enumerable.Range(0, 4000).Select(i => $"\"{i}\":1")) + "}}"),
        ["a long name in an INI file"] = _ => Fields(PathFormat.Ini, "[" + new string('k', 200_000) + "]\n" + string.Concat(Enumerable.Range(0, 4000).Select(i => $"{i}=v\n"))),
        ["a long name in XML"] = _ => Fields(PathFormat.Xml, "<" + new string('k', 200_000) + ">" + string.Concat(Enumerable.Repeat("<b a=\"1\"/>", 4000)) + "</" + new string('k', 200_000) + ">"),
        ["a Git index that repeats one long path"] = folder =>
        {
            var file = Path.Combine(folder, "index");
            File.WriteAllBytes(file, Index(200_000, 4_000));
            GitIndexFile.Read(file, 20, out var problem).Should().BeNull();
            problem.Should().Contain("too large");
        },
        ["changes on changes in a Git pack"] = folder =>
        {
            var (store, last) = Pack(folder, deltas: 8, each: 60_000_000);
            store.Read(last).Should().BeNull();
            store.Close();
        },
        ["a .gitignore line of stars"] = _ => new GitIgnoreRules(null, string.Empty, string.Concat(Enumerable.Repeat("*a", 20_000)) + "\n*.log\n").Ignores("x.log", false).Should().BeTrue(),

        // The next ones never came back.
        ["a commit that is its own ancestor"] = folder =>
        {
            var id = new string('a', 40);
            Directory.CreateDirectory(Path.Combine(folder, "objects", "aa"));
            Directory.CreateDirectory(Path.Combine(folder, "refs"));
            File.WriteAllText(Path.Combine(folder, "HEAD"), id);
            var text = Encoding.ASCII.GetBytes($"tree {id}\nparent {id}\ncommitter x <x> 1 +0000\n\nx");
            using (var file = new ZLibStream(File.Create(Path.Combine(folder, "objects", "aa", id[2..])), CompressionLevel.Fastest))
            {
                file.Write(Encoding.ASCII.GetBytes($"commit {text.Length}\0"));
                file.Write(text);
            }

            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var store = new GitStore(folder, 1000);
            store.First(GitId.Parse(id, 20)!.Value, stop.Token).Should().BeNull();
            store.Close();
        },
        ["settings of a Unity player with empty lines"] = _ => Look(typeof(ExportChecks), "Il2CppPattern", "scriptingBackend:\n" + string.Concat(Enumerable.Repeat("  a: 1\n\n\n\n\n\n", 200))),
        ["code that begins a test macro again and again"] = _ => Look(typeof(ProjectGraph), "UnrealTestPattern", string.Concat(Enumerable.Repeat("IMPLEMENT_", 50_000))),
        ["a version that is a book"] = _ => VersionRule.Fits(new string('a', 400_000), "20.1.0").Should().BeNull(),
        ["a script with one endless command"] = folder =>
        {
            var script = Path.Combine(folder, "a.cmd");
            File.WriteAllText(script, string.Concat(Enumerable.Repeat("cmd ", 60_000)) + "\r\n");
            var home = new KnownVolume("vol-1", 1, VolumeMatch.Unique) { Root = @"R:\", LastRoot = @"R:\", PastRoots = "Q:;R:" };
            TaskPaths.Read(new[] { new ScheduledTaskText("t", $"<Task><Actions><Exec><Command>{script}</Command></Exec></Actions></Task>", null) }, home, new VolumeSnapshot(1, DateTime.UtcNow, new[] { home }, Array.Empty<KnownProject>())).Should().BeEmpty();
        },
        ["a test report of suites in suites"] = folder =>
        {
            var file = Path.Combine(folder, "results.xml");
            File.WriteAllText(file, "<test-run>" + string.Concat(Enumerable.Repeat("<s>", 60_000)) + string.Concat(Enumerable.Repeat("<test-case name=\"a\"/>", 60_000)) + string.Concat(Enumerable.Repeat("</s>", 60_000)) + "</test-run>");
            var read = EngineTestResults.Read(ProjectFiles.List(folder, generated: false, default));
            read.Tests.Should().BeEmpty();
            read.Problems.Should().ContainSingle();
        },
        ["one suite with very many tests"] = folder =>
        {
            var file = Path.Combine(folder, "results.xml");
            File.WriteAllText(file, "<test-run><test-suite><properties><property name=\"Category\" value=\"gate:physics\"/></properties>" + string.Concat(Enumerable.Range(0, 60_000).Select(n => $"<test-case fullname=\"t{n}\"/>")) + "</test-suite></test-run>");
            EngineTestResults.Read(ProjectFiles.List(folder, generated: false, default)).Tests.Should().HaveCount(60_000).And.OnlyContain(t => t.Categories.Count == 1);
        },
        ["a list of projects that is computed without end"] = folder =>
        {
            var file = Path.Combine(folder, "hub.db");
            using (var made = new SqliteRows.Database(file, 0x2 | 0x4))
            {
                made.Run("CREATE VIEW projects AS WITH RECURSIVE n(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM n) SELECT 'p' || x AS path, 'd' AS data FROM n");
            }

            FluentActions.Invoking(() => SqliteRows.Read(file, new SqliteTable("projects", "path", "data"))).Should().Throw<IOException>();
        },

        // These ended the whole check of the project they are in.
        ["a package list that is no list"] = folder =>
        {
            Directory.CreateDirectory(Path.Combine(folder, "Packages"));
            File.WriteAllText(Path.Combine(folder, "Packages", "manifest.json"), "[]");
            AssetGraph.Read(folder, unity: true, null, default).LostPaths.Should().BeEmpty();
        },
        ["a test report without tests"] = folder =>
        {
            File.WriteAllText(Path.Combine(folder, "index.json"), "{\"reportCreatedOn\":\"2026.01.02-03.04.05\"}");
            EngineTestResults.Read(ProjectFiles.List(folder, generated: false, default)).Problems.Should().ContainSingle();
        },

        // Each bracket goes deeper into the program's own memory; it was still at it after half a minute.
        ["brackets in brackets in TOML"] = _ => FluentActions.Invoking(() => ServerList.Read("a = " + new string('[', 200_000), new AssistantFile("config.toml", "mcp_servers") { IsToml = true })).Should().Throw<FormatException>(),
    };

    [Theory]
    [MemberData(nameof(Bombs))]
    public async Task A_Small_File_Takes_Neither_All_The_Time_Nor_All_The_Memory(string what)
    {
        var folder = Directory.CreateDirectory(Path.Combine(_bench.Root, "bomb")).FullName;
        long taken = 0;
        var work = Task.Factory.StartNew(
            () =>
            {
                var before = GC.GetAllocatedBytesForCurrentThread();
                Made[what](folder);
                taken = GC.GetAllocatedBytesForCurrentThread() - before;
            },
            TaskCreationOptions.LongRunning);

        (await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(30)))).Should().BeSameAs(work, what + " is given up in the end");
        await work;
        taken.Should().BeLessThan(450_000_000, what);
    }

    private static void Fields(PathFormat format, string text) => FluentActions.Invoking(() => PathFields.Read(format, text)).Should().Throw<FormatException>();

    private static void Look(Type type, string pattern, string text) =>
        ((Regex)type.GetMethod(pattern, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null)!).IsMatch(text).Should().BeFalse();

    /// <summary>A Git index of version 4, where an entry only says how it differs from the one before.</summary>
    private static byte[] Index(int path, int entries)
    {
        using var stream = new MemoryStream();
        stream.Write("DIRC"u8);
        Number(stream, 4);
        Number(stream, (uint)entries);
        for (var i = 0; i < entries; i++)
        {
            stream.Write(new byte[60]);
            stream.Write(new byte[] { 0x0F, 0xFF, 0 });
            stream.Write(i == 0 ? Encoding.ASCII.GetBytes(new string('p', path)) : Array.Empty<byte>());
            stream.WriteByte(0);
        }

        stream.Write(new byte[20]);
        return stream.ToArray();
    }

    /// <summary>A pack with an empty tree and changes to it, one on the other, each a few KB there and very large when read.</summary>
    private static (GitObjects Store, GitId Last) Pack(string folder, int deltas, int each)
    {
        var place = Directory.CreateDirectory(Path.Combine(folder, "objects", "pack")).FullName;
        using var pack = new MemoryStream();
        pack.Write("PACK"u8);
        Number(pack, 2);
        Number(pack, (uint)deltas + 1);
        var offsets = new List<long>();
        for (var i = 0; i <= deltas; i++)
        {
            offsets.Add(pack.Position);
            var size = i == 0 ? 0 : each;
            var type = i == 0 ? 2 : 6;
            var rest = size >> 4;
            pack.WriteByte((byte)((type << 4) | (size & 15) | (rest > 0 ? 0x80 : 0)));
            for (; rest > 0; rest >>= 7)
            {
                pack.WriteByte((byte)((rest & 0x7F) | (rest > 0x7F ? 0x80 : 0)));
            }

            if (i > 0)
            {
                var back = offsets[i] - offsets[i - 1];
                var bytes = new Stack<byte>();
                bytes.Push((byte)(back & 0x7F));
                while ((back >>= 7) > 0)
                {
                    bytes.Push((byte)(0x80 | (--back & 0x7F)));
                }

                pack.Write(bytes.ToArray());
            }

            using var content = new ZLibStream(pack, CompressionLevel.Fastest, leaveOpen: true);
            var part = new byte[1 << 20];
            for (var left = size; left > 0; left -= part.Length)
            {
                content.Write(part, 0, Math.Min(left, part.Length));
            }
        }

        pack.Write(new byte[20]);
        File.WriteAllBytes(Path.Combine(place, "pack-a.pack"), pack.ToArray());
        using var index = new MemoryStream();
        index.Write(new byte[] { 0xFF, 0x74, 0x4F, 0x63 });
        Number(index, 2);
        for (var i = 0; i < 256; i++)
        {
            Number(index, (uint)Math.Min(i, deltas + 1));
        }

        byte[] Id(int i) => new[] { (byte)(i + 1) }.Concat(new byte[19]).ToArray();
        Enumerable.Range(0, deltas + 1).ToList().ForEach(i => index.Write(Id(i)));
        index.Write(new byte[4 * (deltas + 1)]);
        offsets.ForEach(o => Number(index, (uint)o));
        index.Write(new byte[40]);
        File.WriteAllBytes(Path.Combine(place, "pack-a.idx"), index.ToArray());
        return (new GitObjects(Path.Combine(folder, "objects"), 20), GitId.From(Id(deltas)));
    }

    private static void Number(Stream stream, uint value) => stream.Write(new[] { (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value });

    private sealed record PlanFile(RepairPlan Plan, string Digest);

    /// <summary>The access bench as a part of this test.</summary>
    private sealed class AccessPc : AccessBench
    {
        public new VolumeIdentityService Volumes => base.Volumes;

        public new FakeOwners Owners => base.Owners;

        public RepairPlan RefusedFolder()
        {
            var folder = Directory.CreateDirectory(Path.Combine(Work, "Game", "Saves")).FullName;
            Volumes.Pin(Path.GetDirectoryName(folder)!);
            Rule(folder, Me, FileSystemRights.WriteData, AccessControlType.Deny);
            return Plans.Load(Service.Diagnose(Ref(folder), AccessOperation.Write).PlanId!)!;
        }

        public RepairPlan HeldFile()
        {
            Owners.Says = () => new[] { new LockOwner(Environment.ProcessId, 5, "Editor") { Kind = LockOwnerKind.App, CanClose = true, SameUser = true, SameSession = true } };
            Probe.TrySays = WindowsError.SharingViolation;
            return Plans.Load(Service.Diagnose(Ref(NewFile()), AccessOperation.Write).PlanId!)!;
        }
    }
}
