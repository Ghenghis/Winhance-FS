using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Core.Features.FileManager.Models;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;
using NexusSearchResult = Winhance.Core.Features.FileManager.Interfaces.NexusSearchResult;

namespace Winhance.Tests.FileManager;

/// <summary>1.8.0 File Browser: tabs and their saved session, the path bar, the transfer queue with conflicts, Undo, quick search.</summary>
[Collection("SafeDirectoryCopyHooks")]
public sealed class BrowserTabsAndTransfersTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-tabs-" + Guid.NewGuid().ToString("N"));

    public BrowserTabsAndTransfersTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "A"));
        Directory.CreateDirectory(Path.Combine(_root, "B"));
        Directory.CreateDirectory(Path.Combine(_root, "C"));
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

    private string Dir(string name) => Path.Combine(_root, name);

    private static async Task Until(Func<bool> condition, string what)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(25);
        }

        condition().Should().BeTrue(what);
    }

    private static DualPaneBrowserViewModel Create(IBrowserSessionStore? store = null)
    {
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileSystemEntry>());
        var services = new Dictionary<Type, object> { [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel() };
        if (store != null)
        {
            services[typeof(IBrowserSessionStore)] = store;
        }

        var sp = new Mock<IServiceProvider>();
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        return new DualPaneBrowserViewModel(fm.Object, sp.Object);
    }

    [Fact]
    public async Task Tabs_KeepTheirOwnFolderAndHistory_CloseAndReopen()
    {
        var vm = Create();
        await Until(() => vm.LeftTabs.Count == 1, "each pane starts with one tab");
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("B"));
        var first = vm.SelectedLeftTab!;
        first.Path.Should().Be(Dir("B"));
        first.Title.Should().Be("B");

        vm.IsLeftPaneActive = true;
        vm.NewTabCommand.Execute("Left");
        vm.LeftTabs.Should().HaveCount(2);
        var second = vm.SelectedLeftTab!;
        second.Should().NotBeSameAs(first);
        second.Path.Should().Be(Dir("B"), "a new tab shows the same folder");
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("C"));
        second.Path.Should().Be(Dir("C"));
        second.Back.Should().ContainSingle().Which.Should().Be(Dir("B"));

        vm.SelectedLeftTab = first;
        vm.LeftPanePath.Should().Be(Dir("B"));
        vm.LeftPathHistory.Should().BeSameAs(first.Back, "Back follows the tab");
        vm.LeftPathHistory.Peek().Should().Be(Dir("A"));

        vm.NextTabCommand.Execute(null);
        vm.SelectedLeftTab.Should().BeSameAs(second);

        vm.CloseTabCommand.Execute(second);
        vm.LeftTabs.Should().ContainSingle().Which.Should().BeSameAs(first);
        vm.SelectedLeftTab.Should().BeSameAs(first);
        vm.CloseTabCommand.Execute(first);
        vm.LeftTabs.Should().ContainSingle("the last tab of a pane stays open");

        vm.ReopenClosedTabCommand.Execute(null);
        vm.LeftTabs.Should().HaveCount(2);
        vm.SelectedLeftTab!.Path.Should().Be(Dir("C"));
    }

    [Fact]
    public async Task Session_IsRestored_SkipsMissingFolders_AndIsSavedAfterChanges()
    {
        var saved = new List<BrowserSession>();
        var store = new Mock<IBrowserSessionStore>();
        store.Setup(s => s.LoadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new BrowserSession(
            new PaneSession(new[] { Dir("A"), Dir("gone"), Dir("B") }, 2),
            new PaneSession(new[] { Dir("C") }, 0),
            LeftActive: false));
        store.Setup(s => s.SaveAsync(It.IsAny<BrowserSession>(), It.IsAny<CancellationToken>()))
            .Callback((BrowserSession s, CancellationToken _) => saved.Add(s))
            .Returns(Task.CompletedTask);

        var vm = Create(store.Object);

        await Until(() => vm.LeftTabs.Count == 2, "the two existing folders come back as tabs");
        vm.LeftTabs.Select(t => t.Path).Should().Equal(Dir("A"), Dir("B"));
        vm.SelectedLeftTab!.Path.Should().Be(Dir("B"));
        vm.LeftPanePath.Should().Be(Dir("B"));
        vm.RightPanePath.Should().Be(Dir("C"));
        vm.IsLeftPaneActive.Should().BeFalse();

        vm.NewTabCommand.Execute("Right");
        await Until(() => saved.Any(s => s.Right.Tabs.Count == 2), "opening a tab saves the session");
        saved[^1].Left.Tabs.Should().Equal(Dir("A"), Dir("B"));
        saved[^1].Right.Selected.Should().Be(1);
    }

    [Fact]
    public async Task A_Slow_Listing_Of_A_Folder_Left_Behind_Never_Replaces_The_Current_One()
    {
        var slow = new TaskCompletionSource<IEnumerable<FileSystemEntry>>();
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string path, CancellationToken _) => path == Dir("A")
                ? slow.Task
                : Task.FromResult<IEnumerable<FileSystemEntry>>(new[] { new FileSystemEntry { Name = "fromB.txt", FullPath = Path.Combine(path, "fromB.txt") } }));
        var services = new Dictionary<Type, object> { [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel() };
        var sp = new Mock<IServiceProvider>();
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        var vm = new DualPaneBrowserViewModel(fm.Object, sp.Object);
        await Until(() => vm.LeftTabs.Count == 1, "the pane has its tab");

        var leftBehind = vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("B"));
        slow.SetResult(new[] { new FileSystemEntry { Name = "fromA.txt", FullPath = Path.Combine(Dir("A"), "fromA.txt") } });
        await leftBehind;

        vm.LeftPanePath.Should().Be(Dir("B"));
        vm.LeftPaneItems.Select(i => i.Name).Should().Contain("fromB.txt").And.NotContain("fromA.txt");
    }

    [Fact]
    public async Task A_Folder_That_Fails_To_Load_Does_Not_Keep_The_Previous_Folders_Items()
    {
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string path, CancellationToken _) => path == Dir("B")
                ? Task.FromException<IEnumerable<FileSystemEntry>>(new UnauthorizedAccessException("denied"))
                : Task.FromResult<IEnumerable<FileSystemEntry>>(new[] { new FileSystemEntry { Name = "fromA.txt", FullPath = Path.Combine(path, "fromA.txt") } }));
        var services = new Dictionary<Type, object> { [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel() };
        var sp = new Mock<IServiceProvider>();
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        var vm = new DualPaneBrowserViewModel(fm.Object, sp.Object);
        await Until(() => vm.LeftTabs.Count == 1, "the pane has its tab");

        await vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));
        vm.LeftPaneItems.Select(i => i.Name).Should().Contain("fromA.txt");
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("B"));

        vm.LeftPaneItems.Select(i => i.Name).Should().NotContain("fromA.txt");
        vm.StatusMessage.Should().Contain("denied");
    }

    [Fact]
    public void PathBar_SplitsDrivesAndShares()
    {
        DualPaneBrowserViewModel.BuildCrumbs(@"C:\Users\me\Documents", true)
            .Select(c => (c.Name, c.Path)).Should().Equal(
                ("C:", @"C:\"),
                ("Users", @"C:\Users"),
                ("me", @"C:\Users\me"),
                ("Documents", @"C:\Users\me\Documents"));
        DualPaneBrowserViewModel.BuildCrumbs(@"\\server\share\folder", false)
            .Select(c => c.Path).Should().Equal(@"\\server\share", @"\\server\share\folder");
        DualPaneBrowserViewModel.BuildCrumbs(@"D:\", true).Should().ContainSingle().Which.IsLeft.Should().BeTrue();
    }

    [Fact]
    public async Task PathBar_FollowsNavigation_AndOpensAFolderOnClick()
    {
        var vm = Create();
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));
        vm.LeftCrumbs[^1].Path.Should().Be(Dir("A"));

        await vm.NavigateCrumbCommand.ExecuteAsync(vm.LeftCrumbs[^2]);
        vm.LeftPanePath.Should().Be(_root.TrimEnd('\\'));
        vm.ListSubfolders(_root).Should().Equal("A", "B", "C");
    }

    [Fact]
    public async Task CopyConflict_AsksInTheTransfersPanel_KeepBoth_ThenUndo()
    {
        var file = Path.Combine(Dir("A"), "report.txt");
        File.WriteAllText(file, "new");
        File.WriteAllText(Path.Combine(Dir("B"), "report.txt"), "old");
        var recycled = new List<string>();
        string? Recycle(string path)
        {
            recycled.Add(path);
            File.Delete(path);
            return null;
        }

        var vm = Create();
        vm.UseFileServices(new FileTransferService { Recycle = p => Recycle(p) }, new FileUndoService { Recycle = p => Recycle(p) });
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));
        await vm.NavigateRightCommand.ExecuteAsync(Dir("B"));
        vm.SelectedLeftItem = new FileItemViewModel { Name = "report.txt", FullPath = file };

        var copy = vm.CopyToOtherPaneCommand.ExecuteAsync(null);
        await Until(() => vm.Transfers.Count == 1 && vm.Transfers[0].HasConflict, "the name conflict is shown in the transfers panel");
        var job = vm.Transfers[0];
        job.CanReplace.Should().BeTrue();
        job.ConflictText.Should().Contain("report.txt");
        vm.HasTransfers.Should().BeTrue();

        job.ResolveCommand.Execute("KeepBoth");
        await copy;

        File.ReadAllText(Path.Combine(Dir("B"), "report (1).txt")).Should().Be("new");
        File.ReadAllText(Path.Combine(Dir("B"), "report.txt")).Should().Be("old");
        job.IsActive.Should().BeFalse();
        job.State.Should().Be("Done");
        vm.CanUndo.Should().BeTrue();
        vm.UndoToolTip.Should().StartWith("Undo: Copy \"report.txt\" to");

        await vm.UndoLastCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().StartWith("Undone: Copy");
        File.Exists(Path.Combine(Dir("B"), "report (1).txt")).Should().BeFalse();
        recycled.Should().ContainSingle();
        vm.CanUndo.Should().BeFalse();
    }

    [Fact]
    public async Task CancelWhileAConflictIsOpen_StopsTheTransfer()
    {
        var file = Path.Combine(Dir("A"), "x.txt");
        File.WriteAllText(file, "new");
        File.WriteAllText(Path.Combine(Dir("B"), "x.txt"), "old");
        var vm = Create();
        vm.UseFileServices(new FileTransferService { Recycle = _ => "not used" }, new FileUndoService());
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));
        await vm.NavigateRightCommand.ExecuteAsync(Dir("B"));
        vm.SelectedLeftItem = new FileItemViewModel { Name = "x.txt", FullPath = file };

        var move = vm.MoveToOtherPaneCommand.ExecuteAsync(null);
        await Until(() => vm.Transfers.Count == 1 && vm.Transfers[0].HasConflict, "conflict prompt");
        vm.Transfers[0].CancelCommand.Execute(null);
        await move;

        vm.Transfers[0].State.Should().Be("Cancelled");
        File.Exists(file).Should().BeTrue("nothing was moved");
        File.ReadAllText(Path.Combine(Dir("B"), "x.txt")).Should().Be("old");
    }

    [Fact]
    public async Task RenameAndNewFolder_CanBeUndone()
    {
        var file = Path.Combine(Dir("A"), "before.txt");
        File.WriteAllText(file, "x");
        var vm = Create();
        vm.UseFileServices(new FileTransferService(), new FileUndoService { Recycle = p => DeleteFolder(p) });
        await vm.NavigateLeftCommand.ExecuteAsync(Dir("A"));

        vm.RenamingItem = new FileItemViewModel { Name = "before.txt", FullPath = file };
        await vm.CompleteRenameCommand.ExecuteAsync("after.txt");
        File.Exists(Path.Combine(Dir("A"), "after.txt")).Should().BeTrue();
        await vm.UndoLastCommand.ExecuteAsync(null);
        File.Exists(file).Should().BeTrue("Undo renames it back");

        vm.IsLeftPaneActive = true;
        await vm.NewFolderCommand.ExecuteAsync(null);
        Directory.Exists(Path.Combine(Dir("A"), "New Folder")).Should().BeTrue();
        await vm.UndoLastCommand.ExecuteAsync(null);
        Directory.Exists(Path.Combine(Dir("A"), "New Folder")).Should().BeFalse("an empty new folder is removed again");
    }

    private static string? DeleteFolder(string path)
    {
        Directory.Delete(path);
        return null;
    }

    [Fact]
    public async Task QuickSearch_ShowsResults_AndExplainsAMissingIndex()
    {
        var engine = new Mock<INexusIndexerService>();
        engine.SetupGet(e => e.IsAvailable).Returns(true);
        engine.SetupGet(e => e.HasIndex).Returns(true);
        engine.Setup(e => e.SearchAsync("rep", 50, It.IsAny<CancellationToken>(), NexusSort.Relevance)).ReturnsAsync(new NexusSearchResult(120, 3, new[]
        {
            new NexusFileEntry { Name = "report.pdf", Path = @"C:\Docs\report.pdf", Folder = @"C:\Docs", Size = 2048 },
            new NexusFileEntry { Name = "reports", Path = @"C:\Docs\reports", Folder = @"C:\Docs", IsDirectory = true },
        }));
        var vm = new QuickSearchViewModel(engine.Object) { Query = "rep" };
        await vm.Pending;

        vm.Results.Select(r => r.Name).Should().Equal("report.pdf", "reports");
        vm.Selected.Should().BeSameAs(vm.Results[0]);
        vm.Results[1].Detail.Should().Be("Folder");
        vm.Status.Should().Contain("120 matches");

        vm.Query = string.Empty;
        await vm.Pending;
        vm.Results.Should().BeEmpty();
        vm.Status.Should().Be(QuickSearchViewModel.Hint);

        var empty = new Mock<INexusIndexerService>();
        empty.SetupGet(e => e.IsAvailable).Returns(true);
        empty.SetupGet(e => e.HasIndex).Returns(false);
        var none = new QuickSearchViewModel(empty.Object) { Query = "x" };
        await none.Pending;
        none.Status.Should().Contain("Build Index");
        empty.Verify(e => e.LoadSavedIndexAsync(It.IsAny<CancellationToken>()), Times.Once, "the saved index is loaded once on first use");
    }
}
