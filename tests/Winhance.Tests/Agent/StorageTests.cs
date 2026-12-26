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
                tally.Place($@"D:\{i}\bin\a.dll", file, tally.Count(file, false), made, $@"D:\{i}\bin");
                tally.Place($@"D:\{i}\bin\b.dll", file, tally.Count(file, false), made, $@"D:\{i}\bin");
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
        _box.Text("tool/obj/mine.cs", "nobody knows it");
        _box.Text("tool/Program.cs", "run();");
        _box.Text("bin/looks built but is not.dll", "no project beside it");

        var plan = await _box.Make(goal);

        _box.ShouldAddUp(plan);
        var ledger = _box.Store.Omissions(plan.Id).ToList();
        var folder = ledger.Should().ContainSingle(o => o.Path == _box.At(@"app\node_modules")).Subject;
        (folder.Files, folder.Kept, folder.Class).Should().Be((2L, 3L, StorageClass.Generated));
        ledger.Single(o => o.Path == _box.At(@"tool\bin")).Should().BeEquivalentTo(new { Files = 1L, Kept = 1L });
        ledger.Select(o => o.Class).Should().NotContain(StorageClass.Unknown, "a file nobody knows is never left out");
        plan.IncludedFiles.Should().Be(11);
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

    /// <summary>WF-22: "unique" and "verified elsewhere" come from comparing a whole checkout with its copies, once.</summary>
    [Fact]
    public async Task Work_That_Is_Only_Here_And_Work_That_Is_Elsewhere_Too_Are_Told_Apart_File_By_File()
    {
        var copied = _box.At("copied");
        var elsewhere = Directory.CreateDirectory(Path.Combine(_box.OtherDrive, "copied")).FullName;
        _box.Text("copied/.git/HEAD", "ref: refs/heads/main");
        _box.Text("copied/.git/hooks/pre-commit", "my own hook");
        _box.Text("copied/.git/objects/pack/pack-1.pack", "all commits");
        _box.Text("copied/src/main.c", "int main;");
        _box.Text("copied/src/debug.log", "tools write such files, so it was not compared");
        _box.Text("edited/.git/HEAD", "ref: refs/heads/main");
        _box.Text("edited/new.c", "never committed");
        _box.Text("edited/old.c", "in the other copy too");
        _box.Text("alone/.git/HEAD", "ref: refs/heads/main");
        _box.Text("alone/main.c", "no other copy");
        var coverage = new FakeCoverage(folder => Path.GetFileName(folder) switch
        {
            "copied" => new WorkCoverage(folder, CoverageDecision.VerifiedCopy, "All of it is there.") { CoveredBy = elsewhere, Comparisons = new[] { new CopyComparison(elsewhere, CoverageDecision.VerifiedCopy, "It holds everything.") } },
            "edited" => new WorkCoverage(folder, CoverageDecision.ProtectUnique, "new.c exists only here.") { Comparisons = new[] { new CopyComparison(elsewhere, CoverageDecision.ProtectUnique, "It does not have new.c.") }, OnlyHere = new[] { new CoverageCheck("file", "new.c", "missing") } },
            _ => new WorkCoverage(folder, CoverageDecision.ProtectUnique, "It holds 1 commit that is not pushed, and no other copy was found."),
        });
        _box.Coverage = coverage;

        var backup = await _box.Make(StorageGoal.Backup);

        coverage.Asked.Should().BeEquivalentTo(new[] { copied, _box.At("edited"), _box.At("alone") }, "each checkout is compared once, not each file");
        _box.Store.Omissions(backup.Id).Select(o => (Path.GetRelativePath(copied, o.Path), o.Class)).Should().BeEquivalentTo(new[]
        {
            (@"src\main.c", StorageClass.VerifiedElsewhere), (@".git\objects\pack\pack-1.pack", StorageClass.VerifiedElsewhere),
        });
        _box.Store.Omissions(backup.Id).Should().OnlyContain(o => o.Reason.Contains(elsewhere), "the plan says where the other copy is");
        backup.Reasons.Where(r => r.Class == StorageClass.Unique).SelectMany(r => r.Examples).Should().BeEquivalentTo(_box.At(@"edited\new.c"), _box.At(@"alone\main.c"), _box.At(@"alone\.git\HEAD"));
        _box.ShouldAddUp(backup);

        (await _box.Make(StorageGoal.Inspect)).Notes.Should().Contain(n => n.StartsWith("Whether a project exists in another place"));
        coverage.Asked.Should().HaveCount(3, "it decides nothing there");
        coverage.Fails = true;
        (await _box.Make(StorageGoal.Backup)).OmittedFiles.Should().Be(0, "what could not be compared is kept");
    }

    /// <summary>WF-22: two copies that go together save nothing, and a backup is for the day the drive fails.</summary>
    [Fact]
    public async Task A_Copy_That_Goes_With_The_Plan_Is_No_Copy_Elsewhere()
    {
        foreach (var name in new[] { "one", "two" })
        {
            _box.Text($"projects/{name}/.git/HEAD", "ref: refs/heads/main");
            _box.Text($"projects/{name}/main.c", "int main;");
        }

        _box.Coverage = new FakeCoverage(folder =>
        {
            var other = Path.Combine(Path.GetDirectoryName(folder)!, Path.GetFileName(folder) == "one" ? "two" : "one");
            return new WorkCoverage(folder, CoverageDecision.VerifiedCopy, "All of it is there.") { CoveredBy = other, Comparisons = new[] { new CopyComparison(other, CoverageDecision.VerifiedCopy, "It holds everything.") } };
        });

        (await _box.Make(StorageGoal.Retire)).OmittedFiles.Should().Be(0, "each would be left out because of the other");
        (await _box.Make(StorageGoal.Retire, _box.At(@"projects\one"))).OmittedFiles.Should().Be(1, "the other one stays");
        (await _box.Make(StorageGoal.Backup, _box.At(@"projects\one"))).OmittedFiles.Should().Be(0, "the other one is on the same drive");
    }

    /// <summary>WF-22: a folder that a tool makes again can hold files that no tool made.</summary>
    [Fact]
    public async Task In_A_Build_Folder_Only_What_Its_Tool_Writes_Is_Left_Out()
    {
        _box.Text("tool/tool.csproj", "<Project/>");
        _box.Text("tool/bin/Debug/tool.dll", "built");
        _box.Text("tool/bin/Debug/tool.deps.json", "{}");
        _box.Text("tool/obj/project.assets.json", "{}");
        _box.Text("tool/obj/Debug/tool.AssemblyInfo.cs", "// made");
        _box.Text("java/pom.xml", "<project/>");
        _box.Text("java/target/classes/App.class", "built");
        _box.Text("rust/Cargo.toml", "[package]");
        _box.Text("rust/target/CACHEDIR.TAG", "a cache");
        _box.Text("rust/target/release/app.exe", "built");
        _box.Text("rust/target/release/.fingerprint/app-1/dep-bin-app", "?");
        _box.Text("rust/target/release/build/app-1/out/bindings.rs", "// made");
        var own = new[]
        {
            _box.Text("tool/bin/Debug/saves/slot1.json", "a saved game"),
            _box.Text("tool/bin/Debug/notes.txt", "remember"),
            _box.Text("tool/bin/Prototype/Program.cs", "run();"),
            _box.Text("tool/bin/strange.xyz", "?"),
            _box.Text("java/target/README.txt", "read me"),
            _box.Text("java/target/src/Main.java", "class Main { }"),
        };

        var backup = await _box.Make(StorageGoal.Backup);
        var inspect = await _box.Make(StorageGoal.Inspect);

        backup.IncludedFiles.Should().Be(own.Length + 3, "the project files and what no tool is known to write");
        _box.Store.Omissions(backup.Id).Select(o => (Path.GetRelativePath(_box.Place, o.Path), o.Files, o.Kept)).Should().BeEquivalentTo(new[]
        {
            (@"tool\bin", 2L, 4L), (@"tool\obj", 2L, 0L), (@"java\target", 1L, 2L), (@"rust\target", 4L, 0L),
        });
        inspect.Candidates.Where(c => c.Blocked == null).Select(c => c.Name).Should().BeEquivalentTo("obj in tool", "target in rust");
        inspect.Candidates.Where(c => c.Blocked != null).Select(c => c.Name).Should().BeEquivalentTo("bin in tool", "target in java");
        _box.ShouldAddUp(backup);
        _box.ShouldAddUp(inspect);
    }

    /// <summary>WF-24: an exact copy is only spare when nothing needs it where it is.</summary>
    [Fact]
    public async Task A_Copy_That_A_Program_A_Repository_Or_A_Tool_Needs_In_Its_Place_Is_Not_Offered()
    {
        _box.Text("Games/Reef/Reef.exe", "MZ");
        _box.Text("Games/Boat/Boat.exe", "MZ");
        _box.Text("backups/game.git/HEAD", "ref: refs/heads/main");
        _box.Text("backups/game.git/refs/heads/main", new string('1', 40));
        _box.Text("Downloads/setup.exe", "MZ");
        _box.Text("Downloads/helper.dll", "MZ");
        var needed = new[]
        {
            "Games/Reef/UnityPlayer.dll", "Games/Reef/Reef_Data/level0.assets", "backups/game.git/objects/pack/pack-1.pack", ".nuget/packages/onnx/1.0.0/lib/net9.0/onnx.dll",
            ".cargo/registry/cache/x.crate", ".m2/repository/x/x.jar", "go/pkg/mod/x/data.bin", ".vscode/extensions/acme.tool/tool.wasm", "Forge/models/Stable-diffusion/x.safetensors",
        };
        for (var i = 0; i < needed.Length; i++)
        {
            _box.Write(needed[i], 9000, seed: i + 1);
            _box.Write($"Downloads/{i}{Path.GetExtension(needed[i])}", 9000, seed: i + 1);
        }

        _box.Write("Games/Boat/UnityPlayer.dll", 9000, seed: 1);
        _box.Text(".vscode/extensions/acme.tool/package.json", "{}");
        _box.Write(".vscode/extensions/acme.tool/node_modules/lib/index.js", 9000);

        var plan = await _box.Make(StorageGoal.Inspect);

        plan.Candidates.Should().OnlyContain(c => c.IsVerified).And.HaveCount(needed.Length, "a game, a repository and the packages of a tool break without their files, whoever else has them");
        plan.Candidates.SelectMany(c => c.Items).Should().OnlyContain(i => i.Path.StartsWith(_box.At("Downloads")));
        plan.Candidates.Select(c => c.KeptCopy).Should().Contain(needed.Skip(1).Select(n => Path.GetFullPath(_box.At(n))));
        plan.Reasons.Where(r => r.Class == StorageClass.Protected).Select(r => r.Text).Should().Contain(new[] { "part of a program that runs from its folder", "part of a Git repository", "packages that tools on this PC keep and use" });
        _box.ShouldAddUp(plan);
    }

    /// <summary>WF-22 and WF-24: a folder lists an old time for a file as long as a program keeps it open.</summary>
    [Fact]
    public async Task A_Download_That_Still_Runs_Is_Kept_Whatever_Time_Its_Folder_Lists()
    {
        foreach (var name in new[] { "written", "waiting", "given up" })
        {
            File.SetLastWriteTimeUtc(_box.Write($"Downloads/{name}.mkv.crdownload", 9000), DateTime.UtcNow.AddHours(-3));
        }

        using var written = new FileStream(_box.At("Downloads/written.mkv.crdownload"), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        written.Write(new byte[5000]);
        written.Flush();
        using var waiting = new FileStream(_box.At("Downloads/waiting.mkv.crdownload"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);

        var inspect = await _box.Make(StorageGoal.Inspect);
        var backup = await _box.Make(StorageGoal.Backup);

        inspect.Candidates.Should().ContainSingle().Which.Name.Should().Be("given up.mkv.crdownload");
        Path.GetFileName(_box.Store.Omissions(backup.Id).Should().ContainSingle().Subject.Path).Should().Be("given up.mkv.crdownload");
        inspect.Reasons.Should().Contain(r => r.Text == "a download that may still be running" && r.Files == 2);
        _box.ShouldAddUp(inspect);
        _box.ShouldAddUp(backup);

        using var again = new FileStream(_box.At("Downloads/given up.mkv.crdownload"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        var cleanup = new StorageCleanup(new ChangeProposalQueue(Path.Combine(_box.Root, "queue")), _box.Duplicates, Mock.Of<IForensicsService>(), _box.Volumes, _box.Meter, _box.Store);
        (await cleanup.ProposeAsync(inspect, new[] { 1 })).Refused.Should().ContainSingle().Which.Reason.Should().Be("the download may be running again");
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
    public async Task The_Copy_That_Stays_Is_Not_Offered_Too_And_A_Candidate_That_Changed_Is_Refused()
    {
        foreach (var name in new[] { "a.exe", "b.exe" })
        {
            File.WriteAllText(_box.Write("Downloads/" + name, 9000, seed: 1) + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://dl.example.com/setup.exe\r\n");
        }

        _box.Write("x/film.mp4", 9000, seed: 7);
        _box.Write("y/film.mp4", 9000, seed: 7);
        var plan = await _box.Make(StorageGoal.Inspect);
        plan.Candidates.Should().HaveCount(3, "of the two installers one is a copy and the other can be downloaded again");
        var stays = plan.Candidates.Single(c => c.Kind == StorageCandidateKind.Download);
        var goes = plan.Candidates.Single(c => c.KeptCopy == stays.Items[0].Path);
        stays.Blocked.Should().Contain(goes.Items[0].Path, "the assistant proposes every path that is not blocked, and then both would go");
        var queue = new ChangeProposalQueue(Path.Combine(_box.Root, "queue"));
        var cleanup = new StorageCleanup(queue, _box.Duplicates, Mock.Of<IForensicsService>(), _box.Volumes, _box.Meter, _box.Store);
        var film = plan.Candidates.Single(c => c.Name == "film.mp4");
        File.SetLastWriteTimeUtc(film.Items[0].Path, DateTime.UtcNow.AddMinutes(1));

        var result = await cleanup.ProposeAsync(plan, new[] { 1, 2, 3 });

        result.Refused.Select(r => r.Reason).Should().BeEquivalentTo("it changed or went away since the plan was made", stays.Blocked);
        queue.Load(result.Receipt!.ProposalId)!.Changes.Should().ContainSingle().Which.Path.Should().Be(goes.Items[0].Path);

        _box.SwapDrive();
        (await cleanup.ProposeAsync(plan, new[] { 1 })).Should().BeEquivalentTo(new { Receipt = (StorageReceipt?)null });
    }

    /// <summary>Stands in for the comparison of whole checkouts, which belongs to the projects area.</summary>
    private sealed class FakeCoverage(Func<string, WorkCoverage> answer) : IWorkCoverage
    {
        public List<string> Asked { get; } = new();

        public bool Fails { get; set; }

        public Task<WorkCoverage> CheckAsync(string folder, IReadOnlyList<string>? others = null, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default)
        {
            Asked.Add(folder);
            return Fails ? Task.FromException<WorkCoverage>(new IOException("It cannot be read.")) : Task.FromResult(answer(folder));
        }
    }
}
