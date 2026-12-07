using System;
using System.Collections.Generic;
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

/// <summary>1.9.0: the space map (treemap) from the search index, with Recycle Bin and Undo.</summary>
public sealed class SpaceMapTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-map-" + Guid.NewGuid().ToString("N"));

    public SpaceMapTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Videos"));
        File.WriteAllBytes(Path.Combine(_root, "Videos", "big.mkv"), new byte[100]);
        File.WriteAllBytes(Path.Combine(_root, "notes.txt"), new byte[10]);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private Mock<INexusIndexerService> Index()
    {
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(true);
        index.Setup(i => i.GetFolderSizesAsync(null, false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusFolderReport(null, 110, 2, true, 1, new[] { new NexusFolderSize(_root, Path.GetFileName(_root), true, 110, 2) }));
        index.Setup(i => i.GetFolderSizesAsync(_root, false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusFolderReport(_root, 115, 3, false, 1, new[]
            {
                new NexusFolderSize(Path.Combine(_root, "Videos"), "Videos", true, 100, 1),
                new NexusFolderSize(Path.Combine(_root, "notes.txt"), "notes.txt", false, 10, 0),
                new NexusFolderSize(Path.Combine(_root, "empty"), "empty", true, 0, 0),
            }));
        index.Setup(i => i.GetFolderSizesAsync(Path.Combine(_root, "Videos"), false, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusFolderReport(Path.Combine(_root, "Videos"), 100, 1, true, 1, new[] { new NexusFolderSize(Path.Combine(_root, "Videos", "big.mkv"), "big.mkv", false, 100, 0) }));
        return index;
    }

    [Fact]
    public async Task Boxes_Are_Coloured_By_What_Most_Of_Them_Is_With_A_Legend()
    {
        var index = Index();
        static NexusKindScope Scope(string path, params (string Kind, long Size)[] kinds) =>
            new(path, kinds.Sum(k => k.Size), 1, kinds.Select(k => new NexusKindTotal(k.Kind, k.Size, 1)).ToList(), Array.Empty<NexusTypeTotal>(), 1);
        index.Setup(i => i.GetChildKindsAsync(_root, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusKindReport(new[]
            {
                Scope(Path.Combine(_root, "Videos"), ("video", 90), ("documents", 10)),
                Scope(Path.Combine(_root, "notes.txt"), ("documents", 10)),
            }, true, 1));
        var vm = new SpaceMapViewModel(index.Object, null, null);

        await vm.ShowTopCommand.ExecuteAsync(null);
        vm.Legend.Should().BeEmpty("no kinds were given for the drives");
        await vm.OpenCommand.ExecuteAsync(vm.Items[0]);

        vm.Items[0].KindTitle.Should().Be("Video");
        vm.Items[0].Fill.Should().BeSameAs(DriveAtlasViewModel.BrushOf("video"));
        vm.Items[1].KindTitle.Should().Be("Documents");
        vm.Items[^1].Fill.Should().BeNull("\"Other\" keeps the map's own colour");
        vm.Legend.Select(k => (k.Title, k.PercentText)).Should().Equal(("Video", "82%"), ("Documents", "18%"));
    }

    [Fact]
    public async Task Switching_The_Colouring_Repaints_The_Same_Boxes_Without_Asking_The_Index_Again()
    {
        var index = Index();
        static NexusKindScope Scope(string path, long size, long[] ages, long copies, long cleanable) =>
            new(path, size, 1, new[] { new NexusKindTotal("video", size, 1) }, Array.Empty<NexusTypeTotal>(), 1)
            {
                Facts = new NexusScopeFacts(ages, copies, cleanable),
            };
        index.Setup(i => i.GetChildKindsAsync(_root, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusKindReport(new[]
            {
                Scope(Path.Combine(_root, "Videos"), 100, new long[] { 0, 70, 30, 0 }, 50, 0),
                Scope(Path.Combine(_root, "notes.txt"), 10, new long[] { 0, 0, 0, 10 }, 0, 10),
            }, true, 1));
        var vm = new SpaceMapViewModel(index.Object, null, null);
        await vm.ShowTopCommand.ExecuteAsync(null);
        await vm.OpenCommand.ExecuteAsync(vm.Items[0]);
        var boxes = vm.Items.ToList();
        var collectionChanges = 0;
        vm.Items.CollectionChanged += (_, _) => collectionChanges++;

        vm.ColourBy = "age";
        vm.Items[0].KindTitle.Should().Be("Changed this year");
        vm.Items[1].KindTitle.Should().Be("Older than 3 years");
        vm.Items[0].Parts!.Select(p => p.Size).Should().Equal(0, 70, 30, 0);
        vm.Legend.Select(k => (k.Title, k.PercentText)).Should().Equal(
            ("Changed this year", "64%"), ("1 to 3 years old", "27%"), ("Older than 3 years", "9.1%"));

        vm.ColourBy = "copies";
        vm.Items[0].KindTitle.Should().Be("50% in copies");
        vm.Items[1].KindTitle.Should().Be("0% in copies");
        vm.Items[1].Fill.Should().NotBeSameAs(vm.Items[0].Fill);

        vm.ColourBy = "clean";
        vm.Items[1].KindTitle.Should().Be("100% safe to clean");
        vm.Legend.Select(k => k.Title).Should().Equal("Safe to clean", "Keep");

        vm.ColourBy = "kind";
        vm.Items[0].KindTitle.Should().Be("Video");

        vm.Items.Should().Equal(boxes, "the same boxes are repainted, not made again");
        collectionChanges.Should().Be(0, "switching the colouring does not rebuild the map");
        index.Verify(i => i.GetChildKindsAsync(_root, It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public void Facts_In_A_Kind_Reply_Are_Read()
    {
        var report = NexusIndexerService.ParseKinds(
            """{"ok":true,"complete":true,"ms":1,"scopes":[{"path":"C:\\A","size":9,"files":1,"typeCount":1,"kinds":[],"types":[],"facts":{"ages":[1,2,3,4],"copies":5,"cleanable":6}},{"path":"C:\\B","size":0,"files":0,"typeCount":0,"kinds":[],"types":[]}]}""");

        report.Scopes[0].Facts!.Ages.Should().Equal(1, 2, 3, 4);
        (report.Scopes[0].Facts!.Copies, report.Scopes[0].Facts!.Cleanable).Should().Be((5L, 6L));
        report.Scopes[1].Facts.Should().BeNull();
    }

    [Fact]
    public async Task Goes_Into_Folders_Back_Up_And_Shows_The_Path()
    {
        var vm = new SpaceMapViewModel(Index().Object, null, null);

        await vm.ShowTopCommand.ExecuteAsync(null);
        vm.CurrentFolder.Should().BeNull();
        vm.CanGoUp.Should().BeFalse();
        vm.Items.Should().ContainSingle().Which.Path.Should().Be(_root);

        await vm.OpenCommand.ExecuteAsync(vm.Items[0]);
        vm.CurrentFolder.Should().Be(_root);
        vm.Items.Select(i => i.Name).Should().Equal("Videos", "notes.txt", "Other (smaller items)");
        vm.Items[^1].Size.Should().Be(5, "the index counts 115 bytes, 110 are shown");
        vm.Status.Should().Contain("totals can be low", "this report is not complete");
        vm.Crumbs.First().Name.Should().Be("All drives");
        vm.Crumbs.Last().Path.Should().Be(_root);

        await vm.OpenCommand.ExecuteAsync(vm.Items[1]); // a file: nothing happens
        vm.CurrentFolder.Should().Be(_root);

        await vm.OpenCommand.ExecuteAsync(vm.Items[0]);
        vm.CurrentFolder.Should().Be(Path.Combine(_root, "Videos"));
        await vm.UpCommand.ExecuteAsync(null);
        vm.CurrentFolder.Should().Be(_root);
        await vm.OpenCrumbCommand.ExecuteAsync(vm.Crumbs[0]);
        vm.CurrentFolder.Should().BeNull();
    }

    [Fact]
    public async Task The_Selected_Item_Goes_To_The_Recycle_Bin_After_Asking_With_Undo()
    {
        var bin = Path.Combine(_root, "..", Path.GetFileName(_root) + "-bin");
        Directory.CreateDirectory(bin);
        RecycleOutcome Recycle(string path)
        {
            Directory.Move(path, Path.Combine(bin, Guid.NewGuid().ToString("N")));
            return new RecycleOutcome(null, null);
        }

        var undo = new FileUndoService();
        var vm = new SpaceMapViewModel(Index().Object, new FileTransferService { Recycle = Recycle }, undo);
        var asked = 0;
        vm.Confirm = _ => ++asked > 1;
        await vm.ShowTopCommand.ExecuteAsync(null);
        await vm.OpenCommand.ExecuteAsync(vm.Items[0]);
        var videos = vm.Items[0];

        await vm.RecycleCommand.ExecuteAsync(null);
        vm.Status.Should().Contain("Select");

        vm.Selected = videos;
        await vm.RecycleCommand.ExecuteAsync(null);
        Directory.Exists(Path.Combine(_root, "Videos")).Should().BeTrue("the user said no");

        await vm.RecycleCommand.ExecuteAsync(null);
        Directory.Exists(Path.Combine(_root, "Videos")).Should().BeFalse();
        vm.Items.Should().NotContain(videos);
        undo.CanUndo.Should().BeTrue();

        await vm.RecycleCommand.ExecuteAsync(vm.Items.Single(i => i.Name.StartsWith("Other", StringComparison.Ordinal)));
        vm.Status.Should().Contain("Select", "the summed-up rest is not one item");
        Directory.Delete(bin, recursive: true);
    }

    [Fact]
    public void Space_Recovery_Sections_Switch_From_Their_Radio_Buttons()
    {
        var vm = new SpaceRecoveryViewModel(null) { SpaceMap = new SpaceMapViewModel(null, null, null) };
        vm.ShowAtlas.Should().BeTrue("Space Recovery opens on the Drive Atlas (2.0)");

        vm.ShowCleanup = true; // what checking the radio button by keyboard or UI Automation does
        vm.Mode.Should().Be("Cleanup");
        vm.ShowAnalyze.Should().BeFalse();

        vm.ShowCleanup = false; // the group unchecks the old button: ignored
        vm.ShowSpaceMap = true;
        vm.Mode.Should().Be("Map");
        vm.ShowSpaceMap.Should().BeTrue();
    }
}
