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

/// <summary>Z8 Deleted-file safety net: files deleted in the last days, listed by themselves.</summary>
public sealed class DeletedFileWatchTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Local);
    private static readonly DateTime Since = Now.AddDays(-7);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-deleted-watch-" + Guid.NewGuid().ToString("N"));

    public DeletedFileWatchTests() => Directory.CreateDirectory(_dir);

    private string StateFile => Path.Combine(_dir, "recently-deleted.json");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private static DeletedFile File(string path, DateTime? deleted = null, DateTime? modified = null, long record = 40, DeletedFileVerdict verdict = DeletedFileVerdict.Recoverable) =>
        new(record, Path.GetFileName(path), path, true, false, 100, modified ?? Now.AddDays(-30), verdict, null, 0, 1) { Seq = 3, Deleted = deleted };

    private static RecentlyDeletedFile Found(string path, DateTime? deleted = null, DateTime? modified = null, long record = 40, string drive = "D:\\") =>
        new(drive, File(path, deleted, modified, record));

    private static NexusActivity Removed(string path, DateTime time) => new(time, NexusActivityKind.Deleted, path, null, false, 0);

    private DeletedFileWatchService Watch(IDeletedFileService service, DateTime? now = null, INexusIndexerService? activity = null) =>
        new(service, activity, null, StateFile, clock: () => now ?? Now, onBattery: () => false, idle: () => TimeSpan.FromHours(1));

    private static Mock<IDeletedFileService> Service(params (string Drive, DeletedFileScan Scan)[] scans)
    {
        var service = new Mock<IDeletedFileService>();
        service.Setup(s => s.ScannableDrives()).Returns(scans.Select(s => s.Drive).ToArray());
        foreach (var (drive, scan) in scans)
        {
            service.Setup(s => s.ScanAsync(drive, It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>())).ReturnsAsync(scan);
        }

        return service;
    }

    private static DeletedFileScan Scan(string drive, params DeletedFile[] files) => new(drive, files, files.Length, false, 9000);

    [Fact]
    public void Files_The_Journal_Did_Not_Date_Take_Their_Time_From_The_Activity_Log_By_Path()
    {
        var found = new[]
        {
            Found(@"D:\Docs\journal.docx", deleted: Now.AddHours(-1), record: 1),
            Found(@"D:\Docs\report.docx", record: 2, modified: Now.AddDays(-3)),
            Found(@"D:\Docs\rewritten.txt", record: 3, modified: Now.AddDays(-1)),
            Found(@"D:\Docs\old.txt", record: 4),
            Found(@"D:\Docs\unknown.txt", record: 5, modified: Now.AddDays(-20)),
            Found(@"D:\Docs\unknown-newer.txt", record: 6, modified: Now.AddDays(-10)),
        };
        var activity = new[]
        {
            Removed(@"d:\docs\REPORT.docx", Now.AddDays(-2)), // any case
            Removed(@"D:\Docs\report.docx", Now.AddDays(-5)), // an earlier deletion of the same path: the latest counts
            Removed(@"D:\Docs\rewritten.txt", Now.AddDays(-2)), // before its last change: another, earlier file of that name
            Removed(@"D:\Docs\old.txt", Now.AddDays(-9)), // deleted before the window: dropped
            new NexusActivity(Now.AddHours(-2), NexusActivityKind.Created, @"D:\Docs\unknown.txt", null, false, 1),
        };

        var list = DeletedFileWatchService.Combine(found, activity, Since);

        list.Select(f => (f.File.Name, f.File.Deleted)).Should().Equal(
            ("journal.docx", Now.AddHours(-1)),
            ("report.docx", Now.AddDays(-2)),
            ("rewritten.txt", (DateTime?)null), // still unknown, listed after the dated ones
            ("unknown-newer.txt", null), // undated: newest change first
            ("unknown.txt", null));
    }

    [Fact]
    public void Only_The_Last_Seven_Days_Are_Listed_And_Old_Entries_Age_Out()
    {
        var list = new RecentlyDeletedList(Now.AddDays(-1), new[]
        {
            Found(@"D:\a.txt", deleted: Now.AddDays(-6.9), record: 1),
            Found(@"D:\b.txt", deleted: Now.AddDays(-7.1), record: 2),
            Found(@"D:\c.txt", record: 3),
        });

        DeletedFileWatchService.InWindow(list, Now).Files.Select(f => f.File.Name).Should().Equal("a.txt", "c.txt");
        DeletedFileWatchService.InWindow(list, Now.AddDays(1)).Files.Select(f => f.File.Name).Should().Equal(new[] { "c.txt" }, "a.txt is now older than 7 days");
        DeletedFileWatchService.InWindow(list, Now.AddDays(6.5)).Files.Should().BeEmpty("a time-unknown file is kept only while the check that found it is recent");
    }

    [Fact]
    public async Task A_Check_Asks_For_The_Last_Seven_Days_In_The_Background_And_Saves_The_Result()
    {
        var service = Service(("C:\\", Scan("C:\\", File(@"C:\Users\Me\notes.txt", deleted: Now.AddHours(-3)))), ("D:\\", Scan("D:\\", File(@"D:\photo.jpg", deleted: Now.AddHours(-1)))));
        var watch = Watch(service.Object);
        var changed = 0;
        watch.Changed += (_, _) => changed++;

        (await watch.RefreshAsync(CancellationToken.None)).Should().Be(DeletedFileWatchService.RefreshOutcome.Done);

        service.Verify(s => s.ScanAsync("C:\\", It.Is<DeletedFileScanOptions>(o => o.Background && o.MyFilesOnly && o.DeletedSince == Since && o.IncludeOverwritten), null, It.IsAny<CancellationToken>()));
        watch.Current.Checked.Should().Be(Now);
        watch.Current.Files.Select(f => (f.Drive, f.File.Name)).Should().Equal(("D:\\", "photo.jpg"), ("C:\\", "notes.txt"));
        changed.Should().Be(1);
        System.IO.File.Exists(StateFile).Should().BeTrue();

        // The next start shows the list at once, before any check.
        var later = Watch(new Mock<IDeletedFileService>().Object, Now.AddHours(1));
        later.Current.Checked.Should().Be(Now);
        later.Current.Files.Select(f => f.File.Name).Should().Equal("photo.jpg", "notes.txt");
        later.Current.Files[0].File.Should().Be(watch.Current.Files[0].File, "every field survives the save");
    }

    [Fact]
    public async Task The_Off_Switch_Is_Saved()
    {
        var watch = Watch(Service().Object);
        watch.AutoCheck.Should().BeTrue("on by default");
        watch.AutoCheck = false;
        await watch.RefreshAsync(CancellationToken.None); // saves too; waits for the switch's own save

        Watch(Service().Object).AutoCheck.Should().BeFalse();
    }

    [Fact]
    public async Task A_Drive_That_Cannot_Be_Read_Keeps_What_The_Last_Check_Found_On_It()
    {
        var service = Service(("C:\\", Scan("C:\\", File(@"C:\a.txt", deleted: Now.AddHours(-3), record: 1))), ("D:\\", Scan("D:\\", File(@"D:\b.txt", deleted: Now.AddHours(-2), record: 2))));
        var watch = Watch(service.Object);
        await watch.RefreshAsync(CancellationToken.None);

        service.Setup(s => s.ScanAsync("D:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileScan("D:\\", Array.Empty<DeletedFile>(), 0, false, 0, "the drive is not ready"));
        service.Setup(s => s.ScanAsync("C:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Scan("C:\\"));
        await watch.RefreshAsync(CancellationToken.None);

        watch.Current.Files.Select(f => f.File.Name).Should().Equal(new[] { "b.txt" }, "C: was read again and has nothing; D: keeps its file");
        watch.Current.Problems.Should().Equal("D:\\ the drive is not ready");
    }

    [Fact]
    public async Task A_Check_Gives_Way_To_The_Users_Own_Scan_And_Keeps_The_Previous_List()
    {
        var service = Service(("C:\\", Scan("C:\\", File(@"C:\a.txt", deleted: Now.AddHours(-3)))));
        var watch = Watch(service.Object);
        await watch.RefreshAsync(CancellationToken.None);
        var saved = System.IO.File.ReadAllText(StateFile);

        service.Setup(s => s.ScanAsync("C:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileScan("C:\\", Array.Empty<DeletedFile>(), 0, false, 0, DeletedFileService.BusyMessage) { Busy = true });
        (await watch.RefreshAsync(CancellationToken.None)).Should().Be(DeletedFileWatchService.RefreshOutcome.Yielded);

        watch.Current.Files.Select(f => f.File.Name).Should().Equal("a.txt");
        System.IO.File.ReadAllText(StateFile).Should().Be(saved, "nothing is saved after giving way");
    }

    [Fact]
    public void A_Check_Is_Due_Every_Few_Hours_While_Idle_Never_On_Battery_Or_Soon_After_Giving_Way()
    {
        var t = DeletedFileWatchTimings.Default;
        var idle = TimeSpan.FromMinutes(5);
        var busy = TimeSpan.FromSeconds(10);
        DeletedFileWatchService.Due(Now, null, null, false, false, busy, t).Should().BeTrue("never checked: the list is wanted");
        DeletedFileWatchService.Due(Now, Now.AddHours(-1), null, false, false, idle, t).Should().BeFalse("checked an hour ago");
        DeletedFileWatchService.Due(Now, Now.AddHours(-5), null, false, false, idle, t).Should().BeTrue("4 hours passed and the PC is idle");
        DeletedFileWatchService.Due(Now, Now.AddHours(-5), null, false, false, busy, t).Should().BeFalse("the PC is in use");
        DeletedFileWatchService.Due(Now, Now.AddHours(-13), null, false, false, busy, t).Should().BeTrue("over 12 hours old: checked even while in use");
        DeletedFileWatchService.Due(Now, Now.AddHours(-13), null, true, false, idle, t).Should().BeFalse("on battery");
        DeletedFileWatchService.Due(Now, Now.AddHours(-13), null, false, true, idle, t).Should().BeFalse("background work is paused");
        DeletedFileWatchService.Due(Now, Now.AddHours(-13), Now.AddMinutes(-5), false, false, idle, t).Should().BeFalse("gave way 5 minutes ago");
        DeletedFileWatchService.Due(Now, Now.AddHours(-13), Now.AddMinutes(-16), false, false, idle, t).Should().BeTrue();
        DeletedFileWatchService.Due(Now, Now.AddDays(1), null, false, false, busy, t).Should().BeTrue("the clock was set back");
    }

    [Fact]
    public async Task A_Damaged_List_Is_Set_Aside_And_The_Last_Good_Copy_Used()
    {
        System.IO.File.WriteAllText(StateFile, "{\"AutoCheck\":true,\"Files\":[{\"Drive\":");
        var watch = Watch(Service().Object);
        watch.Current.Should().Be(RecentlyDeletedList.Empty);
        watch.AutoCheck.Should().BeTrue();
        System.IO.File.Exists(StateFile + ".damaged").Should().BeTrue();

        // Two good saves leave a .bak; then the file is damaged and the backup comes back.
        var service = Service(("C:\\", Scan("C:\\", File(@"C:\a.txt", deleted: Now.AddHours(-3)))));
        var good = Watch(service.Object);
        await good.RefreshAsync(CancellationToken.None);
        await good.RefreshAsync(CancellationToken.None);
        System.IO.File.WriteAllText(StateFile, "\0\0\0");

        Watch(Service().Object).Current.Files.Select(f => f.File.Name).Should().Equal("a.txt");
    }

    [Fact]
    public void A_List_Holding_A_File_Without_A_Path_Counts_As_Damaged() =>
        DeletedFileWatchService.Parse("{\"AutoCheck\":true,\"Files\":[{\"Drive\":\"C:\\\\\",\"File\":null}]}").Should().BeNull();

    [Fact]
    public void The_Engine_Reply_Carries_Deletion_Times_And_How_Far_The_Journal_Reaches()
    {
        const string json = """
            {"ok":true,"root":"D:\\","total":2,"truncated":false,"recordsScanned":5000,"bytesPerCluster":4096,"journalFrom":1765000000,"files":[
              {"record":40,"seq":7,"name":"a.txt","path":"D:\\a.txt","folderKnown":true,"folderDeleted":false,"size":10,
               "modified":1700000000,"deleted":1765300000,"verdict":"recoverable","reusedClusters":0,"totalClusters":1},
              {"record":41,"seq":2,"name":"b.txt","path":"D:\\b.txt","folderKnown":true,"folderDeleted":false,"size":10,
               "modified":1700000000,"verdict":"partial","reusedClusters":1,"totalClusters":2}
            ]}
            """;
        var scan = DeletedFileService.ParseScan("D:\\", json);
        scan.Files[0].Deleted.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1765300000).LocalDateTime);
        scan.Files[1].Deleted.Should().BeNull();
        scan.JournalFrom.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1765000000).LocalDateTime);
    }

    [Fact]
    public async Task The_Gate_Refuses_A_Background_Check_While_The_User_Holds_It()
    {
        var gate = new DeletedFileGate();
        using (await gate.EnterAsync())
        {
            gate.TryEnterBackground().Should().BeNull();
        }

        using var lease = gate.TryEnterBackground();
        lease.Should().NotBeNull("free again");
    }

    [Fact]
    public async Task A_User_Operation_Stops_A_Running_Background_Check_And_Takes_Over()
    {
        var gate = new DeletedFileGate();
        var lease = gate.TryEnterBackground()!;
        lease.Yield.IsCancellationRequested.Should().BeFalse();

        var user = gate.EnterAsync();
        lease.Yield.IsCancellationRequested.Should().BeTrue("the background check is told to stop");
        user.IsCompleted.Should().BeFalse("the user waits until it has stopped");
        gate.TryEnterBackground().Should().BeNull("no other background check slips in meanwhile");

        lease.Dispose();
        using var held = await user.WaitAsync(TimeSpan.FromSeconds(5));
        gate.TryEnterBackground().Should().BeNull("the user's operation holds the gate now");
    }

    [Fact]
    public async Task A_Background_Scan_Never_Waits_For_The_Users_Scan_And_Reads_Nothing()
    {
        using (await DeletedFileService.Gate.EnterAsync())
        {
            var scan = await new DeletedFileService().ScanAsync("C:\\", new DeletedFileScanOptions { Background = true, DeletedSince = Since }).WaitAsync(TimeSpan.FromSeconds(5));
            scan.Busy.Should().BeTrue();
            scan.Success.Should().BeFalse();
            scan.RecordsScanned.Should().Be(0);
        }
    }

    private sealed class FakeWatch(RecentlyDeletedList list) : IDeletedFileWatch
    {
        public bool AutoCheck { get; set; } = true;

        public RecentlyDeletedList Current { get; set; } = list;

        public event EventHandler? Changed;

        public void Raise() => Changed?.Invoke(this, EventArgs.Empty);
    }

    [Fact]
    public void The_Deleted_Files_View_Shows_The_Recent_List_Newest_First_With_Its_Check_Time()
    {
        var watch = new FakeWatch(new RecentlyDeletedList(Now, new[]
        {
            Found(@"D:\new.txt", deleted: Now.AddHours(-1), record: 1),
            Found(@"C:\old.txt", record: 2, drive: "C:\\"),
        }));
        var vm = new ForensicsViewModel(null, new Mock<IDeletedFileService>().Object, watch);

        vm.HasDeletedWatch.Should().BeTrue();
        vm.ShowRecentlyDeleted.Should().BeTrue();
        vm.RecentDeletedItems.Select(r => (r.Name, r.Drive, r.DeletedText, r.StatusText)).Should().Equal(
            ("new.txt", "D:\\", Now.AddHours(-1).ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture), "Recoverable"),
            ("old.txt", "C:\\", "Time unknown", "Recoverable"));
        vm.RecentChecked.Should().NotBeEmpty();
        vm.IsRecentNeverChecked.Should().BeFalse();

        vm.ShowRecentlyDeleted = false;
        watch.AutoCheck.Should().BeFalse("the switch turns the automatic check off");

        // A refresh keeps the user's ticks.
        vm.RecentDeletedItems[0].IsSelected = true;
        watch.Current = watch.Current with { Checked = Now.AddHours(1) };
        watch.Raise();
        vm.RecentDeletedItems[0].IsSelected.Should().BeTrue();
    }

    [Fact]
    public async Task A_Recently_Deleted_File_Is_Recovered_From_Its_Own_Drive()
    {
        var file = File(@"E:\Stick\photo.jpg", deleted: Now.AddHours(-1));
        var watch = new FakeWatch(new RecentlyDeletedList(Now, new[] { new RecentlyDeletedFile("E:\\", file) }));
        var service = new Mock<IDeletedFileService>();
        service.Setup(s => s.IsOnDrive("E:\\Rescue", "E:\\")).Returns(true);
        service.Setup(s => s.RecoverAsync("E:\\", file, "D:\\Rescue", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "D:\\Rescue\\photo.jpg", 100, DeletedFileVerdict.Recoverable, 0, 0, null));
        var vm = new ForensicsViewModel(null, service.Object, watch);
        vm.RecentDeletedItems[0].IsSelected = true;

        vm.ChooseRecoveryFolder = () => "E:\\Rescue";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Contain("another drive").And.Contain("E:\\");

        vm.ChooseRecoveryFolder = () => "D:\\Rescue";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.RecoverAsync("E:\\", file, "D:\\Rescue", It.IsAny<CancellationToken>()), Times.Once);
        vm.RecentDeletedItems[0].RecoveredTo.Should().Be("D:\\Rescue\\photo.jpg");
    }
}
