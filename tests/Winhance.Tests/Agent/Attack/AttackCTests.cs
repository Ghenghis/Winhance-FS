using System.IO;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.AgentApp.Board;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.Tests.Agent.DriveCare;
using Winhance.Tests.Agent.Repairs;

namespace Winhance.Tests.Agent.Attack;

/// <summary>What broke when it was interrupted, done twice at once, or given old, later or damaged files and a wrong clock.</summary>
public sealed class AttackCTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "winhance-attack-c-" + Guid.NewGuid().ToString("N"))).FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void What_One_Program_Writes_Is_Kept_Though_Another_Reads_The_File_Just_Then()
    {
        var file = Path.Combine(_root, "a.json");
        AgentFiles.Write(file, new[] { "old" });
        WhileRead(file, FileShare.ReadWrite | FileShare.Delete, () => AgentFiles.Write(file, new[] { "new" }));
        AgentFiles.Read<string[]>(file).Should().Equal("new");

        // A pin is saved while an assistant's server reads the library, as the server before this one does.
        using var bench = new RepairsBench();
        var library = Path.Combine(bench.Root, "library");
        Directory.CreateDirectory(Path.Combine(bench.DriveA, "game"));
        bench.Volumes.Current();
        WhileRead(Path.Combine(library, "library.json"), FileShare.Read, () => bench.Volumes.Pin(Path.Combine(bench.DriveA, "game")));
        new VolumeIdentityStore(library).Load()!.Projects.Should().ContainSingle("the page said that it is pinned");

        // An approved proposal is marked as done while proposal_status of 2.3.2 reads it.
        var queue = new ChangeProposalQueue(Path.Combine(_root, "proposals"));
        var target = RepairsBench.Write(Path.Combine(_root, "old.txt"), 10);
        var proposal = queue.Submit(ProposedChangeKind.Recycle, new[] { new ProposedItem(target, null) }, "old").Proposal!;
        WhileRead(Path.Combine(queue.Folder, proposal.Id + ".json"), FileShare.Read, () => queue.Save(proposal with { State = ProposalState.Done }));
        queue.Load(proposal.Id)!.State.Should().Be(ProposalState.Done, "or it would wait for the user again after it ran");
    }

    [Fact]
    public void A_File_That_Cannot_Be_Opened_For_A_Moment_Is_Not_Taken_For_An_Empty_One()
    {
        using var pc = new FakePc();
        pc.Connect(pc.Home, "System", 0, external: false);
        pc.Aliases.Set("one", pc.Root);
        WhileRead(Path.Combine(pc.Data, "aliases.json"), FileShare.None, () => pc.Aliases.Set("two", pc.Root));
        pc.Aliases.All().Select(a => a.Name).Should().Equal("one", "two");
    }

    [Fact]
    public void A_List_That_Could_Not_Be_Read_Is_Not_Written_Over()
    {
        using var pc = new FakePc();
        pc.Connect(pc.Home, "System", 0, external: false);
        pc.Aliases.Set("one", pc.Root);
        var add = () => pc.Aliases.Set("two", pc.Root);
        using (new FileStream(Path.Combine(pc.Data, "aliases.json"), FileMode.Open, FileAccess.Read, FileShare.Delete))
        {
            add.Should().Throw<IOException>("it looked empty only because another program had it").WithMessage("*Try again*");
        }

        pc.Aliases.All().Select(a => a.Name).Should().Equal("one");
        add();
        pc.Aliases.All().Select(a => a.Name).Should().Equal("one", "two");
    }

    [Fact]
    public void One_Damaged_Record_Does_Not_Hide_The_Other_Jobs()
    {
        using var jobs = new AgentJobs(_root);
        var good = jobs.Start("plan", "k", async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return 1;
        });
        File.WriteAllText(Path.Combine(_root, "job-" + new string('a', 32) + ".json"), "{}");
        File.WriteAllText(Path.Combine(_root, "job-" + new string('b', 32) + ".json"), File.ReadAllText(Path.Combine(_root, good.JobId + ".json")).Replace(good.JobId, "job-" + new string('b', 32), StringComparison.Ordinal).Replace("\"subscribers\":{", "\"subscribers\":null,\"x\":{", StringComparison.Ordinal));
        jobs.Jobs().Should().ContainSingle().Which.Status.JobId.Should().Be(good.JobId);
        jobs.Stop(good.JobId);
        SpinWait.SpinUntil(() => jobs.Status(good.JobId)?.EndedUtc != null, TimeSpan.FromSeconds(20)).Should().BeTrue("its last note is written before the folder goes");
    }

    [Fact]
    public void A_Library_Of_A_Later_Version_Is_Never_Written_Over()
    {
        using var bench = new RepairsBench();
        bench.Volumes.Rename(bench.Id("A"), "Games");
        var store = Path.Combine(bench.Root, "library");
        var file = Path.Combine(store, "library.json");
        var later = File.ReadAllText(file).Replace("\"version\": 1", "\"version\": 2", StringComparison.Ordinal).Replace("\"Unique\"", "\"UniqueByModel\"", StringComparison.Ordinal);
        File.WriteAllText(file, later);
        File.WriteAllText(file + ".bak", later);
        var old = new VolumeIdentityService(bench, new VolumeIdentityStore(store));
        old.Current().Volumes.Should().HaveCount(3, "it still works with the drives it sees");
        old.Rename(old.Current().Volumes[0].Id, "Mine");
        File.ReadAllText(file).Should().Be(later);
        File.ReadAllText(file + ".bak").Should().Be(later);
    }

    [Fact]
    public void A_Library_With_A_Hole_In_It_Is_Read_From_Its_Good_Copy()
    {
        using var bench = new RepairsBench();
        bench.Volumes.Rename(bench.Id("A"), "One");
        bench.Volumes.Rename(bench.Id("A"), "Two");
        var file = Path.Combine(bench.Root, "library", "library.json");
        File.WriteAllText(file, "{\"version\":1,\"generation\":1,\"volumes\":[null],\"projects\":[{}]}");
        new VolumeIdentityService(bench, new VolumeIdentityStore(Path.Combine(bench.Root, "library"))).Current().Volumes.Select(v => v.Nickname).Should().Contain("One");
    }

    [Fact]
    public void A_Pin_That_Cannot_Be_Saved_Is_Not_Called_Done()
    {
        using var bench = new RepairsBench();
        Directory.CreateDirectory(Path.Combine(bench.DriveA, "game"));
        bench.Volumes.Current();
        var file = Path.Combine(bench.Root, "library", "library.json");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        FluentActions.Invoking(() => bench.Volumes.Pin(Path.Combine(bench.DriveA, "game"))).Should().Throw<UnauthorizedAccessException>();
        bench.Volumes.Current().Projects.Should().BeEmpty("after the next start it would be gone anyway");

        // Looking at the drives goes on without the file.
        bench.Detach("B");
        bench.Volumes.Current().Volumes.Count(v => v.IsOnline).Should().Be(2);
    }

    [Fact]
    public async Task One_Record_Of_Another_Version_Does_Not_Take_Away_The_Undo_Of_The_Others()
    {
        using var bench = new RepairsBench();
        var word = new WordOperation("patch_refs");
        (word.Words["one"], word.Words["two"]) = ("a", "a");
        await bench.ApproveAndRun(bench.Broker(word), bench.Propose("patch_refs", WordOperation.Step("one", "a", "b")));
        var file = Directory.GetFiles(bench.RunsFolder, "run-*.jsonl").Single();
        await bench.ApproveAndRun(bench.Broker(word), bench.Propose("patch_refs", WordOperation.Step("two", "a", "b")));

        // A later version wrote a kind of line this one does not know, with the same key.
        var (last, text) = (string.Empty, new StringBuilder());
        foreach (var line in File.ReadAllLines(file).Select(l => l[65..].Replace("\"kind\":\"Applied\"", "\"kind\":\"Paused\"", StringComparison.Ordinal)))
        {
            last = bench.Seal.Of(last + line);
            text.Append(last).Append(' ').Append(line).Append('\n');
        }

        File.WriteAllText(file, text.ToString());
        var runs = bench.Broker(word).Runs();
        runs.Select(r => r.State).Should().BeEquivalentTo(new[] { RepairRunState.Done, RepairRunState.Unverified });
        (await bench.Broker(word).UndoAsync(runs.Single(r => r.State == RepairRunState.Done).Id)).Run!.State.Should().Be(RepairRunState.Undone);
        (await bench.Broker(word).UndoAsync(Path.GetFileNameWithoutExtension(file))).Run.Should().BeNull();
        word.Words.Should().BeEquivalentTo(new Dictionary<string, string> { ["one"] = "b", ["two"] = "a" });
    }

    [Fact]
    public async Task A_Repair_Whose_Record_Could_Not_Be_Begun_Can_Be_Approved_Again()
    {
        using var bench = new RepairsBench();
        var word = new WordOperation("patch_refs");
        word.Words["one"] = "a";
        var proposal = bench.Propose("patch_refs", WordOperation.Step("one", "a", "b"));
        var (good, blocked) = (bench.Seal, RepairsBench.Write(Path.Combine(_root, "blocked"), 1));
        bench.Seal = new RepairSeal(Path.Combine(blocked, "repair.key"), adminOnly: false);
        var stopped = await bench.ApproveAndRun(bench.Broker(word), proposal);
        stopped.Ruling.Reason.Should().Contain("could not be written");
        word.Ran.Should().BeEmpty();

        bench.Seal = good;
        (await bench.ApproveAndRun(bench.Broker(word), proposal)).Run!.State.Should().Be(RepairRunState.Done);
    }

    [Fact]
    public async Task A_Step_Nobody_Knows_About_Is_Never_Called_Undone()
    {
        using var bench = new RepairsBench();
        var word = new WordOperation("patch_refs");
        (word.Words["one"], word.Words["two"], word.Words["three"]) = ("a", "a", "c");
        await bench.ApproveAndRun(bench.Broker(word), bench.Propose("patch_refs", WordOperation.Step("one", "a", "b"), WordOperation.Step("two", "a", "b"), WordOperation.Step("three", "a", "b")));

        // The PC stopped while the second step was made; the user lets it go on, and then takes it back.
        bench.CrashAfter("Prepared");
        word.Words["three"] = "a";
        var broker = bench.Broker(word);
        var id = broker.Runs().Single().Id;
        (await broker.ContinueAsync(id)).Run!.State.Should().NotBe(RepairRunState.Done);
        var undone = (await broker.UndoAsync(id)).Run!;
        word.Words.Should().BeEquivalentTo(new Dictionary<string, string> { ["one"] = "a", ["two"] = "b", ["three"] = "a" }, "how the second was before is not known");
        undone.State.Should().Be(RepairRunState.PartlyUndone);
        bench.Queue.List().Single().Summary.Should().Contain("1 steps could not be taken back");
    }

    [Fact]
    public async Task Undo_Of_A_Copy_That_Ended_Between_Its_Name_And_Its_Note_Leaves_Nothing_Behind()
    {
        using var bench = new RepairsBench();
        for (var i = 0; i < 3; i++)
        {
            RepairsBench.Write(Path.Combine(bench.DriveA, "src", $"{i}.bin"), 2000, i);
        }

        var plan = bench.Planner.PlanCopy(Path.Combine(bench.DriveA, "src"), Path.Combine(bench.DriveB, "dst"));
        await bench.ApproveAndRun(bench.Broker(), bench.Propose(plan));

        // As if the PC stopped while the second file had its name and nothing had noted it.
        bench.CrashAfter("Prepared");
        var log = Directory.GetFiles(bench.Copies, "man-*.log").Single();
        var lines = File.ReadAllLines(log).ToList();
        lines.RemoveRange(lines.FindIndex(l => l.Contains("\"done\"", StringComparison.Ordinal)) + 1, lines.Count - lines.FindIndex(l => l.Contains("\"done\"", StringComparison.Ordinal)) - 1);
        File.WriteAllText(log, string.Concat(lines.Select(l => l + "\n")));
        var copy = Path.Combine(bench.DriveB, "dst", "src");
        File.Delete(Path.Combine(copy, "2.bin"));

        var broker = bench.Broker();
        var outcome = await broker.UndoAsync(broker.Runs().Single().Id);
        outcome.Run!.State.Should().Be(RepairRunState.Undone);
        Directory.Exists(copy).Should().BeFalse("the page says that the copy was taken back");
    }

    [Fact]
    public async Task After_A_Crash_The_Assistant_Is_Not_Told_That_The_Repair_Still_Runs()
    {
        using var bench = new RepairsBench();
        var word = new WordOperation("patch_refs");
        (word.Words["one"], word.Words["two"]) = ("a", "a");
        var proposal = bench.Propose("patch_refs", WordOperation.Step("one", "a", "b"), WordOperation.Step("two", "a", "b"));
        word.During = _ =>
        {
            bench.Broker(word).Settle();
            bench.Queue.List().Single().State.Should().Be(RepairProposalState.Running, "it does run");
        };
        await bench.ApproveAndRun(bench.Broker(word), proposal);
        bench.CrashAfter("Verified");
        bench.Queue.Record(proposal.Id, RepairProposalState.Running, "It is running.");
        bench.Broker(word).Settle();
        bench.Queue.List().Single().Should().Match<RepairProposal>(p => p.State == RepairProposalState.Partial && p.Summary == "Not finished: 2 of 2 steps are done and checked.");
    }

    [Fact]
    public async Task One_Look_That_Goes_Wrong_Does_Not_End_A_Watch()
    {
        var looks = 0;
        var board = new Mock<IAgentBoard>();
        board.Setup(b => b.Read(It.IsAny<CancellationToken>())).Returns(() => ++looks == 1 ? throw new InvalidOperationException("a file nobody thought of") : new BoardState(DateTime.UtcNow, Array.Empty<BoardProject>(), Array.Empty<BoardFinding>()));
        using var agents = new AgentWatchService(board.Object, null, null, folder: _root, interval: TimeSpan.FromMilliseconds(5));
        var asked = 0;
        var queue = new Mock<IRepairQueue>();
        queue.Setup(q => q.List()).Returns(() =>
        {
            asked++;
            return Array.Empty<RepairProposal>();
        });

        // What goes wrong at the start also keeps this test from clearing old files of the PC's own data folder.
        using var repairs = new RepairWatchService(queue.Object, null, null, interval: TimeSpan.FromMilliseconds(5), atStart: () => throw new InvalidOperationException("a file nobody thought of"));
        await agents.StartAsync(CancellationToken.None);
        await repairs.StartAsync(CancellationToken.None);
        SpinWait.SpinUntil(() => (Volatile.Read(ref looks) > 2 && Volatile.Read(ref asked) > 2) || agents.ExecuteTask!.IsCompleted || repairs.ExecuteTask!.IsCompleted, TimeSpan.FromSeconds(20));
        agents.ExecuteTask!.IsCompleted.Should().BeFalse();
        repairs.ExecuteTask!.IsCompleted.Should().BeFalse();
        await agents.StopAsync(CancellationToken.None);
        await repairs.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void An_Error_Counts_Also_When_The_Clock_Was_Set_Back()
    {
        using var pc = new FakePc();
        var id = pc.Connect(@"Q:\", "Games", 5);
        pc.Health.Of(id).State.Should().Be(VolumeIoState.Healthy);

        // The PC started five hours ahead, as after another system on it, and Windows set the clock right.
        pc.Now = pc.Now.AddHours(-5);
        var disk = pc.Attached[5];
        pc.Attached[5] = disk with { ArrivedUtc = SystemStorageSignals.Since(disk.ArrivedUtc, pc.Now, TimeSpan.FromMinutes(10)) };
        pc.Log.Add(new StorageEvent(pc.Now, StorageSignal.Error, disk.Device, null));
        pc.Health.Of(id).State.Should().Be(VolumeIoState.Stop, "the look from before is not five hours fresh");
        SystemStorageSignals.Since(pc.Now.AddHours(-1), pc.Now, TimeSpan.FromHours(3)).Should().Be(pc.Now.AddHours(-1), "otherwise Windows' own answer counts");
    }

    [Fact]
    public void The_Sockets_Are_Shown_Though_They_Cannot_Be_Remembered()
    {
        using var pc = new FakePc();
        pc.Connect(@"Q:\", "Games", 5);
        pc.Links[5] = new UsbLinkReading(true) { Speed = 3, Hubs = new[] { new UsbHubStep("root", "Root hub", 1, IsRoot: true) } };
        var blocked = RepairsBench.Write(Path.Combine(_root, "blocked"), 1);
        new PortGuide(pc.Volumes, pc, pc, remember: true, Path.Combine(blocked, "drivecare")).Read().Ports.Should().ContainSingle();
    }

    [Fact]
    public void A_Damaged_Line_Of_A_Storage_Plan_Is_Left_Out()
    {
        var store = new StoragePlanStore(_root);
        var id = StoragePlanStore.NewId();
        var line = JsonSerializer.Serialize(new StorageOmission("a", 1, 1, StorageClass.Unknown, "why"), AgentFiles.Json);
        File.WriteAllLines(Path.Combine(_root, id + ".omissions.jsonl"), new[] { line, line[..10], line });
        store.Omissions(id).Should().HaveCount(2);
    }

    /// <summary>Does something while another program has a file open for a tenth of a second.</summary>
    private static void WhileRead(string file, FileShare share, Action work)
    {
        var reader = new FileStream(file, FileMode.Open, FileAccess.Read, share);
        var closes = Task.Run(async () =>
        {
            await Task.Delay(100);
            reader.Dispose();
        });
        work();
        closes.GetAwaiter().GetResult();
    }
}
