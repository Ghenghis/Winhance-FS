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

namespace Winhance.Tests.FileManager;

/// <summary>1.9.0: searches pinned from quick search, shown in the File Browser's Quick Access.</summary>
public sealed class SavedSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-saved-" + Guid.NewGuid().ToString("N"));

    public SavedSearchTests() => Directory.CreateDirectory(_root);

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

    private string File_ => Path.Combine(_root, "saved-searches.json");

    [Fact]
    public void Store_Adds_Once_Removes_And_Keeps_Them_Across_Restarts()
    {
        var store = new SavedSearchStore(File_);
        var changes = 0;
        store.Changed += (_, _) => changes++;

        store.Add("ext:pdf invoice").Should().BeTrue();
        store.Add("  EXT:PDF invoice ").Should().BeTrue("the same search, already saved");
        store.Add("size:>1gb", "Big files").Should().BeTrue();
        store.Add("   ").Should().BeFalse();
        store.All.Should().Equal(new SavedSearch("ext:pdf invoice", "ext:pdf invoice"), new SavedSearch("Big files", "size:>1gb"));
        changes.Should().Be(2);

        var reopened = new SavedSearchStore(File_);
        reopened.Contains("ext:pdf INVOICE").Should().BeTrue();
        reopened.Remove("ext:pdf invoice").Should().BeTrue();
        reopened.Remove("ext:pdf invoice").Should().BeFalse();
        new SavedSearchStore(File_).All.Should().ContainSingle().Which.Name.Should().Be("Big files");
    }

    [Fact]
    public void Store_Survives_A_Broken_File_And_Has_A_Limit()
    {
        File.WriteAllText(File_, "{ not json");
        var store = new SavedSearchStore(File_);
        store.All.Should().BeEmpty();

        for (var i = 0; i < SavedSearchStore.MaxSearches; i++)
        {
            store.Add($"query {i}").Should().BeTrue();
        }

        store.Add("one too many").Should().BeFalse();
        store.Add(new string('x', SavedSearchStore.MaxQueryLength + 1)).Should().BeFalse();
        new SavedSearchStore(File_).All.Should().HaveCount(SavedSearchStore.MaxSearches);
    }

    [Fact]
    public void Quick_Search_Pins_And_Unpins_The_Current_Query()
    {
        var store = new SavedSearchStore(File_);
        var vm = new QuickSearchViewModel(null, store) { Query = "report ext:docx" };
        vm.IsSaved.Should().BeFalse();
        vm.CanSave.Should().BeTrue();

        vm.ToggleSavedCommand.Execute(null);
        vm.IsSaved.Should().BeTrue();
        store.Contains("report ext:docx").Should().BeTrue();

        vm.Query = "other";
        vm.IsSaved.Should().BeFalse();
        vm.Query = "report ext:docx";
        vm.IsSaved.Should().BeTrue("the pin follows the query in the box");

        vm.ToggleSavedCommand.Execute(null);
        vm.IsSaved.Should().BeFalse();
        store.All.Should().BeEmpty();
    }

    [Fact]
    public async Task Quick_Access_Lists_Saved_Searches_Opens_Them_In_Quick_Search_And_Removes_Them()
    {
        var store = new SavedSearchStore(File_);
        store.Add("ext:pdf", "PDFs");
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileSystemEntry>());
        var services = new Dictionary<Type, object> { [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel(), [typeof(ISavedSearchStore)] = store };
        var sp = new Mock<IServiceProvider>();
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        var opened = new List<string>();
        var vm = new DualPaneBrowserViewModel(fm.Object, sp.Object) { OpenQuickSearch = opened.Add };

        vm.BuildQuickAccess();
        var item = vm.QuickAccessItems.Should().ContainSingle(i => i.Query != null).Which;
        item.Name.Should().Be("PDFs");
        item.CanRemove.Should().BeTrue();

        await vm.OpenQuickAccessCommand.ExecuteAsync(item);
        opened.Should().Equal("ext:pdf");

        store.Add("size:>1gb"); // pinned from quick search while the browser is open
        vm.QuickAccessItems.Where(i => i.Query != null).Select(i => i.Query).Should().Equal("ext:pdf", "size:>1gb");

        vm.RemoveQuickAccessCommand.Execute(item);
        store.Contains("ext:pdf").Should().BeFalse();
        vm.QuickAccessItems.Where(i => i.Query != null).Select(i => i.Query).Should().Equal("size:>1gb");
    }

    [Fact]
    public void A_File_That_Cannot_Be_Read_Is_Never_Replaced_And_Write_Failures_Are_Reported()
    {
        new SavedSearchStore(File_).Add("keep me").Should().BeTrue();

        // Locked while the app starts: nothing is read, and nothing may replace it.
        var store = new SavedSearchStore(File_);
        using (new FileStream(File_, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.All.Should().BeEmpty();
            store.Add("new one").Should().BeFalse();
        }

        store.Add("new one").Should().BeTrue("the read works once the lock is gone");
        store.All.Select(x => x.Query).Should().Equal("keep me", "new one");

        // A save that fails is reported and changes nothing.
        var changed = 0;
        store.Changed += (_, _) => changed++;
        using (new FileStream(File_, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.Add("not saved").Should().BeFalse();
            store.Remove("keep me").Should().BeFalse();
        }

        changed.Should().Be(0);
        new SavedSearchStore(File_).All.Select(x => x.Query).Should().Equal("keep me", "new one");
    }

    [Fact]
    public void Unpinning_That_Cannot_Be_Saved_Says_So()
    {
        var store = new SavedSearchStore(File_);
        store.Add("keep me").Should().BeTrue();
        var vm = new QuickSearchViewModel(null, store) { Query = "keep me" };
        vm.IsSaved.Should().BeTrue();

        using (new FileStream(File_, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            vm.ToggleSavedCommand.Execute(null);
        }

        vm.Status.Should().Contain("could not be removed");
        vm.IsSaved.Should().BeTrue("it is still pinned");
        store.Contains("keep me").Should().BeTrue();
    }
}
