using System;
using System.IO;
using System.Linq;
using FluentAssertions;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.Tests.FileManager;

/// <summary>Plan A8: the Help panel lists every tab and shortcut; the welcome panel shows once.</summary>
public class HelpGuideTests
{
    private static readonly string[] Separators = { "  or  ", "  /  " };

    [Fact]
    public void Every_Shortcut_The_Palette_Shows_Is_In_Help()
    {
        var inHelp = FileManagerViewModel.ShortcutGuide
            .SelectMany(s => s.Term.Split(Separators, StringSplitOptions.TrimEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var shown = new FileManagerViewModel().PaletteCommands()
            .Where(c => c.Shortcut.Length > 0)
            .Select(c => c.Shortcut)
            .Distinct()
            .ToList();

        shown.Should().NotBeEmpty();
        shown.Should().OnlyContain(s => inHelp.Contains(s), "every shortcut the palette advertises must be listed in Help");
        inHelp.Should().Contain(new[] { "Ctrl+K", "F2", "F3", "Ctrl+Z", "Esc" });
        FileManagerViewModel.ShortcutGuide.Select(s => s.Term).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Every_Tab_Is_Explained_In_The_Order_Of_The_Tab_Bar()
    {
        var tabs = new FileManagerViewModel().PaletteCommands()
            .Where(c => c.Group == "Go to" && c.Title != "Search Inside Files")
            .Select(c => c.Title)
            .ToList();

        FileManagerViewModel.TabGuide.Select(t => t.Term).Should().BeEquivalentTo(tabs);
        FileManagerViewModel.TabGuide.Select(t => t.Term).Should().Equal(
            "File Browser", "Search", "Activity", "Batch Rename", "Smart Organizer", "Space Recovery", "Projects", "Environment",
            "Duplicates", "Forensics");
        FileManagerViewModel.TabGuide.Should().OnlyContain(t => t.Meaning.Length > 30);
    }

    [Fact]
    public void Getting_Started_Explains_Both_Indexes_And_Administrator_Rights()
    {
        var terms = FileManagerViewModel.GettingStarted.Select(t => t.Term).ToList();

        terms.Should().Contain(new[] { "File-name index", "Search-inside-files index", "Administrator rights" });
    }

    [Fact]
    public void Help_Opens_In_Place_And_Closes_Again()
    {
        var vm = new FileManagerViewModel();
        var changed = 0;
        vm.PropertyChanged += (_, e) => changed += e.PropertyName == nameof(FileManagerViewModel.IsGuideOpen) ? 1 : 0;

        vm.ShowHelpCommand.Execute(null);
        vm.IsHelpOpen.Should().BeTrue();
        vm.IsGuideOpen.Should().BeTrue();
        vm.NameIndexState.Should().NotBeEmpty();

        vm.ShowHelpCommand.Execute(null); // the button again closes it
        vm.IsGuideOpen.Should().BeFalse();

        vm.ShowHelpCommand.Execute(null);
        vm.CloseHelpCommand.Execute(null);
        vm.IsGuideOpen.Should().BeFalse();
        changed.Should().Be(4);

        vm.PaletteCommands().Single(c => c.Title == "Help: Tabs and Keyboard Shortcuts").Run();
        vm.IsHelpOpen.Should().BeTrue();
    }

    [Fact]
    public void Build_Buttons_Go_To_The_Search_Tab_In_The_Right_Mode()
    {
        var vm = new FileManagerViewModel();
        vm.ShowHelpCommand.Execute(null);

        vm.StartIndexCommand.Execute("content");
        vm.IsGuideOpen.Should().BeFalse();
        vm.IsSearchTabSelected.Should().BeTrue();
        vm.FastSearchViewModel!.IsContentMode.Should().BeTrue();

        vm.StartIndexCommand.Execute("names");
        vm.FastSearchViewModel.IsContentMode.Should().BeFalse();
    }

    [Fact]
    public void The_Welcome_Is_Shown_The_First_Time_Only()
    {
        var folder = Path.Combine(Path.GetTempPath(), "winhance-welcome-" + Guid.NewGuid().ToString("N"));
        var before = FileManagerViewModel.WelcomeMarkerFile;
        FileManagerViewModel.WelcomeMarkerFile = Path.Combine(folder, "welcome-shown");
        try
        {
            FileManagerViewModel Make() => new() { OffersWelcome = true };

            new FileManagerViewModel().ShowWelcomeOnce(); // the designer and tests never show it
            File.Exists(FileManagerViewModel.WelcomeMarkerFile).Should().BeFalse();

            var first = Make();
            first.SetOnScreen(true);
            first.IsWelcomeOpen.Should().BeTrue();
            first.IsHelpOpen.Should().BeFalse();
            File.Exists(FileManagerViewModel.WelcomeMarkerFile).Should().BeTrue();

            first.CloseHelpCommand.Execute(null);
            first.SetOnScreen(false);
            first.SetOnScreen(true);
            first.IsWelcomeOpen.Should().BeFalse("it is shown once per start at most");

            var next = Make();
            next.SetOnScreen(true);
            next.IsWelcomeOpen.Should().BeFalse("it is shown once per user");
        }
        finally
        {
            FileManagerViewModel.WelcomeMarkerFile = before;
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
