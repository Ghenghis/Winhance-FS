using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Core.Features.FileManager.Models;
using FavoriteItem = Winhance.Core.Features.FileManager.Interfaces.FavoriteItem;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.Tests.FileManager;

/// <summary>1.7.0 File Browser features: history, sorting, filter, hidden items, Quick Access, preview, folder sizes.</summary>
[Collection("NexusEngine")]
public sealed class BrowserFeaturesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-browser-" + Guid.NewGuid().ToString("N"));

    public BrowserFeaturesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Big"));
        Directory.CreateDirectory(Path.Combine(_root, "Small"));
        File.WriteAllBytes(Path.Combine(_root, "Big", "video.bin"), new byte[50_000]);
        File.WriteAllBytes(Path.Combine(_root, "Small", "note.bin"), new byte[10]);
        File.WriteAllText(Path.Combine(_root, "readme.txt"), "hello preview");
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

    private static FileSystemEntry Entry(string folder, string name, bool dir = false, long size = 0, FileAttributes attrs = FileAttributes.Normal, DateTime? modified = null) => new()
    {
        Name = name,
        FullPath = Path.Combine(folder, name),
        IsDirectory = dir,
        Size = size,
        Attributes = dir ? attrs | FileAttributes.Directory : attrs,
        DateModified = modified ?? new DateTime(2024, 1, 1),
        Extension = dir ? string.Empty : Path.GetExtension(name),
    };

    private static (DualPaneBrowserViewModel Vm, Mock<IFavoritesService> Favorites) Create(Dictionary<string, FileSystemEntry[]> folders, INexusIndexerService? indexer = null)
    {
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
          .ReturnsAsync((string p, CancellationToken _) => folders.TryGetValue(p, out var e) ? e : Array.Empty<FileSystemEntry>());

        var favorites = new Mock<IFavoritesService>();
        var list = new ObservableCollection<FavoriteItem>();
        favorites.SetupGet(f => f.Favorites).Returns(list);
        favorites.Setup(f => f.GetFavoriteByPath(It.IsAny<string>()))
                 .Returns((string p) => list.FirstOrDefault(f => string.Equals(f.Path, p, StringComparison.OrdinalIgnoreCase)));
        favorites.Setup(f => f.AddFavorite(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<string?>()))
                 .Returns((string p, string? n, string? g) =>
                 {
                     var item = new FavoriteItem { Path = p, Name = n ?? Path.GetFileName(p) };
                     list.Add(item);
                     return item;
                 });
        favorites.Setup(f => f.RemoveFavorite(It.IsAny<FavoriteItem>())).Callback((FavoriteItem f) => list.Remove(f));
        favorites.Setup(f => f.SaveAsync()).Returns(Task.CompletedTask);
        favorites.Setup(f => f.LoadAsync()).Returns(Task.CompletedTask);

        var sp = new Mock<IServiceProvider>();
        var services = new Dictionary<Type, object>
        {
            [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel(),
            [typeof(IFavoritesService)] = favorites.Object,
        };
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        var vm = new DualPaneBrowserViewModel(fm.Object, sp.Object);
        vm.UseIndexer(indexer);
        return (vm, favorites);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Sorting_And_Refreshing_Keep_The_Whole_Selection_By_Path()
    {
        // Review (1.7): a re-sort kept only one selected item, and a refresh (new item objects) kept none.
        var folder = @"C:\Sel";
        var (vm, _) = Create(new()
        {
            [folder] = new[] { Entry(folder, "a.txt", size: 1), Entry(folder, "b.txt", size: 2), Entry(folder, "c.txt", size: 3) },
        });
        await vm.NavigateLeftCommand.ExecuteAsync(folder);
        PaneSelection? restored = null;
        vm.SelectionRestored += (_, s) => restored = s;
        vm.SelectedLeftItem = vm.LeftPaneItems.Single(i => i.Name == "c.txt");
        vm.SelectedLeftItems.Add(vm.LeftPaneItems.Single(i => i.Name == "a.txt"));

        vm.SortByColumnCommand.Execute("Size");
        vm.SelectedLeftItems.Select(i => i.Name).Should().BeEquivalentTo("a.txt", "c.txt");
        vm.SelectedLeftItem!.Name.Should().Be("c.txt", "the current item stays current");
        restored!.Items.Select(i => i.Name).Should().BeEquivalentTo("a.txt", "c.txt");

        await vm.LoadLeftPaneCommand.ExecuteAsync(null); // new FileItemViewModel objects for the same files
        vm.SelectedLeftItems.Select(i => i.Name).Should().BeEquivalentTo("a.txt", "c.txt");
        vm.SelectedLeftItems.Should().OnlyContain(i => vm.LeftPaneItems.Contains(i), "the new items are selected, not the old ones");

        vm.PaneFilter = "a";
        vm.SelectedLeftItems.Select(i => i.Name).Should().Equal("a.txt");
        vm.SelectedLeftItem!.Name.Should().Be("a.txt");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Back_And_Forward_Walk_The_History()
    {
        var (vm, _) = Create(new());
        await vm.NavigateLeftCommand.ExecuteAsync(@"C:\A");
        await vm.NavigateLeftCommand.ExecuteAsync(@"C:\A\B");

        await vm.GoBackLeftCommand.ExecuteAsync(null);
        vm.LeftPanePath.Should().Be(@"C:\A");
        await vm.GoForwardLeftCommand.ExecuteAsync(null);
        vm.LeftPanePath.Should().Be(@"C:\A\B");

        await vm.GoBackLeftCommand.ExecuteAsync(null);
        await vm.NavigateLeftCommand.ExecuteAsync(@"C:\Other");
        await vm.GoForwardLeftCommand.ExecuteAsync(null);
        vm.LeftPanePath.Should().Be(@"C:\Other", "navigating somewhere new clears the forward history");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Column_Click_Sorts_And_Second_Click_Reverses()
    {
        var dir = @"C:\S";
        var (vm, _) = Create(new()
        {
            [dir] = new[]
            {
                Entry(dir, "b.txt", size: 300, modified: new DateTime(2024, 3, 1)),
                Entry(dir, "a.txt", size: 100, modified: new DateTime(2024, 1, 1)),
                Entry(dir, "c.txt", size: 200, modified: new DateTime(2024, 2, 1)),
            },
        });
        await vm.NavigateLeftCommand.ExecuteAsync(dir);
        vm.LeftPaneItems.Select(i => i.Name).Should().Equal("a.txt", "b.txt", "c.txt");
        vm.NameHeader.Should().Be("Name ▲");

        vm.SortByColumnCommand.Execute("Size");
        vm.LeftPaneItems.Select(i => i.Name).Should().Equal("b.txt", "c.txt", "a.txt");
        vm.SizeHeader.Should().Be("Size ▼", "sizes sort largest first on the first click");
        vm.NameHeader.Should().Be("Name");

        vm.SortByColumnCommand.Execute("Size");
        vm.LeftPaneItems.Select(i => i.Name).Should().Equal("a.txt", "c.txt", "b.txt");

        vm.SortByColumnCommand.Execute("Date");
        vm.LeftPaneItems.First().Name.Should().Be("b.txt", "newest first");
        vm.IsLeftPaneActive.Should().BeTrue("re-sorting must not switch the active pane");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Filter_Applies_To_The_Active_Pane_And_Hidden_Toggle_Hides_Items()
    {
        var dir = @"C:\F";
        var (vm, _) = Create(new()
        {
            [dir] = new[]
            {
                new FileSystemEntry { Name = "..", FullPath = @"C:\", IsDirectory = true, IsParentDirectory = true },
                Entry(dir, "IMG_0001.jpg"),
                Entry(dir, "IMG_0002.png"),
                Entry(dir, "notes.txt"),
                Entry(dir, "desktop.ini", attrs: FileAttributes.Hidden | FileAttributes.System),
            },
        });
        vm.RightPanePath = dir;
        await vm.LoadRightPaneCommand.ExecuteAsync(null);
        await vm.NavigateLeftCommand.ExecuteAsync(dir);
        vm.IsLeftPaneActive = true;

        vm.PaneFilter = "img";
        vm.LeftPaneItems.Select(i => i.Name).Should().Equal("..", "IMG_0001.jpg", "IMG_0002.png");
        vm.RightPaneItems.Should().HaveCount(5, "the other pane is not filtered");
        vm.StatusMessage.Should().Contain("2 of 4");

        vm.PaneFilter = "*.jpg";
        vm.LeftPaneItems.Select(i => i.Name).Should().Equal("..", "IMG_0001.jpg");

        vm.IsLeftPaneActive = false;
        vm.PaneFilter.Should().BeEmpty("switching panes clears the filter");
        vm.LeftPaneItems.Should().HaveCount(5);

        vm.ShowHiddenFiles = false;
        vm.LeftPaneItems.Select(i => i.Name).Should().NotContain("desktop.ini");
        vm.RightPaneItems.Select(i => i.Name).Should().NotContain("desktop.ini");
        vm.ToggleHiddenFilesCommand.Execute(null);
        vm.LeftPaneItems.Select(i => i.Name).Should().Contain("desktop.ini");

        DualPaneBrowserViewModel.NameMatches("Report 2024.pdf", "2024").Should().BeTrue();
        DualPaneBrowserViewModel.NameMatches("Report.pdf", "r*.PDF").Should().BeTrue();
        DualPaneBrowserViewModel.NameMatches("a.b", "a?b").Should().BeTrue("? matches one character, . is literal");
        DualPaneBrowserViewModel.NameMatches("axxb", "a?b").Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Quick_Access_Lists_Known_Folders_And_Pins_The_Current_Folder()
    {
        var (vm, favorites) = Create(new());
        await vm.NavigateLeftCommand.ExecuteAsync(_root);
        vm.BuildQuickAccess();
        vm.QuickAccessItems.Should().Contain(q => q.Name == "Home");

        vm.ToggleFavoriteFolderCommand.Execute(null);
        favorites.Verify(f => f.AddFavorite(_root, null, null), Times.Once);
        vm.QuickAccessItems.Should().Contain(q => q.Path == _root && q.IsFavorite);

        await vm.NavigateLeftCommand.ExecuteAsync(@"C:\Elsewhere");
        await vm.OpenQuickAccessCommand.ExecuteAsync(vm.QuickAccessItems.Single(q => q.Path == _root));
        vm.LeftPanePath.Should().Be(_root);

        vm.ToggleFavoriteFolderCommand.Execute(null);
        vm.QuickAccessItems.Should().NotContain(q => q.Path == _root, "a second Ctrl+D unpins it");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Preview_Shows_Text_Files_And_Folder_Details()
    {
        var (vm, _) = Create(new());
        vm.IsPreviewVisible = true;
        vm.PreviewTitle.Should().Be("Select a file to preview it");

        var file = new FileItemViewModel { Name = "readme.txt", FullPath = Path.Combine(_root, "readme.txt"), Size = 13 };
        vm.SelectedLeftItem = file;
        vm.PreviewTitle.Should().Be("readme.txt");
        (await WaitFor(() => vm.PreviewText != null)).Should().BeTrue();
        vm.PreviewText.Should().Be("hello preview");

        var binary = Path.Combine(_root, "Big", "video.bin");
        vm.SelectedLeftItem = new FileItemViewModel { Name = "video.bin", FullPath = binary, Size = 50_000 };
        (await WaitFor(() => vm.PreviewText != null)).Should().BeTrue();
        vm.PreviewText.Should().Be("No preview for this type of file.");

        vm.SelectedLeftItem = new FileItemViewModel { Name = "Big", FullPath = Path.Combine(_root, "Big"), IsDirectory = true, FolderSize = 50_000 };
        vm.PreviewDetails.Should().StartWith("Folder ·").And.Contain("inside");
        vm.PreviewText.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Folder_Sizes_Come_From_The_Search_Index()
    {
        var engine = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        engine.IsAvailable.Should().BeTrue(engine.UnavailableReason);
        await engine.BuildIndexAsync(new[] { _root });

        var entries = new[]
        {
            Entry(_root, "Small", dir: true),
            Entry(_root, "Big", dir: true),
            Entry(_root, "readme.txt", size: 13),
        };
        var (vm, _) = Create(new() { [_root] = entries }, engine);
        vm.SortByColumnCommand.Execute("Size");
        await vm.NavigateLeftCommand.ExecuteAsync(_root);

        (await WaitFor(() => vm.LeftPaneItems.Any(i => i.FolderSize != null))).Should().BeTrue();
        var big = vm.LeftPaneItems.Single(i => i.Name == "Big");
        big.FolderSize.Should().Be(50_000);
        big.SizeDisplay.Should().NotBe("<DIR>");
        (await WaitFor(() => vm.LeftPaneItems.First().Name == "Big")).Should().BeTrue("sorted by size, the 50 KB folder comes first");

        vm.ShowFolderSizes = false;
        big.FolderSize.Should().BeNull();
        big.SizeDisplay.Should().Be("<DIR>");
    }

    private static async Task<bool> WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(30);
        }

        return condition();
    }
}
