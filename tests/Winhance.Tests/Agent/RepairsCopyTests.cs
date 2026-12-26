using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Xunit;

namespace Winhance.Tests.Agent.Repairs;

/// <summary>Verified copies and moving models (agent contract WF-23, WF-37), on two made-up drives in a temporary folder.</summary>
public sealed class RepairsCopyTests : IDisposable
{
    private const int Chunk = 64 * 1024;

    private readonly RepairsBench _bench = new();

    private string Game => Path.Combine(_bench.DriveA, "Game");

    private string Copied => Path.Combine(_bench.DriveB, "Backup", "Game");

    public void Dispose() => _bench.Dispose();

    private RepairPlan Plan(string? source = null) => _bench.Planner.PlanCopy(source ?? Game, Path.Combine(_bench.DriveB, "Backup"));

    private Task<RepairOutcome> Run(RepairPlan plan, RepairBroker? broker = null) => _bench.ApproveAndRun(broker ?? _bench.Broker(), _bench.Propose(plan));

    private static byte[] Hash(string path) => SHA256.HashData(File.ReadAllBytes(path));

    private string Summary(RepairRun run, int step = 0) => _bench.Copy.Details(run.Plan!, run.Plan!.Steps[step]).Summary!;

    [Fact]
    public async Task A_Copy_Keeps_Everything_And_Leaves_The_Originals_Alone()
    {
        var game = Path.Combine(_bench.Root, "Projects", "Game"); // on the PC's own drive, pinned
        var big = RepairsBench.Write(Path.Combine(game, "Assets", "world.bin"), (3 * Chunk) + 77);
        var small = RepairsBench.Write(Path.Combine(game, "notes.txt"), 10);
        var empty = RepairsBench.Write(Path.Combine(game, "empty.dat"), 0);
        Directory.CreateDirectory(Path.Combine(game, "Saves", "none yet"));
        File.WriteAllText(small + ":author", "me");
        var old = new DateTime(2019, 7, 1, 10, 20, 30, DateTimeKind.Utc);
        foreach (var file in new[] { big, small, empty })
        {
            File.SetCreationTimeUtc(file, old.AddDays(-1));
            File.SetLastWriteTimeUtc(file, old);
        }

        Directory.SetLastWriteTimeUtc(Path.Combine(game, "Assets"), old);
        File.SetAttributes(small, FileAttributes.ReadOnly | FileAttributes.Hidden);
        var project = _bench.Volumes.Pin(game).Id;
        var plan = Plan(game);
        plan.Steps.Single().Before.Should().Contain("3 files");
        plan.Steps.Single().After.Should().Contain(Copied).And.Contain("originals stay");
        plan.Volumes.Keys.Should().BeEquivalentTo(_bench.Id("PC"), _bench.Id("B"));
        Directory.Exists(Path.Combine(_bench.DriveB, "Backup")).Should().BeFalse("a plan changes nothing");

        var run = (await Run(plan)).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        foreach (var file in new[] { big, small, empty })
        {
            var copy = Path.Combine(Copied, Path.GetRelativePath(game, file));
            Hash(copy).Should().Equal(Hash(file));
            File.GetLastWriteTimeUtc(copy).Should().Be(old);
            File.GetCreationTimeUtc(copy).Should().Be(old.AddDays(-1));
            File.GetLastWriteTimeUtc(file).Should().Be(old);
        }

        File.ReadAllText(Path.Combine(Copied, "notes.txt:author")).Should().Be("me");
        File.GetAttributes(Path.Combine(Copied, "notes.txt")).Should().HaveFlag(FileAttributes.ReadOnly).And.HaveFlag(FileAttributes.Hidden);
        Directory.Exists(Path.Combine(Copied, "Saves", "none yet")).Should().BeTrue();
        Directory.GetLastWriteTimeUtc(Path.Combine(Copied, "Assets")).Should().Be(old);
        Directory.EnumerateFiles(_bench.DriveB, ".wfs-*", SearchOption.AllDirectories).Should().BeEmpty("nothing of the copying itself is left");
        Directory.EnumerateDirectories(_bench.Copies, "restore-*").Should().BeEmpty();

        // The restore check is a separate step with its own receipt.
        Summary(run).Should().StartWith("3 of 3 files copied and read back.").And.Contain("restored to this PC as a test");
        var receipt = _bench.Evidence.Of(project).Single();
        receipt.CheckId.Should().Be("restore-check");
        receipt.Numbers["restoredFiles"].Should().Be(3);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task A_Disconnect_Goes_On_Only_On_The_Same_Drives_After_Checking_The_Chunks_There(bool damaged, int chunksKept)
    {
        RepairsBench.Write(Path.Combine(Game, "a.bin"), 100);
        var world = RepairsBench.Write(Path.Combine(Game, "world.bin"), (5 * Chunk) + 9);
        _bench.Copy.ChunkDone = (_, at) =>
        {
            if (at == 2 * Chunk)
            {
                _bench.Detach("B");
            }
        };
        var broker = _bench.Broker();
        var stopped = (await Run(Plan(), broker)).Run!;

        stopped.State.Should().Be(RepairRunState.Stopped);
        stopped.Problem.Should().Contain("Media B was disconnected").And.Contain("continue");
        stopped.Continue!.MayRun.Should().BeFalse("the drive is away");
        File.Exists(Path.Combine(Copied, "world.bin")).Should().BeFalse("an unfinished file never has the real name");
        var part = Directory.GetFiles(Copied, ".wfs-*.part").Single();
        _bench.Copy.ChunkDone = null;

        // Another disk under the same letter, with the same folders on it, is not the destination.
        _bench.Attach("B", _bench.DriveB, identity: "X");
        (await broker.ContinueAsync(stopped.Id)).Ruling.Decision.Should().Be(RepairDecision.Replan);
        File.Exists(part).Should().BeTrue();

        // The same disk comes back, once with a chunk that did not survive.
        _bench.Attach("B", _bench.DriveB);
        if (damaged)
        {
            using var file = File.OpenWrite(part);
            file.Position = Chunk + 5;
            file.WriteByte((byte)~File.ReadAllBytes(world)[Chunk + 5]);
        }

        var written = new List<long>();
        _bench.Copy.ChunkDone = (_, at) => written.Add(at);
        var done = (await _bench.Broker().ContinueAsync(stopped.Id)).Run!;

        done.State.Should().Be(RepairRunState.Done, done.Problem);
        written.First().Should().Be((chunksKept + 1) * Chunk, "good chunks are not copied again");
        Hash(Path.Combine(Copied, "world.bin")).Should().Equal(Hash(world));
        File.Exists(part).Should().BeFalse();
    }

    [Fact]
    public async Task Nothing_Is_Overwritten_Though_It_Appears_Meanwhile()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        RepairsBench.Write(Path.Combine(Game, "b.txt"), 10);
        var plan = Plan();
        var broker = _bench.Broker();
        var theirs = Path.Combine(Copied, "b.txt");
        _bench.Copy.Written = _ => File.WriteAllText(theirs, "mine");

        var run = (await Run(plan, broker)).Run!;

        run.State.Should().Be(RepairRunState.Stopped);
        run.Problem.Should().Contain("b.txt").And.Contain("not overwritten").And.Contain("not a complete copy");
        File.ReadAllText(theirs).Should().Be("mine");
        Summary(run).Should().StartWith("1 of 2 files").And.Contain("not a complete copy").And.NotContain("backup");
        this.Invoking(t => t.Plan()).Should().Throw<InvalidOperationException>().WithMessage("*there already*");
    }

    [Fact]
    public async Task What_Is_Read_Back_Must_Be_What_Was_Written()
    {
        var file = RepairsBench.Write(Path.Combine(Game, "a.bin"), Chunk);
        _bench.Copy.Written = handle => RandomAccess.Write(handle, new byte[] { (byte)~File.ReadAllBytes(file)[7] }, 7); // a failing disk
        var broker = _bench.Broker();

        var run = (await Run(Plan(), broker)).Run!;

        run.State.Should().Be(RepairRunState.Stopped);
        run.Problem.Should().Contain("read back").And.Contain("not a complete copy");
        Directory.GetFiles(Copied).Should().BeEmpty("a bad copy gets no name");

        _bench.Copy.Written = null;
        (await broker.ContinueAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Done);
    }

    [Fact]
    public async Task A_Locked_Or_Changed_Original_Leaves_A_Copy_That_Is_Not_Complete()
    {
        var locked = RepairsBench.Write(Path.Combine(Game, "locked.db"), 10);
        var changed = RepairsBench.Write(Path.Combine(Game, "changed.txt"), 10);
        RepairsBench.Write(Path.Combine(Game, "fine.txt"), 10);
        var plan = Plan();
        File.AppendAllText(changed, "more");
        var broker = _bench.Broker();
        RepairRun run;
        using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            run = (await Run(plan, broker)).Run!;
        }

        run.Problem.Should().Contain("2 files of 3").And.Contain("not a complete copy");
        run = (await broker.ContinueAsync(run.Id)).Run!;
        run.Problem.Should().Contain("1 file of 3").And.Contain("changed since the plan");
        run.State.Should().Be(RepairRunState.Stopped);
        Directory.GetFiles(Copied).Select(Path.GetFileName).Should().BeEquivalentTo("fine.txt", "locked.db");
    }

    [Fact]
    public async Task What_Is_Left_Out_Is_Listed()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        var outside = Path.Combine(_bench.DriveA, "Outside");
        RepairsBench.Write(Path.Combine(outside, "secret.txt"), 10);
        RepairsBench.Junction(Path.Combine(Game, "link"), outside);

        var plan = Plan();
        plan.Notes[0].Should().Contain("Left out").And.Contain("1 link");
        var run = (await Run(plan)).Run!;

        run.State.Should().Be(RepairRunState.Done);
        Directory.Exists(Path.Combine(Copied, "link")).Should().BeFalse();
        _bench.Copy.Details(plan, plan.Steps[0]).Lines[0].Should().Contain("link").And.Contain(outside);
        Summary(run).Should().Contain("left out by plan");
    }

    [Fact]
    public void A_Plan_Needs_Room_And_A_Sensible_Place()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        void Refused(string source, string into, string why) => _bench.Planner.Invoking(p => p.PlanCopy(source, into)).Should().Throw<InvalidOperationException>().WithMessage(why);

        Refused(Game, Path.Combine(Game, "inside"), "*into itself*");
        Refused(Game, Environment.GetFolderPath(Environment.SpecialFolder.Windows), "*part of Windows*");
        Refused(Path.Combine(_bench.DriveA, "none"), _bench.DriveB, "*does not exist*");
        Refused("Game", _bench.DriveB, "*full path*");
        Refused(Path.Combine(Environment.SystemDirectory, "config"), _bench.DriveB, "*part of Windows*");
        _bench.Attach("B", _bench.DriveB, identity: "A"); // a clone of drive A
        Refused(Game, _bench.DriveB, "*same identity*");
        _bench.Detach("B");
        _bench.Volumes.Forget(_bench.Volumes.Current().Volumes.First(v => v.Label == "Media A").Id);
        _bench.Attach("B", _bench.DriveB);
        _bench.Free = 1000;
        Refused(Game, _bench.DriveB, "*free*needs*");
    }

    [Fact]
    public async Task Room_That_Is_Gone_Stops_Before_Anything_Is_Copied()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        var broker = _bench.Broker();
        var proposal = _bench.Propose(Plan());
        _bench.Free = 1000;

        var outcome = await _bench.ApproveAndRun(broker, proposal);

        outcome.Ruling.Decision.Should().Be(RepairDecision.Replan);
        outcome.Ruling.Reason.Should().Contain("free");
        _bench.Free = 1L << 40;
        (await _bench.ApproveAndRun(broker, proposal)).Run!.State.Should().Be(RepairRunState.Done, "nothing had run, so the plan could still be approved");
    }

    [Fact]
    public async Task Undo_Takes_Back_Only_Untouched_Copies_Whose_Originals_Are_There()
    {
        foreach (var name in new[] { "same.txt", "edited.txt", "orphan.txt" })
        {
            RepairsBench.Write(Path.Combine(Game, name), 10);
        }

        var broker = _bench.Broker();
        var run = (await Run(Plan(), broker)).Run!;
        File.AppendAllText(Path.Combine(Copied, "edited.txt"), "new work");
        File.Delete(Path.Combine(Game, "orphan.txt"));

        var undone = (await broker.UndoAsync(run.Id)).Run!;

        undone.State.Should().Be(RepairRunState.PartlyUndone);
        undone.Steps[0].Problem.Should().Contain("edited.txt was changed").And.Contain("orphan.txt may be the only copy");
        Directory.GetFiles(Copied).Select(Path.GetFileName).Should().BeEquivalentTo("edited.txt", "orphan.txt");
        _bench.Recycled.Should().Equal(Path.Combine(Copied, "same.txt"));
    }

    [Fact]
    public async Task Undo_Of_A_Whole_Copy_Is_One_Item_In_The_Recycle_Bin()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        RepairsBench.Write(Path.Combine(Game, "sub", "b.txt"), 10);
        var broker = _bench.Broker();
        var run = (await Run(Plan(), broker)).Run!;

        (await broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);

        _bench.Recycled.Should().Equal(Copied);
        Directory.Exists(Path.Combine(_bench.DriveB, "Backup")).Should().BeFalse("the folder the copy made is gone too");
        File.Exists(Path.Combine(Game, "sub", "b.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task Stopping_Keeps_What_Was_Copied_And_Undo_Clears_The_Rest()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        RepairsBench.Write(Path.Combine(Game, "world.bin"), 3 * Chunk);
        using var stop = new CancellationTokenSource();
        _bench.Copy.ChunkDone = (_, _) => stop.Cancel();
        var broker = _bench.Broker();

        var run = (await _bench.ApproveAndRun(broker, _bench.Propose(Plan()), stop.Token)).Run!;

        run.State.Should().Be(RepairRunState.Stopped);
        run.Problem.Should().Be("You stopped it.");
        Directory.GetFiles(Copied, ".wfs-*.part").Should().HaveCount(1);
        (await broker.UndoAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Undone);
        Directory.Exists(Copied).Should().BeFalse();
    }

    [Fact]
    public async Task A_Copy_That_Lost_A_File_Before_Its_Check_Is_Completed()
    {
        RepairsBench.Write(Path.Combine(Game, "a.txt"), 10);
        RepairsBench.Write(Path.Combine(Game, "b.txt"), 10);
        var broker = _bench.Broker();
        var run = (await Run(Plan(), broker)).Run!;
        _bench.CrashAfter("Applied");
        File.Delete(Path.Combine(Copied, "b.txt"));

        var checkedAgain = (await broker.ContinueAsync(run.Id)).Run!;
        checkedAgain.State.Should().Be(RepairRunState.Stopped);
        checkedAgain.Problem.Should().Contain("1 file of the copy is missing").And.Contain("not a complete copy");
        (await broker.ContinueAsync(run.Id)).Run!.State.Should().Be(RepairRunState.Done);
        File.Exists(Path.Combine(Copied, "b.txt")).Should().BeTrue();
    }

    [Theory]
    [InlineData(2, 0)] // one of the files restored as a test
    [InlineData(40, 5)] // not one of them
    public async Task An_Original_Edited_After_It_Was_Copied_Is_Named_And_Its_Copy_Stands(int files, int edited)
    {
        static string Name(int i) => $"f{i:00}.txt";
        for (var i = 0; i < files; i++)
        {
            RepairsBench.Write(Path.Combine(Game, Name(i)), 10, seed: i);
        }

        var planned = Hash(Path.Combine(Game, Name(edited)));
        var written = 0;
        _bench.Copy.Written = _ =>
        {
            if (++written == files)
            {
                File.AppendAllText(Path.Combine(Game, Name(edited)), "new work"); // while the last file is copied
            }
        };

        var run = (await Run(Plan())).Run!;

        run.State.Should().Be(RepairRunState.Done, run.Problem);
        Hash(Path.Combine(Copied, Name(edited))).Should().Equal(planned);
        Summary(run).Should().StartWith($"{files} of {files} files copied and read back.").And.Contain("restored to this PC as a test").And.Contain("1 original changed");
        _bench.Copy.Details(run.Plan!, run.Plan!.Steps[0]).Lines[0].Should().Contain(Name(edited)).And.Contain("the copy is the earlier state");
    }

    [Fact]
    public async Task A_Copy_With_No_Original_Left_To_Compare_With_Says_There_Was_No_Restore_Test()
    {
        var game = Path.Combine(_bench.Root, "Projects", "Game"); // on the PC's own drive, pinned
        var only = RepairsBench.Write(Path.Combine(game, "a.txt"), 10);
        var project = _bench.Volumes.Pin(game).Id;
        var broker = _bench.Broker();
        var run = (await Run(Plan(game), broker)).Run!;
        _bench.Evidence.Of(project).Single().Outcome.Should().Be(EvidenceOutcome.Passed);
        _bench.CrashAfter("Applied");
        File.AppendAllText(only, "new work");

        var again = (await broker.ContinueAsync(run.Id)).Run!;

        again.State.Should().Be(RepairRunState.Done, again.Problem);
        Summary(again).Should().Contain("No file was restored as a test").And.Contain("1 original changed").And.NotContain("compared with the originals");
        _bench.Evidence.Of(project).Should().HaveCount(2).And.ContainSingle(r => r.Outcome == EvidenceOutcome.Partial && r.Numbers["restoredFiles"] == 0 && r.Numbers["changedSince"] == 1);
    }

    // Models.
    private string Ollama => Path.Combine(_bench.DriveA, "ollama");

    private string NewOllama => Path.Combine(_bench.DriveB, "ollama");

    private static string Blob(string store, string text, bool weights = false)
    {
        var bytes = Encoding.ASCII.GetBytes((weights ? "GGUF" : string.Empty) + text);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        Directory.CreateDirectory(Path.Combine(store, "blobs"));
        File.WriteAllBytes(Path.Combine(store, "blobs", "sha256-" + hash), bytes);
        return JsonSerializer.Serialize(new { mediaType = weights ? "application/vnd.ollama.image.model" : "application/vnd.ollama.image.license", digest = "sha256:" + hash, size = bytes.Length });
    }

    private static void Model(string store, string name, params string[] layers) => ModelAt(store, @"registry.ollama.ai\library\" + name, layers);

    private static void ModelAt(string store, string place, params string[] layers)
    {
        var file = Path.Combine(store, "manifests", place, "latest");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, $"{{\"schemaVersion\":2,\"config\":{Blob(store, place + " config")},\"layers\":[{string.Join(",", layers)}]}}");
    }

    private void TwoModels()
    {
        var license = Blob(Ollama, "a license both have");
        Model(Ollama, "llama3", Blob(Ollama, new string('l', 3 * Chunk), weights: true), license);
        Model(Ollama, "mistral", Blob(Ollama, "small", weights: true), license);
    }

    [Fact]
    public async Task Models_Move_With_Their_Manifests_And_The_Originals_Go_Only_After_A_Load_Check()
    {
        TwoModels();
        _bench.Planner.ReadModels(Ollama)!.Models.Select(m => m.Name).Should().Equal("llama3:latest", "mistral:latest");
        var plan = _bench.Planner.PlanModels(Ollama, new[] { "llama3:latest" }, NewOllama);
        plan.Steps.Single().Before.Should().Contain("4 files");
        plan.Notes.Should().Contain(n => n.Contains("must be closed", StringComparison.Ordinal)).And.Contain(n => n.Contains("OLLAMA_MODELS", StringComparison.Ordinal));
        var broker = _bench.Broker();
        var proposal = _bench.Propose(plan);

        // The app that uses the models has to be closed by the user.
        _bench.Runtimes.Now.Add("ollama");
        broker.Waiting().Single().Ruling.Reason.Should().Contain("ollama is running").And.Contain("does not close it");
        _bench.Runtimes.Now.Clear();
        var run = (await _bench.ApproveAndRun(broker, proposal)).Run!;
        run.State.Should().Be(RepairRunState.Done, run.Problem);
        _bench.Planner.ReadModels(NewOllama)!.Models.Should().ContainSingle(m => m.Name == "llama3:latest" && m.Problem == null);

        (await _bench.Models.ProposeOriginalsAsync(run)).ProposalId.Should().BeNull("the load check comes first");
        _bench.Models.Of(run).Should().Be(new ModelCopyState(null, null));
        (await _bench.Models.CheckAsync(run)).Ok.Should().BeTrue();

        var (id, text) = await _bench.Models.ProposeOriginalsAsync(run);
        id.Should().NotBeNull(text);
        var items = _bench.Proposals.Load(id!)!;
        items.State.Should().Be(ProposalState.Pending, "the user decides on it");
        items.Kind.Should().Be(ProposedChangeKind.Recycle);
        items.Changes.Should().HaveCount(3, "the license is used by mistral too");
        text.Should().Contain("1 part stay");
        items.Changes.Should().OnlyContain(c => File.Exists(c.Path));
        (await _bench.Models.ProposeOriginalsAsync(run)).ProposalId.Should().Be(id, "it is proposed once");
        _bench.Models.Of(run)!.ProposalId.Should().Be(id);
    }

    [Fact]
    public async Task Models_That_Differ_Only_In_Their_Registry_Are_Told_Apart()
    {
        var license = Blob(Ollama, "a license both have");
        ModelAt(Ollama, @"registry.ollama.ai\bob\m", Blob(Ollama, "from Ollama", weights: true), license);
        ModelAt(Ollama, @"hf.co\bob\m", Blob(Ollama, "from Hugging Face", weights: true), license);
        _bench.Planner.ReadModels(Ollama)!.Models.Select(m => m.Name).Should().Equal("bob/m:latest", "hf.co/bob/m:latest");

        var run = (await Run(_bench.Planner.PlanModels(Ollama, new[] { "hf.co/bob/m:latest" }, NewOllama))).Run!;
        run.State.Should().Be(RepairRunState.Done, run.Problem);
        _bench.Planner.ReadModels(NewOllama)!.Models.Should().ContainSingle(m => m.Name == "hf.co/bob/m:latest" && m.Problem == null);
        (await _bench.Models.CheckAsync(run)).Ok.Should().BeTrue();
        var (id, text) = await _bench.Models.ProposeOriginalsAsync(run);

        text.Should().Contain("1 part stay");
        foreach (var change in _bench.Proposals.Load(id!)!.Changes)
        {
            File.Delete(change.Path);
        }

        _bench.Planner.ReadModels(Ollama)!.Models.Should().ContainSingle(m => m.Name == "bob/m:latest" && m.Problem == null, "the other model still has all its parts");
    }

    [Fact]
    public async Task A_Link_That_Changes_During_The_Transfer_Ends_The_Plan()
    {
        TwoModels();
        var link = Path.Combine(_bench.DriveA, "models");
        RepairsBench.Junction(link, Ollama);
        var plan = _bench.Planner.PlanModels(link, new[] { "llama3:latest" }, NewOllama);
        plan.Steps[0].Data[CopyManifests.Source].Should().EndWith(":ollama", "the plan is about the folder the models are really in");
        var elsewhere = Path.Combine(_bench.DriveA, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        _bench.Copy.ChunkDone = (_, at) =>
        {
            if (at == Chunk)
            {
                Directory.Delete(link);
                RepairsBench.Junction(link, elsewhere);
            }
        };
        var broker = _bench.Broker();

        var run = (await Run(plan, broker)).Run!;

        run.State.Should().Be(RepairRunState.Stopped);
        run.Problem.Should().Contain("not valid any more");
        _bench.Planner.ReadModels(NewOllama).Should().BeNull("the manifest goes last, so no half model is offered");

        // Putting the link back does not bring the plan back.
        Directory.Delete(link);
        RepairsBench.Junction(link, Ollama);
        _bench.Copy.ChunkDone = null;
        var again = broker.Runs().Single();
        again.Continue!.MayRun.Should().BeFalse();
        (await broker.ContinueAsync(run.Id)).Ruling.Reason.Should().Contain("not valid any more");
        (await _bench.Models.CheckAsync(again)).Ok.Should().BeFalse();
        _bench.Planner.ReadModels(Ollama)!.Models.Should().HaveCount(2).And.OnlyContain(m => m.Problem == null);
    }

    [Fact]
    public async Task A_Damaged_Model_Is_Found_And_An_Incomplete_One_Is_Not_Moved()
    {
        TwoModels();
        var weights = Directory.GetFiles(Path.Combine(Ollama, "blobs")).MaxBy(f => new FileInfo(f).Length)!;
        var bytes = File.ReadAllBytes(weights);
        bytes[^1] ^= 1;
        File.WriteAllBytes(weights, bytes);
        var run = (await Run(_bench.Planner.PlanModels(Ollama, new[] { "llama3:latest" }, NewOllama))).Run!;
        run.Problem.Should().Contain("the original is damaged").And.Contain("not a complete copy");

        File.Delete(weights);
        _bench.Planner.Invoking(p => p.PlanModels(Ollama, new[] { "llama3:latest" }, Path.Combine(_bench.DriveB, "other"))).Should().Throw<InvalidOperationException>().WithMessage("*1 part of it is missing*");
    }

    [Fact]
    public async Task A_Copy_That_Broke_After_It_Was_Made_Does_Not_Pass_The_Load_Check()
    {
        TwoModels();
        var run = (await Run(_bench.Planner.PlanModels(Ollama, new[] { "llama3:latest", "mistral:latest" }, NewOllama))).Run!;
        run.State.Should().Be(RepairRunState.Done);
        run.Plan!.Steps[1].Before.Should().Contain("1 shared part");
        var file = Directory.GetFiles(Path.Combine(NewOllama, "blobs")).MaxBy(f => new FileInfo(f).Length)!;
        var bytes = File.ReadAllBytes(file);
        bytes[100] ^= 1;
        File.WriteAllBytes(file, bytes);

        (await _bench.Models.CheckAsync(run)).Should().Match<(bool Ok, string Text)>(r => !r.Ok && r.Text.Contains("llama3"));
        (await _bench.Models.ProposeOriginalsAsync(run)).ProposalId.Should().BeNull();
    }

    [Fact]
    public async Task An_Lm_Studio_Model_Moves_As_A_Folder_Once_All_Its_Parts_Are_There()
    {
        var store = Path.Combine(_bench.DriveA, "lm");
        var folder = Path.Combine(store, "maker", "Big-GGUF");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "big-00001-of-00002.gguf"), "GGUF one");
        _bench.Planner.Invoking(p => p.PlanModels(store, new[] { "maker/Big-GGUF" }, Path.Combine(_bench.DriveB, "lm"))).Should().Throw<InvalidOperationException>().WithMessage("*1 part of it is missing*");
        File.WriteAllText(Path.Combine(folder, "big-00002-of-00002.gguf"), "GGUF two");
        File.WriteAllText(Path.Combine(folder, "config.json"), "{}");

        var run = (await Run(_bench.Planner.PlanModels(store, new[] { "maker/Big-GGUF" }, Path.Combine(_bench.DriveB, "lm")))).Run!;
        (await _bench.Models.CheckAsync(run)).Ok.Should().BeTrue();
        var (id, text) = await _bench.Models.ProposeOriginalsAsync(run);

        id.Should().NotBeNull(text);
        _bench.Proposals.Load(id!)!.Changes.Single().Path.Should().Be(folder);
        ModelRuntimes.IsOf(ModelStores.LmStudio, "LM Studio").Should().BeTrue();
        ModelRuntimes.IsOf(ModelStores.Ollama, "ollama app").Should().BeTrue();
        ModelRuntimes.IsOf(ModelStores.Ollama, "llama").Should().BeFalse();
    }
}
