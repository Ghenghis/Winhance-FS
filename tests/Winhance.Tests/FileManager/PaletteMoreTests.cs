using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Plan C8: recent folders, every tab's main action, other pages, inside-files search and folder answers in the palette.</summary>
public sealed class PaletteMoreTests
{
    [Fact]
    public void Every_Tab_Main_Action_And_The_Other_Pages_Are_In_The_Palette()
    {
        var vm = new FileManagerViewModel();
        var commands = vm.PaletteCommands();
        var titles = commands.Select(c => c.Title).ToList();
        titles.Should().Contain(new[]
        {
            "Find Duplicate Files", "Check Environment Variables and PATH", "Build the Search Index", "Organize a Folder (Analyze)",
            "Save Activity as CSV", "Drive Atlas: What Kinds of File Use the Space", "Space Map", "Cleanup Suggestions",
            "Analyze a Drive", "What Changed in This Folder", "Memory Cleaner", "Winhance Settings",
        });
        commands.Select(c => c.Id).Should().OnlyHaveUniqueItems();

        var opened = new List<string>();
        vm.OpenPage = opened.Add;
        commands.Single(c => c.Title == "Memory Cleaner").Run();
        commands.Single(c => c.Title == "Winhance Settings").Run();
        opened.Should().Equal("MemoryCleaner", "WinhanceSettings");

        commands.Single(c => c.Title == "Space Map").Run();
        vm.IsSpaceRecoveryTabSelected.Should().BeTrue();
        vm.SpaceRecoveryViewModel!.ShowSpaceMap.Should().BeTrue();
    }

    [Fact]
    public void Folders_Opened_In_The_File_Browser_Become_Recent_Folders()
    {
        var vm = new FileManagerViewModel();
        vm.BrowserViewModel!.LeftPanePath = @"C:\Projects\Alpha";
        vm.BrowserViewModel.RightPanePath = @"D:\Photos";
        vm.BrowserViewModel.LeftPanePath = @"C:\Projects\Alpha\"; // the same folder again moves to the top, once
        vm.RecentFolders.Take(2).Should().Equal(@"C:\Projects\Alpha\", @"D:\Photos");
        vm.RecentFolders.Count(f => f.StartsWith(@"C:\Projects\Alpha", StringComparison.Ordinal)).Should().Be(1);

        var recent = vm.PaletteCommands().Where(c => c.Group == "Recent").ToList();
        recent.Select(c => c.Title).Should().Contain(new[] { "Alpha", "Photos" });
        recent.First(c => c.Title == "Photos").Detail.Should().Be(@"D:\Photos");

        for (var i = 0; i < 20; i++)
        {
            vm.NoteRecentFolder($@"C:\f{i}");
        }

        vm.RecentFolders.Should().HaveCount(FileManagerViewModel.MaxRecentFolders);
        vm.RecentFolders[0].Should().Be(@"C:\f19");
    }

    [Fact]
    public async Task Typed_Words_Search_Inside_Files_And_A_Typed_Folder_Answers_Its_Size()
    {
        var vm = new FileManagerViewModel();
        vm.FastSearchViewModel!.Content = new ContentSearchViewModel(null);
        var words = vm.MorePaletteCommandsForText("invoice 2026").ToList();
        words.Should().ContainSingle().Which.Title.Should().Be("Search inside files for \"invoice 2026\"");
        words[0].Run();
        vm.IsSearchTabSelected.Should().BeTrue();
        vm.FastSearchViewModel.IsContentMode.Should().BeTrue();
        vm.FastSearchViewModel.Content.Query.Should().Be("invoice 2026");

        var dir = Path.Combine(Path.GetTempPath(), "wfs-palette-size-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        File.WriteAllBytes(Path.Combine(dir, "a.bin"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(dir, "sub", "b.bin"), new byte[24]);
        try
        {
            var answers = vm.MorePaletteCommandsForText(dir).ToList();
            answers.Select(c => c.Title).Should().Equal($"Size of {dir}", $"What changed in {dir}");
            await vm.ReportFolderSizeAsync(dir);
            vm.StatusMessage.Should().Be($"{dir} holds {FileItemViewModel.FormatBytes(1024)} in 2 files.");
            vm.MorePaletteCommandsForText(Path.Combine(dir, "missing")).Should().BeEmpty();
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_Palette_Lists_Extra_Typed_Commands_After_The_Matches()
    {
        var palette = new CommandPaletteViewModel(
            () => new[] { new PaletteCommand("Go to", "Search", () => { }) },
            forText: null)
        {
            MoreForText = t => new[] { new PaletteCommand("Search", $"Search inside files for \"{t}\"", () => { }) },
        };
        palette.Open();
        palette.Query = "search";
        palette.Results.Select(r => r.Title).Should().Equal("Search", "Search inside files for \"search\"");
    }
}
