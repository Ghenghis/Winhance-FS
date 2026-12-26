using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.Agent.Storage;

/// <summary>Agent contract WF-20, WF-22 and WF-24: what files take, what is kept, and what freeing them really gives.</summary>
public sealed class StorageTests : IDisposable
{
    private const int MB = 1 << 20;

    private readonly StorageSandbox _box = new();

    public void Dispose() => _box.Dispose();

    /// <summary>The kit's scenarios CASE-18 to CASE-22.</summary>
    [Theory]
    [InlineData(8_000_000_000, true, true, false, false, 8_000_000_000)] // a sparse disk of 550 GB
    [InlineData(15_000_000_000, false, true, false, false, 0)] // a second link
    [InlineData(8_000_000_000, true, true, false, true, 0)] // a blob another tag uses
    [InlineData(5_500_000_000, true, true, true, false, 0)] // a custom model
    [InlineData(5_500_000_000, true, false, false, false, 0)] // no verified copy is kept
    public void Only_A_Single_Unused_File_With_A_Kept_Copy_Gives_Its_Space_Back(long allocated, bool single, bool kept, bool custom, bool referenced, long gain) =>
        StorageRules.Reclaimable(new SpaceFacts(allocated, single, kept, custom, referenced)).Should().Be(gain);

    [Fact]
    public async Task A_Sparse_Disk_And_Two_Links_To_One_File_Do_Not_Inflate_What_Can_Be_Freed()
    {
        StorageSandbox.Sparse(_box.Write("vm/disk.vhdx", 100_000, seed: 1), 64L * MB);
        StorageSandbox.Sparse(_box.Write("old/disk copy.vhdx", 100_000, seed: 1), 64L * MB);
        var first = _box.Write("film.mp4", 2 * MB, seed: 5);
        StorageSandbox.Link(first, _box.At("film again.mp4"));

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Totals.LogicalBytes.Should().Be(128L * MB + 4 * MB);
        plan.Totals.AllocatedBytes.Should().BeInRange(2 * MB, 3 * MB);
        plan.Totals.ThinFiles.Should().Be(2);
        plan.Totals.ExtraNames.Should().Be(1);
        var copy = plan.Candidates.Should().ContainSingle("the two names are one file").Subject;
        copy.Name.Should().EndWith(".vhdx");
        copy.Bytes.Should().BeLessThan(MB, "only the room it takes comes back").And.Be(plan.Totals.VerifiedBytes);
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task Compressed_Files_Count_For_Their_Room_And_A_Hidden_Stream_Is_Not_Lost_With_A_Copy()
    {
        StorageSandbox.Compress(_box.Write("log.txt", new byte[4 * MB]));
        _box.Write("a/clip.mp4", MB, seed: 2);
        var other = _box.Write("b/clip.mp4", MB, seed: 2);
        File.WriteAllText(other + ":notes", new string('n', 20_000));
        File.WriteAllText(_box.At("a/clip.mp4") + ":cut-list", "0:01");

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Totals.AllocatedBytes.Should().BeInRange(2 * MB + 20_000, 3 * MB);
        plan.Totals.StreamFiles.Should().Be(2);
        plan.Totals.VerifiedBytes.Should().Be(0, "each holds a stream the other does not");
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task Files_Kept_In_The_Cloud_Are_Never_Read_Or_Offered()
    {
        _box.Write("here.mp4", MB, seed: 1);
        var cloud = _box.Write("cloud/there.mp4", MB, seed: 1);
        File.SetAttributes(cloud, FileAttributes.Offline);
        var closed = Path.GetDirectoryName(_box.Write("not opened/x.mp4", MB, seed: 1))!;
        new DirectoryInfo(closed).Attributes |= FileAttributes.Offline;
        var finder = new Mock<IDuplicateFinderService>(MockBehavior.Strict); // comparing would read it
        _box.Duplicates = finder.Object;

        var plan = await _box.Make(StorageGoal.Inspect);
        var backup = await _box.Make(StorageGoal.Backup);

        plan.Totals.OnlineOnlyFiles.Should().Be(1);
        plan.Totals.Files.Should().Be(2, "the folder that only the cloud can list was not opened");
        plan.Candidates.Should().BeEmpty();
        _box.Store.Omissions(backup.Id).Select(o => Path.GetFileName(o.Path)).Should().BeEquivalentTo("there.mp4", "not opened");
        _box.ShouldAddUp(plan);
        _box.ShouldAddUp(backup);
    }

    [Fact]
    public async Task Overlapping_Roots_Count_Once_And_Links_Are_Not_Followed()
    {
        _box.Write("a/one.bin", 5000);
        _box.Write("a/deep/two.bin", 5000, seed: 2);
        _box.Write("b/three.bin", 5000, seed: 3);
        using (var made = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{_box.At(@"b\way back")}\" \"{_box.At("a")}\"") { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!)
        {
            made.WaitForExit();
        }

        var plan = await _box.Make(StorageGoal.Inspect, _box.At("a"), _box.At(@"a\deep"), _box.At("b"), _box.At(@"A\"));

        plan.Totals.Files.Should().Be(3);
        plan.Totals.LinksNotFollowed.Should().Be(1);
        plan.Places.Select(p => Path.GetFileName(p.Path)).Should().Equal("a", "b");
        _box.ShouldAddUp(plan);
        await _box.Invoking(b => b.Make(StorageGoal.Inspect, _box.At(@"b\way back\deep"))).Should().ThrowAsync<InvalidOperationException>().WithMessage("*link*");
    }

    [Fact]
    public async Task What_Cannot_Be_Read_Makes_The_Plan_Partial_And_Is_Listed()
    {
        _box.Write("open.txt", 100);
        _box.Write("locked.txt", 100);
        _box.Write("z going/later.txt", 100);
        _box.OnMeasure = path =>
        {
            if (path.EndsWith("locked.txt", StringComparison.Ordinal))
            {
                throw new UnauthorizedAccessException("Access is denied");
            }

            if (Directory.Exists(_box.At("z going")))
            {
                Directory.Delete(_box.At("z going"), true); // taken away while the plan is made
            }
        };

        var plan = await _box.Make(StorageGoal.Backup);

        plan.IsComplete.Should().BeFalse();
        plan.ProblemCount.Should().Be(2);
        plan.Totals.Files.Should().Be(1);
        _box.Store.Omissions(plan.Id).Select(o => (Path.GetFileName(o.Path), o.Reason[..17])).Should().BeEquivalentTo(new[] { ("locked.txt", "could not be read"), ("z going", "could not be read") });
        plan.Notes[0].Should().Contain("not complete");
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task A_Swapped_Drive_Or_A_Cancelled_Job_Leaves_No_Plan()
    {
        _box.Write("a.bin", 5000);
        _box.Write("b.bin", 5000);
        _box.OnMeasure = _ => _box.SwapDrive();
        await _box.Invoking(b => b.Make(StorageGoal.Inspect)).Should().ThrowAsync<DriveNotFoundException>();

        using var stop = new CancellationTokenSource();
        _box.OnMeasure = _ => stop.Cancel();
        await _box.Planner.Invoking(p => p.MakeAsync(_box.Request(StorageGoal.Inspect), null, stop.Token)).Should().ThrowAsync<OperationCanceledException>();

        Directory.GetFiles(_box.Plans).Should().BeEmpty();
    }

    [Fact]
    public async Task Equal_Sizes_With_Different_Content_Save_Nothing()
    {
        _box.Write("one.iso", MB, seed: 1);
        _box.Write("two.iso", MB, seed: 2);

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Totals.VerifiedBytes.Should().Be(0);
        plan.Totals.LikelyBytes.Should().Be(0);
        plan.Candidates.Should().BeEmpty();
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task Of_Exact_Copies_The_Best_Placed_One_Is_Kept_And_A_Project_Keeps_Its_Own()
    {
        _box.Write("Downloads/song.wav", MB, seed: 1);
        _box.Write("Music/song.wav", MB, seed: 1);
        _box.Text("GameA/project.godot", "config/name=A");
        _box.Text("GameB/project.godot", "config/name=B");
        _box.Write("GameA/theme.ogg", MB, seed: 2);
        _box.Write("GameB/theme.ogg", MB, seed: 2);

        var plan = await _box.Make(StorageGoal.Inspect);

        var copy = plan.Candidates.Should().ContainSingle("both games need their theme").Subject;
        copy.IsVerified.Should().BeTrue();
        copy.Items.Single().Path.Should().Be(_box.At(@"Downloads\song.wav"));
        copy.KeptCopy.Should().Be(_box.At(@"Music\song.wav"));
        plan.Totals.VerifiedBytes.Should().Be(copy.Bytes);
        _box.ShouldAddUp(plan);

        // The same place to be retired: a copy that goes with it saves nothing.
        (await _box.Make(StorageGoal.Retire)).Totals.VerifiedBytes.Should().Be(0);
    }

    [Fact]
    public async Task What_Is_In_The_Recycle_Bin_Is_Not_Counted_Again()
    {
        _box.Write("film.mp4", 2 * MB, seed: 1);
        _box.Write("$Recycle.Bin/S-1-5-21/$RABC.mp4", 2 * MB, seed: 1);

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Totals.RecycleBinBytes.Should().Be(2 * MB);
        plan.Totals.VerifiedBytes.Should().Be(0, "neither is the bin a copy to rely on, nor its content a new saving");
        plan.Totals.LikelyBytes.Should().Be(0);
        plan.Candidates.Should().BeEmpty();
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public async Task Only_The_Largest_Files_Are_Held_For_Comparing()
    {
        for (var i = 0; i < 12; i++)
        {
            _box.Write($"{i}/small.bin", 2000, seed: 1);
        }

        _box.Write("a/large.bin", MB, seed: 9);
        _box.Write("b/large.bin", MB, seed: 9);

        var plan = await _box.Planner.MakeAsync(_box.Request(StorageGoal.Inspect) with { MaxCompare = 3 });

        plan.Candidates.Should().ContainSingle(c => c.Name == "large.bin");
        plan.Notes.Should().Contain(n => n.Contains("3 largest"));
        _box.ShouldAddUp(plan);
    }

    [Fact]
    public void What_Is_Held_In_Memory_Is_Bounded_And_The_Ledger_Stays_Complete()
    {
        var made = new Verdict(StorageClass.Generated, "build output");
        var lines = new List<StorageOmission>();
        var backup = new StorageTally(StorageGoal.Backup, lines.Add);
        var inspect = new StorageTally(StorageGoal.Inspect, _ => { });
        const int Folders = StorageTally.MaxUnits + 500;
        for (var i = 0; i < Folders; i++)
        {
            foreach (var tally in new[] { backup, inspect })
            {
                var file = new StoredFile(100, 100 + i);
                tally.Place($@"D:\{i}in.dll", file, tally.Count(file, false), made, $@"D:\{i}in");
                tally.Place($@"D:\{i}in.dll", file, tally.Count(file, false), made, $@"D:\{i}in");
            }
        }

        backup.Finish();
        inspect.Finish();

        lines.Should().HaveCount(Folders).And.OnlyContain(l => l.Files == 2);
        lines.Sum(l => l.Bytes).Should().Be(backup.OmittedBytes);
        inspect.Candidates().Should().HaveCount(StorageTally.MaxCandidates);
        inspect.Candidates()[0].Bytes.Should().Be(2 * (100 + Folders - 1), "the largest stay in the list");
        inspect.CandidatesNotListed.Should().Be(Folders - StorageTally.MaxCandidates);
        inspect.Totals().LikelyBytes.Should().Be(backup.OmittedBytes, "the rest still counts");
    }

    /// <summary>WF-22: what a backup holds and what it may leave out.</summary>
    [Fact]
    public async Task A_Custom_Asset_In_Downloads_Is_Kept_And_Only_A_Marked_Installer_Is_Left_Out()
    {
        _box.Write("Downloads/ship.blend", 9000);
        _box.Write("Downloads/textures.zip", 9000);
        File.WriteAllText(_box.At("Downloads/textures.zip") + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://assets.example.com/textures.zip\r\n");
        _box.Write("Downloads/my tool.exe", 9000);
        File.WriteAllText(_box.Write("Downloads/setup.exe", 9000) + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://dl.example.com/setup.exe?token=secret\r\n");

        var backup = await _box.Make(StorageGoal.Backup);
        var inspect = await _box.Make(StorageGoal.Inspect);

        var left = _box.Store.Omissions(backup.Id).Should().ContainSingle().Subject;
        Path.GetFileName(left.Path).Should().Be("setup.exe");
        left.Class.Should().Be(StorageClass.Redistributable);
        backup.IncludedFiles.Should().Be(3);
        backup.Reasons.Should().Contain(r => r.Class == StorageClass.Unknown && r.Files == 3);
        inspect.Candidates.Should().ContainSingle().Which.Reason.Should().Contain("dl.example.com").And.NotContain("secret");
        _box.ShouldAddUp(backup);
        _box.ShouldAddUp(inspect);
    }

    [Theory]
    [InlineData(StorageGoal.Backup)]
    [InlineData(StorageGoal.Retire)]
    [InlineData(StorageGoal.Relocate)]
    public async Task Every_File_Is_Taken_Along_Or_In_The_Ledger(StorageGoal goal)
    {
        _box.Text("app/package.json", "{}");
        _box.Text("app/src/main.js", "run()");
        _box.Text("app/src/strange.xyz", "?");
        _box.Text("app/node_modules/lib/index.js", "lib");
        _box.Text("app/node_modules/lib/logo.png", "a picture of the package");
        _box.Text("app/node_modules/lib/poster.psd", "drawn by hand");
        _box.Text("app/node_modules/fork/.git/HEAD", "ref: refs/heads/main");
        _box.Text("app/node_modules/fork/fix.js", "my fix");
        _box.Text("tool/tool.csproj", "<Project/>");
        _box.Text("tool/bin/Debug/tool.dll", "built");
        _box.Text("tool/bin/deploy.ps1", "copy it");
        _box.Text("tool/obj/unpushed.cs", "generated, but only here");
        _box.Text("tool/pushed.cs", "on the server");
        _box.Text("bin/looks built but is not.dll", "no project beside it");
        _box.Coverage.Add(new FakeCoverage());

        var plan = await _box.Make(goal);

        _box.ShouldAddUp(plan);
        var ledger = _box.Store.Omissions(plan.Id).ToList();
        var folder = ledger.Should().ContainSingle(o => o.Path == _box.At(@"app\node_modules")).Subject;
        (folder.Files, folder.Kept, folder.Class).Should().Be((2L, 3L, StorageClass.Generated));
        ledger.Single(o => o.Path == _box.At(@"tool\bin")).Should().BeEquivalentTo(new { Files = 1L, Kept = 1L });
        ledger.Select(o => o.Class).Should().NotContain(new[] { StorageClass.Unknown, StorageClass.Unique }, "a file nobody knows is never left out");
        ledger.Any(o => o.Path.EndsWith("pushed.cs", StringComparison.Ordinal)).Should().Be(goal != StorageGoal.Relocate, "a move takes what is safe elsewhere along");
        plan.Reasons.Single(r => r.Class == StorageClass.Unique).Text.Should().Be("not pushed");
        plan.IncludedFiles.Should().Be(goal == StorageGoal.Relocate ? 11 : 10);
    }

    [Fact]
    public async Task A_Rebuilt_Folder_Is_Offered_Whole_Unless_Something_Inside_May_Be_The_Users()
    {
        _box.Text("clean/Cargo.toml", "[package]");
        _box.Write("clean/target/app.pdb", 9000);
        var linked = _box.Write("clean/target/app.exe", 9000, seed: 2);
        StorageSandbox.Link(linked, _box.At("app.exe"));
        _box.Text("mixed/Cargo.toml", "[package]");
        _box.Write("mixed/target/app.pdb", 9000, seed: 3);
        _box.Write("mixed/target/save.sqlite", 9000, seed: 4);

        var plan = await _box.Make(StorageGoal.Inspect);

        var clean = plan.Candidates.Single(c => c.Name.Contains("clean"));
        clean.Blocked.Should().BeNull();
        clean.Bytes.Should().Be(new WindowsStorageMeter().Measure(_box.At("clean/target/app.pdb"), 0, 0).Allocated, "the other file has a second name outside");
        plan.Candidates.Single(c => c.Name.Contains("mixed")).Blocked.Should().Contain("1 file inside may be your own");
        _box.ShouldAddUp(plan);
    }

    /// <summary>WF-24: from a tick to the proposal queue, the Recycle Bin and the free space that really changed.</summary>
    [Fact]
    public async Task The_Receipt_Says_What_Free_Space_Did_And_Nothing_Moves_Before_Approval()
    {
        _box.Write("Music/song.wav", 2 * MB, seed: 1);
        var copy = _box.Write("Downloads/song.wav", 2 * MB, seed: 1);
        var plan = await _box.Make(StorageGoal.Inspect);
        var queue = new ChangeProposalQueue(Path.Combine(_box.Root, "queue"), guard: _box.Volumes);
        var bin = new List<RecycleBinItem>();
        var forensics = new Mock<IForensicsService>();
        forensics.Setup(f => f.ListRecycleBinAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => bin.ToList());
        var cleanup = new StorageCleanup(queue, _box.Duplicates, forensics.Object, _box.Volumes, _box.Meter, _box.Store);

        var receipt = (await cleanup.ProposeAsync(plan, new[] { 1 })).Receipt!;
        receipt.SelectedBytes.Should().Be(plan.Totals.VerifiedBytes);
        receipt.State.Should().Be(StorageReceiptState.Waiting);
        File.Exists(copy).Should().BeTrue();
        (await cleanup.MeasureAsync(plan.Id))!.MeasuredBytes.Should().BeNull("nothing was approved");

        // The user approves; a folder stands in for the bin, on the same drive, so nothing is free yet.
        var transfers = new FileTransferService
        {
            Recycle = path =>
            {
                var data = Path.Combine(_box.Root, "$R1");
                File.Move(path, data);
                bin.Add(new RecycleBinItem(path, DateTime.Now, 2 * MB, false, data, data));
                return new RecycleOutcome(null, data);
            },
        };
        await new ChangeProposalRunner(queue, transfers, new FileUndoService(forensics.Object), guard: _box.Volumes).ApproveAsync(queue.Load(receipt.ProposalId)!, new[] { 1 });
        receipt = (await cleanup.MeasureAsync(plan.Id))!;
        (receipt.State, receipt.RecycledBytes, receipt.MeasuredBytes).Should().Be((StorageReceiptState.InRecycleBin, plan.Totals.VerifiedBytes, (long?)0));

        bin.Clear();
        _box.Free += 2 * MB - 4096; // other programs write too
        receipt = (await cleanup.MeasureAsync(plan.Id))!;
        (receipt.State, receipt.MeasuredBytes).Should().Be((StorageReceiptState.Gone, (long?)((2 * MB) - 4096)));
        _box.Planner.Receipt(plan.Id).Should().BeEquivalentTo(receipt);
        (await _box.Make(StorageGoal.Inspect)).Totals.VerifiedBytes.Should().Be(0, "the space is not promised a second time");
    }

    [Fact]
    public async Task A_Candidate_That_Changed_Or_Whose_Kept_Copy_Is_Picked_Too_Is_Refused()
    {
        foreach (var name in new[] { "a.exe", "b.exe" })
        {
            File.WriteAllText(_box.Write("Downloads/" + name, 9000, seed: 1) + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://dl.example.com/setup.exe\r\n");
        }

        _box.Write("x/film.mp4", 9000, seed: 7);
        _box.Write("y/film.mp4", 9000, seed: 7);
        var plan = await _box.Make(StorageGoal.Inspect);
        plan.Candidates.Should().HaveCount(3, "of the two installers one is a copy and the other can be downloaded again");
        var queue = new ChangeProposalQueue(Path.Combine(_box.Root, "queue"));
        var cleanup = new StorageCleanup(queue, _box.Duplicates, Mock.Of<IForensicsService>(), _box.Volumes, _box.Meter, _box.Store);
        var film = plan.Candidates.Single(c => c.Name == "film.mp4");
        File.SetLastWriteTimeUtc(film.Items[0].Path, DateTime.UtcNow.AddMinutes(1));

        var result = await cleanup.ProposeAsync(plan, new[] { 1, 2, 3 });

        result.Refused.Select(r => r.Reason).Should().BeEquivalentTo("it changed or went away since the plan was made", "it is, or holds, the copy that is kept for another item you picked");
        queue.Load(result.Receipt!.ProposalId)!.Changes.Should().ContainSingle().Which.Path.Should().EndWith(".exe");

        _box.SwapDrive();
        (await cleanup.ProposeAsync(plan, new[] { 1 })).Should().BeEquivalentTo(new { Receipt = (StorageReceipt?)null });
    }

    /// <summary>Knows one pushed file and one that was not.</summary>
    private sealed class FakeCoverage : ICoverageSource
    {
        public CoverageAnswer Look(string path, long length) => Path.GetFileName(path) switch
        {
            "pushed.cs" => new CoverageAnswer(CoverageState.VerifiedCopy, "pushed to origin"),
            "unpushed.cs" => new CoverageAnswer(CoverageState.ProtectUnique, "not pushed"),
            _ => CoverageAnswer.Unknown,
        };
    }
}
