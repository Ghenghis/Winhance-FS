using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Downloads tidy (plan Z9, D9): off until a one-day dry run is accepted; only new, finished downloads; undo.</summary>
public sealed class DownloadsTidyTests : IDisposable
{
    private static readonly DownloadsTidyTimings Timings = new(TimeSpan.Zero, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(10), TimeSpan.FromHours(24));

    private static readonly IReadOnlyDictionary<string, string> Table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["pdf"] = "documents",
        ["docx"] = "documents",
        ["jpg"] = "pictures",
        ["zip"] = "archives",
        ["exe"] = "apps",
        ["mp4"] = "video",
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-tidy-" + Guid.NewGuid().ToString("N"));
    private readonly string _downloads;
    private readonly string _stateFile;
    private readonly RecordingNotices _notices = new();
    private DateTime _now = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);

    public DownloadsTidyTests()
    {
        _downloads = Path.Combine(_root, "Downloads");
        _stateFile = Path.Combine(_root, "state", "downloads-tidy.json");
        Directory.CreateDirectory(_downloads);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    [Fact]
    public async Task Off_Moves_And_Notes_Nothing()
    {
        var tidy = New();
        Write("report.pdf");

        await Settle(tidy);

        tidy.State.Should().Be(DownloadsTidyState.Off, "off is the default");
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue();
        tidy.TrialReport.Should().BeEmpty();
        tidy.Moves.Should().BeEmpty();
        Directory.GetDirectories(_downloads).Should().BeEmpty();
    }

    [Fact]
    public async Task The_Dry_Run_Moves_Nothing_Lasts_A_Day_And_Says_Once_That_The_Report_Is_Ready()
    {
        var tidy = New();
        await tidy.StartTrialAsync();
        tidy.State.Should().Be(DownloadsTidyState.Trial);
        tidy.TrialEndsUtc.Should().Be(_now.AddHours(24));
        Write("report.pdf");

        await Settle(tidy);

        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue("the dry run moves nothing");
        Directory.GetDirectories(_downloads).Should().BeEmpty("not even a folder is made");
        tidy.Moves.Should().BeEmpty();
        tidy.TrialReport.Should().ContainSingle().Which.DestinationPath.Should().Be(Path.Combine(_downloads, "Documents", "report.pdf"));

        _now = _now.AddHours(23);
        await tidy.ScanOnceAsync();
        tidy.State.Should().Be(DownloadsTidyState.Trial, "the dry run lasts 24 hours");
        (await tidy.AcceptAsync()).Should().BeFalse("it cannot be accepted before the day is over");
        _notices.PostedNotices.Should().BeEmpty();

        _now = _now.AddHours(1);
        await tidy.ScanOnceAsync();
        tidy.State.Should().Be(DownloadsTidyState.TrialReady);
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue("nothing moves until the report is accepted");

        _now = _now.AddHours(5);
        Write("later.pdf");
        await Settle(tidy);
        tidy.TrialReport.Should().ContainSingle("the report is closed once the dry run is over");
        _notices.PostedNotices.Should().ContainSingle().Which.Kind.Should().Be(NoticeKind.DownloadsTidyTrialReady);
        _notices.PostedNotices[0].Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(10), "a background notice must not be dropped as 'watched on screen'");
    }

    [Fact]
    public async Task Accept_Sorts_The_Reported_Files_And_New_Downloads_From_Then_On()
    {
        var tidy = New();
        await tidy.StartTrialAsync();
        Write("report.pdf");
        await Settle(tidy);
        _now = _now.AddHours(25);

        (await tidy.AcceptAsync()).Should().BeTrue();

        tidy.State.Should().Be(DownloadsTidyState.On);
        File.Exists(Path.Combine(_downloads, "Documents", "report.pdf")).Should().BeTrue("the accepted report is carried out");
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeFalse();

        Write("photo.jpg");
        Write("setup.exe");
        await Settle(tidy);

        File.Exists(Path.Combine(_downloads, "Pictures", "photo.jpg")).Should().BeTrue();
        File.Exists(Path.Combine(_downloads, "Installers", "setup.exe")).Should().BeTrue();
        tidy.Moves.Should().HaveCount(3);
        tidy.Moves[^1].DestinationPath.Should().EndWith(Path.Combine("Documents", "report.pdf"), "the log is newest first");
    }

    [Fact]
    public async Task Files_That_Were_There_Before_And_Subfolders_Are_Never_Touched()
    {
        Write("old.pdf");
        Directory.CreateDirectory(Path.Combine(_downloads, "Project"));
        File.WriteAllText(Path.Combine(_downloads, "Project", "inner.pdf"), "x");
        var tidy = await TurnedOn();

        Write("new.pdf");
        await Settle(tidy);

        File.Exists(Path.Combine(_downloads, "old.pdf")).Should().BeTrue("it was there before the feature was turned on");
        File.Exists(Path.Combine(_downloads, "Project", "inner.pdf")).Should().BeTrue("subfolders are never touched");
        File.Exists(Path.Combine(_downloads, "Documents", "new.pdf")).Should().BeTrue();
        tidy.Moves.Should().ContainSingle();
    }

    [Fact]
    public async Task Only_Finished_Downloads_Are_Sorted()
    {
        var tidy = await TurnedOn();
        Write("a.zip.crdownload");
        Write("b.mp4.part");
        Write("c.tmp");
        Write("~$letter.docx");
        Write("d.zip");
        Write("d.zip.part"); // Firefox: the final name appears next to the part file before the download ends
        File.WriteAllBytes(Path.Combine(_downloads, "empty.pdf"), Array.Empty<byte>());
        Write("growing.pdf");
        Write("open.pdf");

        await tidy.ScanOnceAsync();
        _now = _now.AddSeconds(5);
        File.AppendAllText(Path.Combine(_downloads, "growing.pdf"), "more");
        await tidy.ScanOnceAsync();
        _now = _now.AddSeconds(6);
        using (new FileStream(Path.Combine(_downloads, "open.pdf"), FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            await tidy.ScanOnceAsync();
        }

        tidy.Moves.Should().BeEmpty("partial, temporary, empty, still-growing and open files all stay");
        Directory.GetFiles(_downloads).Should().HaveCount(9);

        _now = _now.AddSeconds(11);
        await tidy.ScanOnceAsync();

        tidy.Moves.Select(m => Path.GetFileName(m.SourcePath)).Should().BeEquivalentTo(new[] { "growing.pdf", "open.pdf" }, "once settled and closed they are sorted");
        File.Exists(Path.Combine(_downloads, "d.zip")).Should().BeTrue("its part file is still there");
    }

    [Fact]
    public async Task A_Name_Clash_Gets_A_Numbered_Name_Never_An_Overwrite()
    {
        var documents = Path.Combine(_downloads, "Documents");
        Directory.CreateDirectory(documents);
        File.WriteAllText(Path.Combine(documents, "report.pdf"), "first");
        File.WriteAllText(Path.Combine(documents, "report (1).pdf"), "second");
        var tidy = await TurnedOn();

        Write("report.pdf", "third");
        await Settle(tidy);

        File.ReadAllText(Path.Combine(documents, "report.pdf")).Should().Be("first");
        File.ReadAllText(Path.Combine(documents, "report (1).pdf")).Should().Be("second");
        File.ReadAllText(Path.Combine(documents, "report (2).pdf")).Should().Be("third");
        tidy.Moves.Should().ContainSingle().Which.DestinationPath.Should().Be(Path.Combine(documents, "report (2).pdf"));

        DownloadsTidyService.FreeName(documents, "new.pdf").Should().Be(Path.Combine(documents, "new.pdf"));
        DownloadsTidyService.FreeName(documents, "new.pdf", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.Combine(documents, "new.pdf") })
            .Should().Be(Path.Combine(documents, "new (1).pdf"), "the dry run reserves names it already gave");
    }

    [Fact]
    public async Task Undo_Puts_The_File_Back_And_It_Is_Not_Sorted_Again()
    {
        var tidy = await TurnedOn();
        Write("report.pdf", "content");
        await Settle(tidy);
        var move = tidy.Moves.Single();

        var result = await tidy.UndoAsync(move.Id);

        result.Ok.Should().BeTrue();
        result.Restored.Should().Be(1);
        File.ReadAllText(Path.Combine(_downloads, "report.pdf")).Should().Be("content", "undo restores the original path");
        File.Exists(move.DestinationPath).Should().BeFalse();
        tidy.Moves.Single().UndoneUtc.Should().NotBeNull();

        await Settle(tidy);
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue("a file put back by undo is left where it is");
        tidy.Moves.Should().ContainSingle();
    }

    [Fact]
    public async Task Undo_Never_Overwrites_And_Undo_All_Restores_Every_Move()
    {
        var tidy = await TurnedOn();
        Write("a.pdf", "a");
        Write("b.jpg", "b");
        Write("c.zip", "c");
        await Settle(tidy);
        tidy.Moves.Should().HaveCount(3);

        Write("a.pdf", "a new file with the same name");
        var all = await tidy.UndoAllAsync();

        all.Restored.Should().Be(2);
        all.Problems.Should().ContainSingle().Which.Should().Contain("a.pdf");
        File.ReadAllText(Path.Combine(_downloads, "a.pdf")).Should().Be("a new file with the same name", "undo never overwrites");
        File.ReadAllText(Path.Combine(_downloads, "Documents", "a.pdf")).Should().Be("a", "the moved file stays where it is");
        File.ReadAllText(Path.Combine(_downloads, "b.jpg")).Should().Be("b");
        File.ReadAllText(Path.Combine(_downloads, "c.zip")).Should().Be("c");
        tidy.Moves.Count(m => m.UndoneUtc == null).Should().Be(1);
    }

    [Fact]
    public async Task State_Report_And_Move_Log_Survive_A_Restart()
    {
        var tidy = New();
        await tidy.StartTrialAsync();
        Write("report.pdf");
        await Settle(tidy);

        var again = New();
        again.State.Should().Be(DownloadsTidyState.Trial);
        again.TrialEndsUtc.Should().Be(tidy.TrialEndsUtc);
        again.TrialReport.Should().ContainSingle();

        _now = _now.AddHours(25);
        (await again.AcceptAsync()).Should().BeTrue();
        again.Moves.Should().ContainSingle();

        var third = New();
        third.State.Should().Be(DownloadsTidyState.On);
        third.Moves.Should().ContainSingle();
        (await third.UndoAsync(third.Moves[0].Id)).Ok.Should().BeTrue("undo works after a restart");
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue();

        await third.TurnOffAsync();
        var fourth = New();
        fourth.State.Should().Be(DownloadsTidyState.Off);
        fourth.Moves.Should().ContainSingle("turning it off keeps the log");
    }

    [Fact]
    public async Task A_Different_Downloads_Folder_Turns_It_Off_Rather_Than_Sorting_Old_Files()
    {
        await TurnedOn();
        var elsewhere = Path.Combine(_root, "OtherDownloads");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "old.pdf"), "x");

        var moved = new DownloadsTidyService(elsewhere, _stateFile, () => Table, _notices, timings: Timings, clock: () => _now);
        await Settle(moved);

        moved.State.Should().Be(DownloadsTidyState.Off);
        File.Exists(Path.Combine(elsewhere, "old.pdf")).Should().BeTrue();
    }

    [Fact]
    public void Kind_Folders_Come_From_The_Engine_Table()
    {
        var table = new NexusIndexerService(null, Path.Combine(Path.GetTempPath(), "wfs-kinds-none", "x.bin")).GetKindTable();
        table.Should().NotBeEmpty("the tests load the engine");

        DownloadsTidyService.FolderOf("a.pdf", table).Should().Be("Documents");
        DownloadsTidyService.FolderOf("b.JPG", table).Should().Be("Pictures");
        DownloadsTidyService.FolderOf("c.mkv", table).Should().Be("Videos");
        DownloadsTidyService.FolderOf("d.mp3", table).Should().Be("Music");
        DownloadsTidyService.FolderOf("e.7z", table).Should().Be("Archives");
        DownloadsTidyService.FolderOf("setup.msi", table).Should().Be("Installers");
        DownloadsTidyService.FolderOf("win.iso", table).Should().Be("Disk images");
        DownloadsTidyService.FolderOf("notes.unknownext", table).Should().Be("Other");
        DownloadsTidyService.FolderOf("README", table).Should().Be("Other");
        DownloadsTidyService.FolderOf("Shortcut.lnk", table).Should().BeNull("shortcuts stay where they were put");
        DownloadsTidyService.FolderOf("site.url", table).Should().BeNull();

        DownloadsTidyService.IsPartialName("a.zip.crdownload").Should().BeTrue();
        DownloadsTidyService.IsPartialName("Unconfirmed 123.crdownload").Should().BeTrue();
        DownloadsTidyService.IsPartialName("x.PART").Should().BeTrue();
        DownloadsTidyService.IsPartialName("desktop.ini").Should().BeTrue();
        DownloadsTidyService.IsPartialName("report.pdf").Should().BeFalse();
    }

    [Fact]
    public async Task Without_The_Kind_Table_Nothing_Is_Sorted()
    {
        var tidy = new DownloadsTidyService(_downloads, _stateFile, () => new Dictionary<string, string>(), _notices, timings: Timings, clock: () => _now);
        await tidy.StartTrialAsync();
        _now = _now.AddHours(25);
        await tidy.ScanOnceAsync();
        await tidy.AcceptAsync();
        Write("report.pdf");

        await Settle(tidy);

        tidy.Moves.Should().BeEmpty("everything would land in Other");
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue();
    }

    [Fact]
    public async Task The_Page_Switch_Starts_The_Dry_Run_And_Accept_Waits_For_The_Day()
    {
        var tidy = New();
        var vm = new DownloadsTidyViewModel(tidy, a => a());
        vm.IsAvailable.Should().BeTrue();
        vm.IsOff.Should().BeTrue();

        vm.IsSwitchedOn = true;
        await WaitFor(() => tidy.State == DownloadsTidyState.Trial);
        await WaitFor(() => !vm.IsBusy);

        vm.IsTrial.Should().BeTrue();
        vm.IsExpanded.Should().BeTrue("the panel opens for the dry run");
        vm.AcceptCommand.CanExecute(null).Should().BeFalse("accept waits until the dry run is over");
        vm.CancelTrialCommand.CanExecute(null).Should().BeTrue();

        Write("report.pdf");
        await Settle(tidy);
        vm.Report.Should().ContainSingle().Which.Destination.Should().Be(Path.Combine("Documents", "report.pdf"));

        _now = _now.AddHours(25);
        await tidy.ScanOnceAsync();
        vm.IsTrialReady.Should().BeTrue();
        vm.AcceptCommand.CanExecute(null).Should().BeTrue();
        await vm.AcceptCommand.ExecuteAsync(null);
        vm.IsOn.Should().BeTrue();
        vm.Moves.Should().ContainSingle();

        await vm.UndoCommand.ExecuteAsync(vm.Moves[0]);
        vm.Moves[0].IsUndone.Should().BeTrue();
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue();

        vm.IsSwitchedOn = false;
        await WaitFor(() => tidy.State == DownloadsTidyState.Off);
    }

    [Fact]
    public async Task Accept_Leaves_A_Reported_File_That_Changed_Or_Is_Downloading_Again_To_The_Normal_Look()
    {
        var tidy = New();
        await tidy.StartTrialAsync();
        Write("report.pdf");
        Write("photo.jpg");
        Write("setup.exe");
        await Settle(tidy);
        tidy.TrialReport.Should().HaveCount(3);
        _now = _now.AddHours(25);

        File.WriteAllText(Path.Combine(_downloads, "report.pdf.part"), "x"); // downloading again
        File.WriteAllText(Path.Combine(_downloads, "photo.jpg"), "a different, longer photo");
        (await tidy.AcceptAsync()).Should().BeTrue();

        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue("a partial download is next to it");
        File.Exists(Path.Combine(_downloads, "photo.jpg")).Should().BeTrue("it changed after it was noted");
        File.Exists(Path.Combine(_downloads, "Installers", "setup.exe")).Should().BeTrue("an unchanged, finished file still moves");

        File.Delete(Path.Combine(_downloads, "report.pdf.part"));
        await Settle(tidy);
        File.Exists(Path.Combine(_downloads, "Documents", "report.pdf")).Should().BeTrue("the normal look sorts it once finished");
        File.Exists(Path.Combine(_downloads, "Pictures", "photo.jpg")).Should().BeTrue();
    }

    [Fact]
    public async Task Accept_Leaves_A_File_From_A_Report_Without_A_Write_Time_To_The_Normal_Look()
    {
        var tidy = New();
        await tidy.StartTrialAsync();
        Write("report.pdf");
        await Settle(tidy);
        tidy.TrialReport.Should().ContainSingle();
        _now = _now.AddHours(25);

        // A report saved without write times (as an older build did), then the file changes in place, same size.
        var text = File.ReadAllText(_stateFile);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"""LastWriteUtc""\s*:\s*""[^""]*""", @"""LastWriteUtc"": null");
        File.WriteAllText(_stateFile, text);
        var path = Path.Combine(_downloads, "report.pdf");
        var length = new FileInfo(path).Length;
        File.WriteAllText(path, new string('z', (int)length));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));

        var reloaded = New();
        (await reloaded.AcceptAsync()).Should().BeTrue();
        File.Exists(path).Should().BeTrue("without a recorded write time the change cannot be ruled out");
    }

    [Fact]
    public async Task Turning_Off_Says_When_Off_Could_Not_Be_Saved_And_Saves_It_Later()
    {
        var tidy = await TurnedOn();
        BlockSaves();
        try
        {
            var off = () => tidy.TurnOffAsync();
            await off.Should().ThrowAsync<IOException>();
            tidy.State.Should().Be(DownloadsTidyState.Off, "it stops now even when that cannot be saved");
            New().State.Should().Be(DownloadsTidyState.On, "on disk it is still on");
        }
        finally
        {
            AllowSaves();
        }

        await tidy.ScanOnceAsync();
        New().State.Should().Be(DownloadsTidyState.Off, "saved on the next look");
    }

    [Fact]
    public async Task An_Undo_Whose_Exclusion_Cannot_Be_Saved_Leaves_The_File_Where_It_Is()
    {
        var tidy = await TurnedOn();
        Write("report.pdf");
        await Settle(tidy);
        var move = tidy.Moves.Single();

        BlockSaves();
        DownloadsTidyUndoResult blocked;
        try
        {
            blocked = await tidy.UndoAsync(move.Id);
        }
        finally
        {
            AllowSaves();
        }

        blocked.Ok.Should().BeFalse();
        File.Exists(move.DestinationPath).Should().BeTrue("without its saved exclusion a restart would sort it again");
        tidy.Moves.Single().UndoneUtc.Should().BeNull();

        (await tidy.UndoAsync(move.Id)).Ok.Should().BeTrue();
        var restarted = New();
        await Settle(restarted);
        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue("the exclusion was saved with the undo");
    }

    [Fact]
    public async Task An_Undo_Cut_Short_Before_The_File_Moved_Back_Stays_Open_After_A_Restart()
    {
        var tidy = await TurnedOn();
        Write("report.pdf");
        await Settle(tidy);
        var move = tidy.Moves.Single();
        tidy.BeforeRestore = () => throw new InvalidOperationException("the app stopped here");

        var undo = () => tidy.UndoAsync(move.Id);
        await undo.Should().ThrowAsync<InvalidOperationException>();

        File.Exists(move.DestinationPath).Should().BeTrue("the file was not moved back");
        var restarted = New();
        restarted.Moves.Single().UndoneUtc.Should().BeNull("the undo did not happen, so it can still be done");
        (await restarted.UndoAsync(move.Id)).Restored.Should().Be(1);
        File.Exists(move.SourcePath).Should().BeTrue();
    }

    [Fact]
    public async Task An_Undo_That_Moved_The_File_Back_But_Was_Not_Saved_Is_Noted_At_The_Next_Start()
    {
        var tidy = await TurnedOn();
        Write("report.pdf");
        await Settle(tidy);
        var move = tidy.Moves.Single();
        tidy.BeforeRestore = BlockSaves; // the exclusion is saved; saving "undone" after the move fails
        try
        {
            (await tidy.UndoAsync(move.Id)).Ok.Should().BeTrue();
        }
        finally
        {
            AllowSaves();
        }

        var restarted = New();
        restarted.Moves.Single().UndoneUtc.Should().NotBeNull("the file is back where it was");
        await Settle(restarted);
        File.Exists(move.SourcePath).Should().BeTrue("it is left alone");
    }

    [Fact]
    public async Task A_Move_That_Fails_With_A_Full_Log_Keeps_The_Oldest_Undo_Record()
    {
        var moves = Enumerable.Range(0, DownloadsTidyService.MaxLogEntries).Select(i => new DownloadsTidyMove(
            "m" + i, Path.Combine(_downloads, $"old{i}.pdf"), Path.Combine(_downloads, "Documents", $"old{i}.pdf"), "Documents", 1, _now.AddDays(-1))).ToList();
        Directory.CreateDirectory(Path.GetDirectoryName(_stateFile)!);
        File.WriteAllText(_stateFile, JsonSerializer.Serialize(new { State = "On", Folder = _downloads, Moves = moves }));
        var tidy = New();
        tidy.State.Should().Be(DownloadsTidyState.On);
        Write("report.pdf");
        await tidy.ScanOnceAsync();
        _now = _now.AddSeconds(11);

        BlockSaves();
        try
        {
            await tidy.ScanOnceAsync(); // the move cannot be logged, so it is not made
        }
        finally
        {
            AllowSaves();
        }

        File.Exists(Path.Combine(_downloads, "report.pdf")).Should().BeTrue();
        tidy.Moves.Should().HaveCount(DownloadsTidyService.MaxLogEntries);
        tidy.Moves[^1].Id.Should().Be("m0", "the oldest record is only dropped for a move that happens");
    }

    [Fact]
    public async Task The_Page_Moves_Files_Off_The_UI_Thread()
    {
        SynchronizationContext? seen = null;
        var service = new Mock<IDownloadsTidyService>();
        service.Setup(s => s.State).Returns(DownloadsTidyState.TrialReady);
        service.Setup(s => s.TrialReport).Returns(Array.Empty<DownloadsTidyPlanned>());
        service.Setup(s => s.Moves).Returns(Array.Empty<DownloadsTidyMove>());
        service.Setup(s => s.AcceptAsync(It.IsAny<CancellationToken>())).Returns(() =>
        {
            seen = SynchronizationContext.Current;
            return Task.FromResult(true);
        });
        var vm = new DownloadsTidyViewModel(service.Object, a => a());
        var ui = new SynchronizationContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ui);
        try
        {
            await vm.AcceptCommand.ExecuteAsync(null);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }

        service.Verify(s => s.AcceptAsync(It.IsAny<CancellationToken>()), Times.Once);
        seen.Should().NotBeSameAs(ui, "the files are moved on a worker thread, not the page's");
    }

    /// <summary>The state file is read-only: saving fails (reading still works).</summary>
    private void BlockSaves() => File.SetAttributes(_stateFile, File.GetAttributes(_stateFile) | FileAttributes.ReadOnly);

    private void AllowSaves()
    {
        // Copies made meanwhile (.bak, the copy kept before this version first writes it) took the attribute along.
        foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(_stateFile)!))
        {
            File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
        }
    }

    private DownloadsTidyService New() =>
        new(_downloads, _stateFile, () => Table, _notices, timings: Timings, clock: () => _now);

    /// <summary>A service that is on: dry run started, a day passed, report accepted.</summary>
    private async Task<DownloadsTidyService> TurnedOn()
    {
        var tidy = New();
        await tidy.StartTrialAsync();
        _now = _now.AddHours(25);
        await tidy.ScanOnceAsync();
        (await tidy.AcceptAsync()).Should().BeTrue();
        return tidy;
    }

    /// <summary>Two looks, more than the settle time apart.</summary>
    private async Task Settle(DownloadsTidyService tidy)
    {
        await tidy.ScanOnceAsync();
        _now = _now.AddSeconds(11);
        await tidy.ScanOnceAsync();
    }

    private void Write(string name, string text = "data") => File.WriteAllText(Path.Combine(_downloads, name), text);

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue();
    }

    private sealed class RecordingNotices : INoticeService
    {
        public event EventHandler<Notice>? Posted;

        public List<Notice> PostedNotices { get; } = new();

        public IReadOnlyList<NoticeKind> Kinds { get; } = Enum.GetValues<NoticeKind>();

        public bool IsEnabled(NoticeKind kind) => true;

        public void SetEnabled(NoticeKind kind, bool enabled)
        {
        }

        public void Post(Notice notice)
        {
            PostedNotices.Add(notice);
            Posted?.Invoke(this, notice);
        }
    }
}
