using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>2.0.0: the "What changed" activity feed from live index updates.</summary>
[Collection("NexusEngine")]
public sealed class ActivityTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 15, 0, 0);

    [Fact]
    public void Engine_Replies_Are_Parsed()
    {
        var t = new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var json = $$"""
            {"ok":true,"live":true,"total":3,"oldest":{{t - 3600}},"events":[
              {"time":{{t}},"kind":"moved","path":"D:\\New\\a.txt","oldPath":"D:\\Old\\a.txt","isDir":false,"size":10,"hidden":false},
              {"time":{{t}},"kind":"created","path":"D:\\Photos","isDir":true,"size":0,"hidden":false}
            ]}
            """;
        var report = NexusIndexerService.ParseActivity(json);
        report.Total.Should().Be(3);
        report.Live.Should().BeTrue();
        report.Oldest.Should().Be(DateTimeOffset.FromUnixTimeSeconds(t - 3600).LocalDateTime);
        report.Events[0].Should().Be(new NexusActivity(DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, NexusActivityKind.Moved, "D:\\New\\a.txt", "D:\\Old\\a.txt", false, 10));
        report.Events[0].Name.Should().Be("a.txt");
        report.Events[1].IsFolder.Should().BeTrue();
        NexusIndexerService.ParseActivity("""{"ok":true,"live":false,"total":0,"oldest":0,"events":[]}""").Oldest.Should().BeNull();
        var bad = () => NexusIndexerService.ParseActivity("""{"ok":false,"error":"Bad request"}""");
        bad.Should().Throw<InvalidOperationException>().WithMessage("Bad request");
    }

    private static NexusLiveStatus Live(bool live) => new(
        true,
        new[] { new NexusLiveRoot("C:\\", live, live ? null : "the drive's change journal is off") },
        5,
        null,
        null,
        null);

    private static (ActivityViewModel Vm, Mock<INexusIndexerService> Index, List<NexusActivityQuery> Queries) ViewModel(NexusActivityReport report, bool live = true)
    {
        var queries = new List<NexusActivityQuery>();
        var index = new Mock<INexusIndexerService>();
        index.Setup(i => i.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>()))
            .Callback<NexusActivityQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(report);
        index.Setup(i => i.GetLiveStatus()).Returns(Live(live));
        var vm = new ActivityViewModel(index.Object) { Now = () => Now };
        return (vm, index, queries);
    }

    private static NexusActivity Change(NexusActivityKind kind, string path, string? old = null, int minutesAgo = 5) =>
        new(Now.AddMinutes(-minutesAgo), kind, path, old, false, 2048);

    [Fact]
    public async Task Periods_And_Kinds_Become_The_Query()
    {
        var (vm, _, queries) = ViewModel(NexusActivityReport.Empty);
        vm.Since().Should().Be(Now.Date, "Today is the default");
        vm.Period = "Last hour";
        vm.Since().Should().Be(Now.AddHours(-1));
        vm.Period = "Last 7 days";
        vm.Since().Should().Be(Now.Date.AddDays(-6));
        vm.KindFilter = "Renamed or moved";
        vm.Kinds().Should().Equal(NexusActivityKind.Renamed, NexusActivityKind.Moved);
        vm.KindFilter = "Everything";
        vm.Kinds().Should().BeNull();

        vm.FilterText = "  report ";
        vm.MyFilesOnly = false;
        await vm.RefreshAsync(force: true);
        var q = queries.Last();
        q.Text.Should().Be("report");
        q.MyFilesOnly.Should().BeFalse();
        q.Since.Should().Be(Now.Date.AddDays(-6));
    }

    [Fact]
    public async Task Changes_Are_Listed_Newest_First_With_What_Happened()
    {
        var events = new[]
        {
            Change(NexusActivityKind.Moved, @"C:\Users\Me\Documents\Taxes\2026.pdf", @"C:\Users\Me\Downloads\2026.pdf", 1),
            Change(NexusActivityKind.Renamed, @"C:\Users\Me\Documents\final.docx", @"C:\Users\Me\Documents\draft.docx", 2),
            Change(NexusActivityKind.Deleted, @"C:\Users\Me\Desktop\old.txt", minutesAgo: 60 * 20),
            Change(NexusActivityKind.Created, @"C:\Users\Me\Downloads\setup.exe", minutesAgo: 60 * 24 * 3),
        };
        var (vm, _, _) = ViewModel(new NexusActivityReport(events, 7, Now.AddDays(-5), true));
        await vm.RefreshAsync(force: true);

        vm.Items.Select(r => r.What).Should().Equal("Moved", "Renamed", "Deleted", "New");
        vm.Items[0].When.Should().Be("14:59");
        vm.Items[2].When.Should().Be("Yesterday 19:00");
        vm.Items[3].When.Should().Be("2026-11-27 15:00");
        vm.Items[0].Details.Should().Be(@"from C:\Users\Me\Downloads");
        vm.Items[1].Details.Should().Be("was draft.docx");
        vm.Items[0].FolderPath.Should().Be(@"C:\Users\Me\Documents\Taxes");
        vm.Summary.Should().Be("7 changes · 1 new, 2 renamed or moved, 1 deleted (newest 4 shown)");
        vm.StatusMessage.Should().StartWith(@"Watching C:\.").And.Contain("System and program files are hidden");
    }

    [Fact]
    public async Task An_Empty_Feed_Says_Why()
    {
        var (off, _, _) = ViewModel(NexusActivityReport.Empty, live: false);
        await off.RefreshAsync(force: true);
        off.StatusMessage.Should().Be("Live updates are off, so new changes are not recorded: the drive's change journal is off");

        var (quiet, _, _) = ViewModel(NexusActivityReport.Empty);
        quiet.KindFilter = "Deleted";
        await quiet.RefreshAsync(force: true);
        quiet.StatusMessage.Should().Be(@"Watching C:\. Nothing matching changed today (system and program files are hidden).");
        quiet.Summary.Should().BeEmpty();
    }

    [Fact]
    public async Task Rows_Open_Show_Copy_And_Browse_And_Deleted_Files_Cannot_Be_Opened()
    {
        var dir = Path.Combine(Path.GetTempPath(), "winhance-activity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "here.txt");
        File.WriteAllText(file, "x");
        try
        {
            var events = new[] { Change(NexusActivityKind.Created, file), Change(NexusActivityKind.Deleted, Path.Combine(dir, "gone.txt")) };
            var (vm, _, _) = ViewModel(new NexusActivityReport(events, 2, Now, true));
            var started = new List<string>();
            var shown = new List<string>();
            var browsed = new List<string>();
            string? copied = null;
            vm.StartShell = started.Add;
            vm.ShowInExplorer = shown.Add;
            vm.OpenInBrowser = browsed.Add;
            vm.SetClipboard = t => copied = t;
            await vm.RefreshAsync(force: true);

            vm.Selected = vm.Items[0];
            vm.OpenCommand.Execute(null);
            vm.ShowInFolderCommand.Execute(null);
            vm.OpenFolderInBrowserCommand.Execute(null);
            vm.CopyPathCommand.Execute(null);
            started.Should().Equal(file);
            shown.Should().Equal(file);
            browsed.Should().Equal(dir);
            copied.Should().Be(file);

            vm.Selected = vm.Items[1];
            vm.OpenCommand.CanExecute(null).Should().BeFalse("a deleted file cannot be opened");
            vm.ShowInFolderCommand.CanExecute(null).Should().BeFalse();
            vm.OpenFolderInBrowserCommand.CanExecute(null).Should().BeTrue("its folder still exists");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task An_Unchanged_Feed_Keeps_The_List_And_Selection()
    {
        var events = new[] { Change(NexusActivityKind.Created, @"C:\a.txt"), Change(NexusActivityKind.Created, @"C:\b.txt") };
        var (vm, _, _) = ViewModel(new NexusActivityReport(events, 2, Now, true));
        await vm.RefreshAsync(force: true);
        var first = vm.Items[1];
        vm.Selected = first;
        await vm.RefreshAsync();
        vm.Items[1].Should().BeSameAs(first, "an automatic refresh with nothing new does not rebuild the list");
        vm.Selected.Should().BeSameAs(first);
    }

    [Fact]
    public async Task The_Activity_Tab_Turns_Automatic_Refresh_On_Only_While_Shown()
    {
        var fm = new FileManagerViewModel();
        fm.ActivityViewModel.Should().NotBeNull();
        fm.ActivityViewModel!.IsActive.Should().BeFalse();
        fm.SelectActivityTabCommand.Execute(null);
        fm.CurrentView.Should().BeSameAs(fm.ActivityViewModel);
        fm.IsActivityTabSelected.Should().BeTrue();
        fm.ActivityViewModel.IsActive.Should().BeTrue();
        fm.SelectBrowserTabCommand.Execute(null);
        fm.ActivityViewModel.IsActive.Should().BeFalse();

        // leaving the File Manager with Activity selected stops it; coming back resumes it
        fm.SelectActivityTabCommand.Execute(null);
        fm.SetOnScreen(false);
        fm.ActivityViewModel.IsActive.Should().BeFalse();
        fm.SelectActivityTabCommand.Execute(null);
        fm.ActivityViewModel.IsActive.Should().BeFalse("the File Manager is not on screen");
        fm.SetOnScreen(true);
        fm.ActivityViewModel.IsActive.Should().BeTrue();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_Change_Further_Down_The_List_Refreshes_It()
    {
        var events = Enumerable.Range(0, 25).Select(i => Change(NexusActivityKind.Created, $@"C:\f{i}.txt", minutesAgo: i)).ToArray();
        var (vm, index, _) = ViewModel(new NexusActivityReport(events, 25, Now, true));
        await vm.RefreshAsync(force: true);
        var grown = events.Select((e, i) => i == 21 ? e with { Size = 99_999 } : e).ToArray();
        index.Setup(i => i.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusActivityReport(grown, 25, Now, true));
        await vm.RefreshAsync();
        vm.Items[21].Event.Size.Should().Be(99_999, "row 22 changed size, same time and total");
    }

    [Fact]
    public async Task A_Filter_Changed_During_A_Refresh_Is_Applied_When_It_Ends()
    {
        var all = new NexusActivityReport(new[] { Change(NexusActivityKind.Created, @"C:\new.txt") }, 1, Now, true);
        var deleted = new NexusActivityReport(new[] { Change(NexusActivityKind.Deleted, @"C:\gone.txt") }, 1, Now, true);
        var (vm, index, queries) = ViewModel(all);
        var slow = new TaskCompletionSource<NexusActivityReport>();
        index.Setup(i => i.GetActivityAsync(It.Is<NexusActivityQuery>(q => q.Kinds == null), It.IsAny<CancellationToken>()))
            .Callback<NexusActivityQuery, CancellationToken>((q, _) => queries.Add(q))
            .Returns(slow.Task);
        index.Setup(i => i.GetActivityAsync(It.Is<NexusActivityQuery>(q => q.Kinds != null), It.IsAny<CancellationToken>()))
            .Callback<NexusActivityQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(deleted);

        var running = vm.RefreshAsync(force: true);
        vm.KindFilter = "Deleted"; // arrives while the first refresh is still reading
        slow.SetResult(all);
        await running;

        queries.Should().HaveCount(2);
        queries[1].Kinds.Should().Equal(NexusActivityKind.Deleted);
        vm.Items.Select(r => r.Event.Path).Should().Equal(@"C:\gone.txt");
    }

    /// <summary>
    /// Indexes the system drive, turns live updates on and checks that a create, rename, move and delete show up in
    /// the feed. Needs Administrator rights and takes a while: set WINHANCE_REAL_DRIVE_TESTS=1 to run it.
    /// </summary>
    [Fact]
    public async Task Real_Drive_Changes_Show_Up_In_The_Feed()
    {
        if (Environment.GetEnvironmentVariable("WINHANCE_REAL_DRIVE_TESTS") != "1"
            || !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "winhance-activity-real-" + Guid.NewGuid().ToString("N"));
        var service = new NexusIndexerService(null, Path.Combine(root, "index", "search-index.bin"));
        Directory.CreateDirectory(Path.Combine(root, "a"));
        Directory.CreateDirectory(Path.Combine(root, "b"));
        try
        {
            await service.BuildIndexAsync(new[] { Path.GetPathRoot(root)! });
            (await service.StartLiveUpdatesAsync()).Roots.Should().Contain(r => r.Live);
            var tag = Guid.NewGuid().ToString("N")[..8];
            var first = Path.Combine(root, "a", $"feed-{tag}.txt");
            File.WriteAllText(first, "hello");
            await Task.Delay(1500);
            var renamed = Path.Combine(root, "a", $"feed-{tag}-renamed.txt");
            File.Move(first, renamed);
            await Task.Delay(1500);
            var moved = Path.Combine(root, "b", $"feed-{tag}-renamed.txt");
            File.Move(renamed, moved);
            await Task.Delay(1500);
            File.Delete(moved);

            NexusActivityReport report = NexusActivityReport.Empty;
            for (var n = 0; n < 40; n++)
            {
                await Task.Delay(500);
                report = await service.GetActivityAsync(new NexusActivityQuery { Text = tag, MyFilesOnly = false });
                if (report.Events.Any(e => e.Kind == NexusActivityKind.Deleted))
                {
                    break;
                }
            }

            report.Events.Reverse().Select(e => (e.Kind, e.Path, e.OldPath)).Should().Equal(
                (NexusActivityKind.Created, first, (string?)null),
                (NexusActivityKind.Renamed, renamed, first),
                (NexusActivityKind.Moved, moved, renamed),
                (NexusActivityKind.Deleted, moved, (string?)null));
            report.Events.Last().Size.Should().Be(5, "the size is read after the create");
            report.Live.Should().BeTrue();
        }
        finally
        {
            service.StopLiveUpdates();
            File.Exists(Path.Combine(root, "index", "search-index.activity.jsonl")).Should().BeTrue("the feed is saved next to the index");
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_New_Day_Relabels_The_Times()
    {
        var events = new[] { Change(NexusActivityKind.Created, @"C:\a.txt") };
        var (vm, _, _) = ViewModel(new NexusActivityReport(events, 1, Now, true));
        await vm.RefreshAsync(force: true);
        vm.Items[0].When.Should().Be("14:55");
        vm.Now = () => Now.AddDays(1);
        await vm.RefreshAsync();
        vm.Items[0].When.Should().Be("Yesterday 14:55");
    }

    [Fact]
    public async Task Changes_Are_Grouped_By_Day()
    {
        var events = new[]
        {
            Change(NexusActivityKind.Created, @"C:\Users\Me\a.txt", minutesAgo: 1),
            Change(NexusActivityKind.Created, @"C:\Users\Me\b.txt", minutesAgo: 60 * 20),
            Change(NexusActivityKind.Created, @"C:\Users\Me\c.txt", minutesAgo: 60 * 24 * 3),
        };
        var (vm, _, _) = ViewModel(new NexusActivityReport(events, 3, null, true));
        await vm.RefreshAsync(force: true);
        vm.Items.Select(r => r.Day).Should().Equal("Today", "Yesterday", Now.AddDays(-3).ToString("dddd d MMMM yyyy"));
    }

    [Fact]
    public async Task A_Drive_Or_Folder_Narrows_The_Query_And_Live_Drives_Become_Choices()
    {
        var (vm, _, queries) = ViewModel(NexusActivityReport.Empty);
        await vm.RefreshAsync(force: true);
        queries.Last().Under.Should().BeEmpty("all drives by default");
        vm.PlaceChoices.Should().Equal(ActivityViewModel.AllPlaces, @"C:\");

        vm.Place = @"C:\";
        await vm.RefreshAsync(force: true);
        queries.Last().Under.Should().Be(@"C:\");

        // "What changed here" from the File Browser: that folder, every kind, at least a week.
        vm.KindFilter = "Deleted";
        vm.FilterText = "x";
        vm.ShowFolder(@"C:\Users\Me\Projects");
        await vm.RefreshAsync(force: true);
        var q = queries.Last();
        q.Under.Should().Be(@"C:\Users\Me\Projects");
        vm.StatusMessage.Should().EndWith(@" Showing C:\Users\Me\Projects only.");
        q.Kinds.Should().BeNull();
        q.Text.Should().BeEmpty();
        vm.Period.Should().Be("Last 7 days");
        vm.ShowFolder(@"C:\Users\Me\Music");
        vm.PlaceChoices.Should().Equal(ActivityViewModel.AllPlaces, @"C:\", @"C:\Users\Me\Music");
    }

    [Fact]
    public async Task The_Shown_Changes_Save_As_Csv()
    {
        var events = new[]
        {
            Change(NexusActivityKind.Renamed, @"C:\Users\Me\final, v2.docx", @"C:\Users\Me\draft.docx", 1),
            Change(NexusActivityKind.Deleted, @"C:\Users\Me\old.txt", minutesAgo: 2),
        };
        var (vm, _, _) = ViewModel(new NexusActivityReport(events, 2, null, true));
        await vm.RefreshAsync(force: true);
        var file = Path.Combine(Path.GetTempPath(), $"wfs-activity-{Guid.NewGuid():N}.csv");
        string? suggested = null;
        vm.PickSaveFile = name =>
        {
            suggested = name;
            return file;
        };
        try
        {
            vm.SaveCsvCommand.Execute(null);
            suggested.Should().Be("activity-2026-11-30.csv");
            var lines = File.ReadAllLines(file);
            lines[0].Should().Be("time,change,path,old_path,folder,bytes");
            lines[1].Should().Be(@"2026-11-30 14:59:00,renamed,""C:\Users\Me\final, v2.docx"",C:\Users\Me\draft.docx,no,2048");
            lines.Should().HaveCount(3);
            vm.StatusMessage.Should().StartWith("Saved 2 changes to ");

            vm.PickSaveFile = _ => null; // cancelled: nothing written, nothing said
            vm.StatusMessage = "x";
            vm.SaveCsvCommand.Execute(null);
            vm.StatusMessage.Should().Be("x");
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void What_Changed_Here_Opens_Activity_On_The_Folder()
    {
        var browser = new DualPaneBrowserViewModel { LeftPanePath = @"C:\Users\Me", IsLeftPaneActive = true };
        string? shown = null;
        browser.ShowChanges = f => shown = f;
        browser.ShowChangesHereCommand.Execute(new FileItemViewModel { Name = "Projects", FullPath = @"C:\Users\Me\Projects", IsDirectory = true });
        shown.Should().Be(@"C:\Users\Me\Projects");
        browser.ShowChangesHereCommand.Execute(new FileItemViewModel { Name = "a.txt", FullPath = @"C:\Users\Me\Docs\a.txt" });
        shown.Should().Be(@"C:\Users\Me\Docs", "a file: its folder");
        browser.ShowChangesHereCommand.Execute(null);
        shown.Should().Be(@"C:\Users\Me", "nothing selected: the active pane's folder");
    }
}
