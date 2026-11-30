using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>2.0.0: the command palette (Ctrl+K).</summary>
public sealed class CommandPaletteTests
{
    private static PaletteCommand Cmd(string title, string? keywords = null, Action? run = null, string group = "File Browser") =>
        new(group, title, run ?? (() => { }), keywords: keywords);

    private static readonly IReadOnlyList<PaletteCommand> Sample = new[]
    {
        Cmd("New Folder", "create make directory"),
        Cmd("New Tab"),
        Cmd("Rename", "name"),
        Cmd("Delete", "remove trash recycle"),
        Cmd("Recycle Bin", "trash restore", group: "Forensics"),
        Cmd("Sort by Name", "order"),
        Cmd("Open Terminal Here", "powershell console"),
    };

    private static List<string> Titles(string query, IReadOnlyList<string>? recent = null) =>
        CommandPaletteViewModel.Find(query, Sample, recent ?? Array.Empty<string>()).Select(c => c.Title).ToList();

    [Theory]
    [InlineData("new f", "New Folder")] // start of words
    [InlineData("nf", "New Folder")] // initials
    [InlineData("folder", "New Folder")] // a later word
    [InlineData("trash", "Delete")] // another word for it
    [InlineData("rnm", "Rename")] // letters in order
    [InlineData("powershell", "Open Terminal Here")]
    [InlineData("TERM", "Open Terminal Here")] // case does not matter
    public void The_Best_Match_Comes_First(string query, string expected) =>
        Titles(query).First().Should().Be(expected);

    [Fact]
    public void Every_Typed_Word_Must_Fit()
    {
        Titles("new f").Should().Equal("New Folder");
        Titles("zzqx").Should().BeEmpty();
        CommandPaletteViewModel.Score("new zz", "New Folder").Should().BeNull();
    }

    [Fact]
    public void Better_Kinds_Of_Match_Score_Higher()
    {
        var start = CommandPaletteViewModel.Score("ren", "Rename")!.Value;
        var word = CommandPaletteViewModel.Score("fol", "New Folder")!.Value;
        var initials = CommandPaletteViewModel.Score("nf", "New Folder")!.Value;
        var inside = CommandPaletteViewModel.Score("ame", "Rename")!.Value;
        var keyword = CommandPaletteViewModel.Score("trash", "Delete", "remove trash")!.Value;
        var inOrder = CommandPaletteViewModel.Score("rnm", "Rename")!.Value;
        new[] { start, word, initials, inside, keyword, inOrder }.Should().BeInDescendingOrder();
    }

    [Fact]
    public void Recently_Used_Actions_Come_First()
    {
        Titles("").Should().Equal(Sample.Select(c => c.Title)); // the usual order
        var recent = new[] { "File Browser/Sort by Name", "File Browser/Rename" };
        Titles("", recent).Take(3).Should().Equal("Sort by Name", "Rename", "New Folder");

        // Equal matches: the one used recently wins.
        Titles("new").Should().Equal("New Tab", "New Folder"); // shorter title first
        Titles("new", new[] { "File Browser/New Folder" }).Should().Equal("New Folder", "New Tab");
    }

    [Fact]
    public void Typing_Filters_Arrows_Move_And_Enter_Runs_The_Highlighted_Action()
    {
        var ran = new List<string>();
        var commands = Sample.Select(c => Cmd(c.Title, c.Keywords, () => ran.Add(c.Title), c.Group)).ToList();
        var palette = new CommandPaletteViewModel(() => commands);

        palette.Open();
        palette.IsOpen.Should().BeTrue();
        palette.Results.Should().HaveCount(commands.Count);
        palette.Hint.Should().Contain("7 actions");

        palette.Query = "new";
        palette.Results.Select(c => c.Title).Should().Equal("New Tab", "New Folder");
        palette.Selected!.Title.Should().Be("New Tab");
        palette.Move(1);
        palette.Selected!.Title.Should().Be("New Folder");
        palette.Move(1);
        palette.Selected!.Title.Should().Be("New Tab"); // wraps
        palette.Move(-1);

        palette.RunSelected();
        ran.Should().Equal("New Folder");
        palette.IsOpen.Should().BeFalse();
        palette.Query.Should().BeEmpty();
        palette.Recent.Should().Equal("File Browser/New Folder");

        palette.Open();
        palette.Results.First().Title.Should().Be("New Folder");
        palette.Query = "qqqq";
        palette.Results.Should().BeEmpty();
        palette.Hint.Should().Contain("Nothing matches");
        palette.RunSelected(); // nothing to run
        ran.Should().HaveCount(1);
    }

    [Fact]
    public void A_Failing_Action_Is_Reported()
    {
        string? reported = null;
        var palette = new CommandPaletteViewModel(() => new[] { Cmd("Boom", run: () => throw new InvalidOperationException("no disk")) })
        {
            Report = m => reported = m,
        };
        palette.Open();
        palette.RunSelected();
        reported.Should().Be("Boom failed: no disk");
    }

    [Fact]
    public void An_Action_For_The_Typed_Text_Is_Pinned_Above_Or_Added_Below()
    {
        var palette = new CommandPaletteViewModel(() => Sample, text => text.StartsWith("C:", StringComparison.Ordinal)
            ? new PaletteCommand("Path", $"Open {text}", () => { }) { Pinned = true }
            : new PaletteCommand("Search", $"Search all files for \"{text}\"", () => { }));
        palette.Open();
        palette.Query = "name";
        palette.Results.Select(c => c.Title).Take(2).Should().Equal("Sort by Name", "Rename"); // word start beats inside
        palette.Results.Last().Title.Should().Be("Search all files for \"name\"");
        palette.Query = @"C:\Users";
        palette.Results.First().Title.Should().Be(@"Open C:\Users");
        palette.Selected!.Title.Should().Be(@"Open C:\Users");
        palette.Hint.Should().Contain("No action matches");
    }

    [Fact]
    public void Recently_Used_Actions_Are_Kept_Across_Restarts()
    {
        var dir = Path.Combine(Path.GetTempPath(), "wfs-palette-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "command-palette.json");
        try
        {
            var palette = new CommandPaletteViewModel(() => Sample, recentFile: file);
            palette.Execute(Sample[2]);
            palette.Execute(Sample[5]);
            File.Exists(file).Should().BeTrue();

            new CommandPaletteViewModel(() => Sample, recentFile: file).Recent
                .Should().Equal("File Browser/Sort by Name", "File Browser/Rename");

            File.WriteAllText(file, "{not json");
            new CommandPaletteViewModel(() => Sample, recentFile: file).Recent.Should().BeEmpty();

            foreach (var notAnObject in new[] { "[]", "null", "42", "\"recent\"" })
            {
                File.WriteAllText(file, notAnObject);
                new CommandPaletteViewModel(() => Sample, recentFile: file).Recent.Should().BeEmpty(notAnObject);
            }
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void The_File_Manager_Offers_Every_Tab_Forensics_Section_And_Browser_Action()
    {
        var vm = new FileManagerViewModel();
        var commands = vm.PaletteCommands();
        var titles = commands.Select(c => c.Title).ToList();

        titles.Should().Contain(new[]
        {
            "File Browser", "Search", "Activity", "Batch Rename", "Smart Organizer", "Space Recovery", "Environment",
            "Duplicates", "Forensics", "Find Deleted Files", "Recycle Bin", "New Folder", "Rename", "Delete",
            "Copy Path", "Open Terminal Here", "View as Details", "Sort by Size", "Reopen Closed Tab",
        });
        commands.Select(c => c.Id).Should().OnlyHaveUniqueItems();
        commands.Where(c => c.Group == "File Browser").Should().HaveCountGreaterThan(40);

        // A toggle says what it will do now.
        vm.BrowserViewModel!.ShowHiddenFiles = false;
        vm.PaletteCommands().Select(c => c.Title).Should().Contain("Show Hidden Files");
        vm.BrowserViewModel.ShowHiddenFiles = true;
        vm.PaletteCommands().Select(c => c.Title).Should().Contain("Hide Hidden Files");
    }

    [Fact]
    public void Running_A_Palette_Action_Switches_To_Its_Tab()
    {
        var vm = new FileManagerViewModel();
        var commands = vm.PaletteCommands();

        commands.Single(c => c.Group == "Go to" && c.Title == "Activity").Run();
        vm.IsActivityTabSelected.Should().BeTrue();
        vm.CurrentView.Should().BeSameAs(vm.ActivityViewModel);
        vm.ActivityViewModel!.IsActive = false; // stop its refresh timer

        commands.Single(c => c.Title == "Find Deleted Files").Run();
        vm.IsForensicsTabSelected.Should().BeTrue();
        vm.ForensicsViewModel!.IsDeletedSection.Should().BeTrue();
        vm.ForensicsViewModel.IsStreamsSection.Should().BeFalse();

        var hidden = vm.BrowserViewModel!.ShowHiddenFiles;
        commands.Single(c => c.Title.EndsWith("Hidden Files", StringComparison.Ordinal)).Run();
        vm.IsBrowserTabSelected.Should().BeTrue();
        vm.BrowserViewModel.ShowHiddenFiles.Should().Be(!hidden);
    }

    [Fact]
    public void Typed_Paths_Open_In_The_File_Browser_And_Other_Text_Searches()
    {
        var vm = new FileManagerViewModel();
        var dir = Path.Combine(Path.GetTempPath(), "wfs-palette-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "report.txt");
        File.WriteAllText(file, "x");
        try
        {
            var folder = vm.PaletteCommandForText(dir)!;
            folder.Pinned.Should().BeTrue();
            folder.Title.Should().Be($"Open {dir}");

            var quoted = vm.PaletteCommandForText($"\"{file}\"")!;
            quoted.Title.Should().Be("Show report.txt in its folder");
            quoted.Detail.Should().Be(file);

            vm.PaletteCommandForText("%TEMP%")!.Title.Should().StartWith("Open ");
            vm.PaletteCommandForText(Path.Combine(dir, "missing")).Should().BeNull();

            // a network path is offered without asking the network on the UI thread; it is checked when chosen
            var unc = vm.PaletteCommandForText(@"\\wfs-no-such-server-" + Guid.NewGuid().ToString("N")[..8] + @"\share")!;
            unc.Pinned.Should().BeTrue();
            unc.Title.Should().StartWith(@"Open \\wfs-no-such-server-");
            unc.Detail.Should().Be("Network location");

            var search = vm.PaletteCommandForText("invoice 2026")!;
            search.Pinned.Should().BeFalse();
            search.Title.Should().Be("Search all files for \"invoice 2026\"");
            vm.PaletteCommandForText("x").Should().BeNull();
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void The_Browser_Palette_Request_Opens_The_Palette()
    {
        var vm = new FileManagerViewModel();
        vm.BrowserViewModel!.ShowCommandPaletteCommand.Execute(null);
        vm.CommandPalette.IsOpen.Should().BeTrue();
        vm.CommandPalette.Results.Should().NotBeEmpty();
    }
}
