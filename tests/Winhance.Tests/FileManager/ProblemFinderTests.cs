using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan H10: each problem finder on a temp folder fixture, both from the live name index (the engine's
/// <c>nexus_index_problems</c>) and by walking the folder, and the safe fix (to the Recycle Bin, checked again, asking
/// first, with Undo).
/// </summary>
[Collection("NexusEngine")]
public sealed class ProblemFinderTests : IDisposable
{
    private static readonly DateTime Now = DateTime.UtcNow;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-problems-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;

    public ProblemFinderTests()
    {
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        File.WriteAllText(Path.Combine(_data, "keep.txt"), "a file, so the data folder itself is not empty");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    /// <summary>Finds the problems of the fixture from the index (built of the fixture only) or by walking it.</summary>
    private async Task<ProblemScan> FindAsync(bool fromIndex, long crowded = 100_000)
    {
        NexusIndexerService? index = null;
        if (fromIndex)
        {
            index = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
            index.IsAvailable.Should().BeTrue(index.UnavailableReason);
            await index.BuildIndexAsync(new[] { _data });
        }

        var scan = await new ProblemFinderService(index, null, () => Now, crowded, 260).FindAsync(fromIndex ? null : _data);
        scan.Note.Should().BeNull();
        scan.FromIndex.Should().Be(fromIndex);
        return scan;
    }

    private static ProblemGroup Group(ProblemScan scan, ProblemKind kind) => scan.Groups.Single(g => g.Kind == kind);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paths_Too_Long_Are_Named_At_The_Outermost_Too_Long_Entry(bool fromIndex)
    {
        var deep = _data;
        while (deep.Length < 230)
        {
            deep = Path.Combine(deep, "a-fairly-long-folder-name");
        }

        Directory.CreateDirectory(deep);
        var tooLong = Path.Combine(deep, new string('x', 270 - deep.Length - 1));
        Directory.CreateDirectory(tooLong);
        File.WriteAllText(Path.Combine(tooLong, "inside.txt"), "x");

        var group = Group(await FindAsync(fromIndex), ProblemKind.LongPath);

        group.Items.Should().ContainSingle();
        group.Items[0].Path.Should().Be(tooLong);
        group.Items[0].Count.Should().Be(2, "the folder and the file in it");
        group.Items[0].Size.Should().Be(tooLong.Length);
        group.Items[0].CanRecycle.Should().BeFalse("long paths are explained, not removed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Names_That_Differ_Only_By_Case_Are_Grouped_Per_Folder(bool fromIndex)
    {
        var folder = Path.Combine(_data, "wsl");
        Directory.CreateDirectory(folder);
        if (!MakeCaseSensitive(folder))
        {
            // Windows without case-sensitive folders (no WSL, no rights): the grouping itself is still checked.
            ProblemWalker.CaseClashes(new[] { "Readme.md", "README.md", "other.txt" })
                .Should().ContainSingle().Which.Should().Equal("README.md", "Readme.md");
            return;
        }

        File.WriteAllText(Path.Combine(folder, "Readme.md"), "one");
        File.WriteAllText(Path.Combine(folder, "README.md"), "two");
        File.WriteAllText(Path.Combine(folder, "other.txt"), "x");

        var group = Group(await FindAsync(fromIndex), ProblemKind.CaseClash);

        group.Items.Should().ContainSingle();
        group.Items[0].Path.Should().Be(folder);
        group.Items[0].Names.Should().Equal("README.md", "Readme.md");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_Folder_Trees_Are_Named_At_Their_Top_And_Folders_With_Files_Are_Not(bool fromIndex)
    {
        Directory.CreateDirectory(Path.Combine(_data, "old", "inner", "deeper"));
        Directory.CreateDirectory(Path.Combine(_data, "used", "empty-inside"));
        File.WriteAllText(Path.Combine(_data, "used", "file.txt"), "x");

        var group = Group(await FindAsync(fromIndex), ProblemKind.EmptyFolders);

        group.Items.Select(i => (i.Path, i.Count)).Should().BeEquivalentTo(new[]
        {
            (Path.Combine(_data, "old"), 3L),
            (Path.Combine(_data, "used", "empty-inside"), 1L),
        });
        group.Items.Should().OnlyContain(i => i.CanRecycle);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shortcuts_Whose_Target_Is_Gone_Are_Broken_And_Working_Ones_Are_Not(bool fromIndex)
    {
        var target = Path.Combine(_root, "target.txt");
        File.WriteAllText(target, "x");
        var broken = Path.Combine(_data, "broken.lnk");
        var working = Path.Combine(_data, "working.lnk");
        CreateShortcut(broken, target);
        CreateShortcut(working, Path.Combine(_data, "keep.txt"));
        ShortcutTarget.Read(broken).Should().Be(target, "the reader understands a shortcut Windows made");
        File.Delete(target);

        var group = Group(await FindAsync(fromIndex), ProblemKind.BrokenShortcut);

        group.Items.Should().ContainSingle();
        group.Items[0].Path.Should().Be(broken);
        group.Items[0].Target.Should().Be(target);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Files_Dated_More_Than_A_Day_Ahead_Are_Future_Dates(bool fromIndex)
    {
        var future = Path.Combine(_data, "camera.jpg");
        var soon = Path.Combine(_data, "time-zone.jpg");
        File.WriteAllText(future, "x");
        File.WriteAllText(soon, "x");
        File.SetLastWriteTimeUtc(future, Now.AddDays(40));
        File.SetLastWriteTimeUtc(soon, Now.AddHours(5));

        var group = Group(await FindAsync(fromIndex), ProblemKind.FutureDate);

        group.Items.Should().ContainSingle();
        group.Items[0].Path.Should().Be(future);
        group.Items[0].ModifiedUtc.Should().BeCloseTo(Now.AddDays(40), TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Empty_Files_Are_Listed_Except_Markers_Kept_Empty_On_Purpose(bool fromIndex)
    {
        File.WriteAllBytes(Path.Combine(_data, "failed-download.zip"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(_data, ".gitkeep"), Array.Empty<byte>());
        File.WriteAllBytes(Path.Combine(_data, "app.lock"), Array.Empty<byte>());

        var group = Group(await FindAsync(fromIndex), ProblemKind.ZeroByte);

        group.Items.Select(i => i.Path).Should().Equal(Path.Combine(_data, "failed-download.zip"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Folders_With_More_Files_Than_The_Limit_Directly_Inside_Are_Crowded(bool fromIndex)
    {
        // The limit is 100,000; the fixture uses 10 so the test stays quick.
        var many = Path.Combine(_data, "many");
        Directory.CreateDirectory(Path.Combine(many, "sub"));
        for (var i = 0; i < 12; i++)
        {
            File.WriteAllText(Path.Combine(many, $"f{i}.dat"), "x");
            File.WriteAllText(Path.Combine(many, "sub", $"f{i}.dat"), "x");
        }

        var group = Group(await FindAsync(fromIndex, crowded: 10), ProblemKind.CrowdedFolder);

        group.Items.Select(i => (i.Path, i.Count)).Should().BeEquivalentTo(new[] { (many, 12L), (Path.Combine(many, "sub"), 12L) });
    }

    [Fact]
    public async Task A_Fix_Checks_Again_Asks_First_Sends_To_The_Recycle_Bin_And_Records_Undo()
    {
        var emptyTree = Path.Combine(_data, "old", "inner");
        Directory.CreateDirectory(emptyTree);
        var zero = Path.Combine(_data, "zero.bin");
        File.WriteAllBytes(zero, Array.Empty<byte>());
        var finder = new ProblemFinderService(null, null, () => Now, 100_000, 260);
        var transfers = new Mock<IFileTransferService>();
        var undoEntry = new UndoEntry("Recycle", Array.Empty<UndoStep>());
        IReadOnlyList<string>? sent = null;
        transfers.Setup(t => t.RecycleAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, CancellationToken>((p, _) => sent = p)
            .ReturnsAsync((IReadOnlyList<string> p, CancellationToken _) => new RecycleResult(p, Array.Empty<string>(), undoEntry));
        var undo = new Mock<IFileUndoService>();
        var asked = new List<string>();
        var vm = new AtlasProblemsViewModel(finder, transfers.Object, undo.Object) { Folder = _data };
        vm.Confirm = q =>
        {
            asked.Add(q);
            return false;
        };

        await vm.FindCommand.ExecuteAsync(null);
        var empty = vm.Groups.Single(g => g.Kind == ProblemKind.EmptyFolders);
        var zeros = vm.Groups.Single(g => g.Kind == ProblemKind.ZeroByte);
        vm.Groups.Select(g => g.Title).Should().OnlyHaveUniqueItems();
        empty.Explanation.Should().Contain("Recycle Bin");

        // Declined: nothing is sent.
        await vm.RecycleAllCommand.ExecuteAsync(empty);
        asked.Should().ContainSingle().Which.Should().Contain(Path.Combine(_data, "old")).And.Contain("Undo");
        sent.Should().BeNull();

        // A file was written into the zero-byte file since: it is left alone, without asking.
        File.WriteAllText(zero, "now it has content");
        await vm.RecycleCommand.ExecuteAsync(zeros.Items[0]);
        asked.Should().HaveCount(1);
        sent.Should().BeNull();
        vm.Status.Should().Contain("Nothing was removed");

        // Accepted: checked again, sent, and Undo recorded.
        vm.Confirm = _ => true;
        await vm.RecycleAllCommand.ExecuteAsync(vm.Groups.Single(g => g.Kind == ProblemKind.EmptyFolders));
        sent.Should().Equal(Path.Combine(_data, "old"));
        undo.Verify(u => u.Record(undoEntry), Times.Once);
        vm.Status.Should().Contain("Sent 1 item");

        // An empty tree that got a file is not empty any more.
        var later = Path.Combine(_data, "later", "deep");
        Directory.CreateDirectory(later);
        var found = new FoundProblem(ProblemKind.EmptyFolders, Path.Combine(_data, "later"), 2);
        finder.StillThere(found).Should().BeTrue();
        File.WriteAllText(Path.Combine(later, "new.txt"), "x");
        finder.StillThere(found).Should().BeFalse();
        finder.StillThere(new FoundProblem(ProblemKind.LongPath, _data)).Should().BeFalse("explained kinds are never fixed");
    }

    [Fact]
    public async Task Without_An_Index_Or_A_Folder_The_Finders_Say_What_They_Need()
    {
        var scan = await new ProblemFinderService(null).FindAsync(null);

        scan.Groups.Should().BeEmpty();
        scan.Note.Should().Contain("search index");
        AtlasProblemsViewModel.StatusOf(scan).Should().Be(scan.Note);
    }

    [Fact]
    public void A_Damaged_Or_Network_Shortcut_Is_Never_Called_Broken()
    {
        ShortcutTarget.Parse(new byte[10], _data).Should().BeNull();
        ShortcutTarget.Parse(new byte[0x4C], _data).Should().BeNull("the header size is wrong");
        ShortcutTarget.IsMissing(@"\\server\share\gone.txt").Should().BeFalse("a network target cannot be checked for sure");
        ShortcutTarget.IsMissing(Path.Combine(_data, "keep.txt")).Should().BeFalse();
        ShortcutTarget.IsMissing(Path.Combine(_data, "gone.txt")).Should().BeTrue();
    }

    private static bool MakeCaseSensitive(string folder)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("fsutil.exe", $"file setCaseSensitiveInfo \"{folder}\" enable")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            p.WaitForExit(10_000);
            if (p.ExitCode != 0)
            {
                return false;
            }

            File.WriteAllText(Path.Combine(folder, "probe"), "a");
            File.WriteAllText(Path.Combine(folder, "PROBE"), "b");
            var both = Directory.GetFiles(folder).Length == 2;
            foreach (var f in Directory.GetFiles(folder))
            {
                File.Delete(f);
            }

            return both;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }

    private static void CreateShortcut(string lnk, string target)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell") ?? throw new InvalidOperationException("WScript.Shell is missing");
        dynamic shell = Activator.CreateInstance(type)!;
        dynamic link = shell.CreateShortcut(lnk);
        link.TargetPath = target;
        link.Save();
    }
}
