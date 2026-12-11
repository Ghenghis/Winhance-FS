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

/// <summary>2.0.0: deleted files still in a drive's file table, recovered to another drive.</summary>
public sealed class DeletedFilesTests
{
    private static readonly string SystemDrive = Path.GetPathRoot(Path.GetTempPath())!;

    /// <summary>
    /// The native tests read the drive holding TEMP, which must be NTFS (the only file system the engine reads).
    /// On another file system (exFAT, ReFS) they have nothing to test and pass without asserting.
    /// </summary>
    private static bool TempIsOnNtfs()
    {
        try
        {
            return string.Equals(new DriveInfo(SystemDrive).DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (IOException)
        {
            return false;
        }
    }

    [Theory]
    [InlineData("c:", "C:\\")]
    [InlineData("D:\\", "D:\\")]
    [InlineData(" e:/ ", "E:\\")]
    [InlineData("C:\\Users", null)]
    [InlineData("CC", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Drives_Are_Normalized_Or_Refused(string? input, string? expected) =>
        DeletedFileService.NormalizeDrive(input).Should().Be(expected);

    [Fact]
    public void Engine_Replies_Are_Parsed_With_Honest_Verdicts()
    {
        const string json = """
            {"ok":true,"root":"D:\\","total":3,"truncated":true,"recordsScanned":5000,"bytesPerCluster":4096,"files":[
              {"record":40,"seq":7,"name":"a.txt","path":"D:\\Docs\\a.txt","folderKnown":true,"folderDeleted":false,"size":10,
               "modified":1700000000,"verdict":"recoverable","reusedClusters":0,"totalClusters":1},
              {"record":41,"name":"b.bin","path":"D:\\<unknown folder>\\b.bin","folderKnown":false,"folderDeleted":false,"size":9000,
               "modified":-9223372036854775808,"verdict":"erased","reason":"the drive erased the freed space (TRIM)","reusedClusters":0,"totalClusters":3}
            ]}
            """;
        var scan = DeletedFileService.ParseScan("D:\\", json);
        scan.Success.Should().BeTrue();
        scan.Total.Should().Be(3);
        scan.Truncated.Should().BeTrue();
        scan.RecordsScanned.Should().Be(5000);
        scan.Files.Should().HaveCount(2);
        scan.Files[0].Verdict.Should().Be(DeletedFileVerdict.Recoverable);
        scan.Files[0].CanRecover.Should().BeTrue();
        scan.Files[0].Seq.Should().Be(7, "recovery checks the record still holds this file");
        scan.Files[1].Seq.Should().BeNull("an older engine does not send it");
        scan.Files[0].Modified.Should().Be(DateTimeOffset.FromUnixTimeSeconds(1700000000).LocalDateTime);
        scan.Files[1].Verdict.Should().Be(DeletedFileVerdict.Erased);
        scan.Files[1].CanRecover.Should().BeFalse("nothing is left of an erased file");
        scan.Files[1].Modified.Should().BeNull("an unknown time is not shown as year 1");
        scan.Files[1].Reason.Should().Contain("TRIM");

        DeletedFileService.ParseScan("D:\\", """{"ok":false,"error":"reading the drive table needs Administrator rights"}""")
            .Error.Should().Contain("Administrator");
        var act = () => DeletedFileService.ParseScan("D:\\", """{"ok":false,"cancelled":true,"error":"Cancelled"}""");
        act.Should().Throw<OperationCanceledException>();

        var file = scan.Files[0];
        var ok = DeletedFileService.ParseRecovery(file, """{"ok":true,"path":"E:\\r\\a.txt","bytes":10,"verdict":"partial","reusedClusters":0,"blankClusters":1}""");
        ok.Should().Be(new DeletedFileRecovery(true, "E:\\r\\a.txt", 10, DeletedFileVerdict.Partial, 0, 1, null));
        ok.DriveLocked.Should().BeFalse("an engine that does not say is treated as a drive in use");
        DeletedFileService.ParseRecovery(file, """{"ok":true,"path":"E:\\r\\a.txt","bytes":10,"verdict":"recoverable","reusedClusters":0,"blankClusters":0,"driveLocked":true}""")
            .DriveLocked.Should().BeTrue();
        DeletedFileService.ParseRecovery(file, """{"ok":false,"error":"record was reused"}""").Error.Should().Be("record was reused");
    }

    [Fact]
    public async Task The_Engine_Refuses_Bad_Drives_And_The_Same_Drive()
    {
        if (!TempIsOnNtfs())
        {
            return; // prerequisite: TEMP on an NTFS drive
        }

        var service = new DeletedFileService();
        service.ScannableDrives().Should().Contain(SystemDrive);
        service.IsOnDrive(Path.GetTempPath(), SystemDrive).Should().BeTrue();
        service.IsOnDrive(Path.GetTempPath(), SystemDrive.ToLowerInvariant().TrimEnd('\\')).Should().BeTrue();

        (await service.ScanAsync("C:\\Users", new DeletedFileScanOptions())).Error.Should().Contain("drive such as");

        var file = new DeletedFile(1_000_000, "x.txt", SystemDrive + "x.txt", true, false, 5, null, DeletedFileVerdict.Recoverable, null, 0, 1);
        var dir = Path.Combine(Path.GetTempPath(), "winhance-undelete-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var same = await service.RecoverAsync(SystemDrive, file, dir);
            same.Success.Should().BeFalse();
            same.Error.Should().Contain("another drive");
            Directory.EnumerateFileSystemEntries(dir).Should().BeEmpty("nothing is written when recovery is refused");

            var erased = await service.RecoverAsync(SystemDrive, file with { Verdict = DeletedFileVerdict.Erased, Reason = "erased (TRIM)" }, dir);
            erased.Error.Should().Contain("TRIM", "files that cannot come back are not attempted");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task A_Real_Drive_Scan_Reads_The_Whole_File_Table_Or_Says_Why_Not()
    {
        if (!TempIsOnNtfs())
        {
            return; // prerequisite: TEMP on an NTFS drive
        }

        var scan = await new DeletedFileService().ScanAsync(
            SystemDrive,
            new DeletedFileScanOptions { Query = "no-file-is-called-" + Guid.NewGuid().ToString("N"), Limit = 5 });
        if (scan.Success)
        {
            scan.RecordsScanned.Should().BeGreaterThan(1000);
            scan.Files.Should().BeEmpty();
        }
        else
        {
            scan.Error.Should().Contain("Administrator", "the only expected failure is running without elevation");
        }
    }

    private static DeletedFile Deleted(string name, DeletedFileVerdict verdict, string? reason = null) =>
        new(name.Length, name, "D:\\Old\\" + name, true, false, 100, DateTime.Now, verdict, reason, 0, 1);

    private static (ForensicsViewModel Vm, Mock<IDeletedFileService> Service) ViewModel(params DeletedFile[] files)
    {
        var service = new Mock<IDeletedFileService>();
        service.Setup(s => s.ScannableDrives()).Returns(new[] { "D:\\" });
        service.Setup(s => s.ScanAsync("D:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileScan("D:\\", files, files.Length, false, 9000));
        var vm = new ForensicsViewModel(null, service.Object);
        return (vm, service);
    }

    [Fact]
    public async Task Opening_The_Section_Lists_Drives_And_A_Scan_Shows_What_Can_Come_Back()
    {
        var (vm, service) = ViewModel(
            Deleted("kept.docx", DeletedFileVerdict.Recoverable),
            Deleted("ssd.jpg", DeletedFileVerdict.Erased, "the drive erased the freed space (TRIM)"),
            Deleted("half.mp4", DeletedFileVerdict.Partial));
        vm.IsDeletedSection = true;
        vm.DeletedDrives.Should().Equal("D:\\");
        vm.SelectedDeletedDrive.Should().Be("D:\\");

        vm.DeletedQuery = "  old ";
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.ScanAsync("D:\\", It.Is<DeletedFileScanOptions>(o => o.Query == "old"), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()));
        vm.DeletedItems.Select(r => r.VerdictText).Should().Equal("Recoverable", "Erased by the drive", "Partly recoverable");
        vm.DeletedItems[1].Detail.Should().Contain("TRIM");
        vm.Summary.Should().Be("3 deleted files · 1 recoverable");
        vm.StatusMessage.Should().Contain("1 recoverable, 1 partly. 1 erased by the drive.");
        vm.DeletedNote.Should().Be(ForensicsViewModel.DeletedIntro);
    }

    [Fact]
    public async Task Recovery_Refuses_The_Same_Drive_And_Skips_Files_That_Cannot_Come_Back()
    {
        var kept = Deleted("kept.docx", DeletedFileVerdict.Recoverable);
        var erased = Deleted("ssd.jpg", DeletedFileVerdict.Erased, "erased (TRIM)");
        var (vm, service) = ViewModel(kept, erased);
        vm.IsDeletedSection = true;
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems.ToList().ForEach(r => r.IsSelected = true);

        service.Setup(s => s.IsOnDrive("D:\\Rescue", "D:\\")).Returns(true);
        vm.ChooseRecoveryFolder = () => "D:\\Rescue";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Contain("another drive");
        service.Verify(s => s.RecoverAsync(It.IsAny<string>(), It.IsAny<DeletedFile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        service.Setup(s => s.RecoverAsync("D:\\", kept, "E:\\Rescue", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "E:\\Rescue\\kept.docx", 100, DeletedFileVerdict.Recoverable, 0, 0, null) { DriveLocked = true });
        vm.ChooseRecoveryFolder = () => "E:\\Rescue";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.RecoverAsync("D:\\", erased, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        vm.StatusMessage.Should().Be("Recovered 1 of 2 file(s) to E:\\Rescue; the drive was locked during the copy, so nothing else changed it; 1 could not be recovered.");
        vm.DeletedItems[0].RecoveredTo.Should().Be("E:\\Rescue\\kept.docx");
        vm.OpenRecoveryFolderCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public async Task Only_Unrecoverable_Files_Ticked_Explains_Why_Without_Asking_For_A_Folder()
    {
        var (vm, _) = ViewModel(Deleted("ssd.jpg", DeletedFileVerdict.Erased, "the drive erased the freed space (TRIM)"));
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems[0].IsSelected = true;
        var asked = false;
        vm.ChooseRecoveryFolder = () =>
        {
            asked = true;
            return null;
        };
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        asked.Should().BeFalse();
        vm.StatusMessage.Should().Contain("TRIM");
    }

    [Fact]
    public async Task A_Damaged_Copy_Is_Reported()
    {
        var half = Deleted("half.mp4", DeletedFileVerdict.Partial);
        var (vm, service) = ViewModel(half);
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.SelectedDeletedItem = vm.DeletedItems[0];
        service.Setup(s => s.RecoverAsync("D:\\", half, "E:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "E:\\R\\half.mp4", 100, DeletedFileVerdict.Partial, 1, 0, null));
        vm.ChooseRecoveryFolder = () => "E:\\R";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        vm.StatusMessage.Should().Be("Recovered 1 of 1 file(s) to E:\\R; 1 may be damaged (parts were reused or erased); 1 copied while the drive was in use: check them, as space freed during the copy could hold other data.");
    }

    [Fact]
    public async Task Results_Belong_To_The_Scanned_Drive_And_Are_Dropped_When_The_Drive_Changes()
    {
        var kept = Deleted("kept.docx", DeletedFileVerdict.Recoverable);
        var (vm, service) = ViewModel(kept);
        service.Setup(s => s.ScannableDrives()).Returns(new[] { "D:\\", "E:\\" });
        vm.IsDeletedSection = true;
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems.Should().ContainSingle();

        vm.SelectedDeletedDrive = "E:\\";
        vm.DeletedItems.Should().BeEmpty("rows from D: must not be recovered from E:");
        vm.Summary.Should().BeEmpty();

        // a scan that finishes after the picker moved is not shown for the new drive
        var pending = new TaskCompletionSource<DeletedFileScan>();
        service.Setup(s => s.ScanAsync("E:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var scan = vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.SelectedDeletedDrive = "D:\\";
        pending.SetResult(new DeletedFileScan("E:\\", new[] { kept }, 1, false, 9000));
        await scan;
        vm.DeletedItems.Should().BeEmpty();
        vm.StatusMessage.Should().Contain("drive was changed");

        // recovery reads from the drive that produced the rows
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems[0].IsSelected = true;
        service.Setup(s => s.RecoverAsync("D:\\", kept, "F:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "F:\\R\\kept.docx", 100, DeletedFileVerdict.Recoverable, 0, 0, null));
        vm.ChooseRecoveryFolder = () => "F:\\R";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.RecoverAsync("D:\\", kept, "F:\\R", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Recovered_Rows_Are_Marked_Unticked_And_The_Folder_Is_Kept_Even_When_Cancelled()
    {
        var a = Deleted("a.docx", DeletedFileVerdict.Recoverable);
        var b = Deleted("bb.docx", DeletedFileVerdict.Recoverable);
        var (vm, service) = ViewModel(a, b);
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems.ToList().ForEach(r => r.IsSelected = true);
        service.Setup(s => s.RecoverAsync("D:\\", a, "E:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                vm.CancelCommand.Execute(null); // the user cancels while the first file is being saved
                return new DeletedFileRecovery(true, "E:\\R\\a.docx", 100, DeletedFileVerdict.Recoverable, 0, 0, null);
            });
        vm.ChooseRecoveryFolder = () => "E:\\R";
        var noticed = new List<Winhance.Core.Features.Common.Interfaces.Notice>();
        vm.Notify = noticed.Add;
        await vm.RecoverDeletedCommand.ExecuteAsync(null);

        vm.StatusMessage.Should().Be("Cancelled after recovering 1 file(s)");
        noticed.Should().ContainSingle("what was recovered before the cancel is counted by the weekly report")
            .Which.Should().Match<Winhance.Core.Features.Common.Interfaces.Notice>(n => n.Items == 1 && n.Bytes == 100);
        vm.LastRecoveryFolder.Should().Be("E:\\R");
        vm.OpenRecoveryFolderCommand.CanExecute(null).Should().BeTrue();
        vm.DeletedItems[0].StatusText.Should().Be("Recovered");
        vm.DeletedItems[0].Detail.Should().Contain("E:\\R\\a.docx");
        vm.DeletedItems[0].IsSelected.Should().BeFalse("retrying the selection must not save it twice");
        vm.DeletedItems[1].IsSelected.Should().BeTrue();
        vm.DeletedItems[1].StatusText.Should().Be("Recoverable");
        service.Verify(s => s.RecoverAsync("D:\\", b, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task A_Copy_The_Engine_Could_Not_Remove_Is_Named_After_A_Cancel_And_Before_Other_Failures()
    {
        const string left = "the incomplete copy could not be removed (in use): delete E:\\R\\bb.docx yourself";
        var a = Deleted("a.docx", DeletedFileVerdict.Recoverable);
        var b = Deleted("bb.docx", DeletedFileVerdict.Recoverable);
        var c = Deleted("ccc.docx", DeletedFileVerdict.Recoverable);
        var (vm, service) = ViewModel(a, b, c);
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems.ToList().ForEach(r => r.IsSelected = true);
        service.Setup(s => s.RecoverAsync("D:\\", a, "E:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(false, null, 0, DeletedFileVerdict.Recoverable, 0, 0, "the record was reused"));
        service.Setup(s => s.RecoverAsync("D:\\", b, "E:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                vm.CancelCommand.Execute(null); // cancelled during the second file; its partial copy stays
                return new DeletedFileRecovery(false, null, 0, DeletedFileVerdict.Recoverable, 0, 0, left);
            });
        vm.ChooseRecoveryFolder = () => "E:\\R";

        await vm.RecoverDeletedCommand.ExecuteAsync(null);

        // Another file was still selected, so the loop ended by cancellation: the path to delete is still shown.
        vm.StatusMessage.Should().StartWith("Cancelled after recovering 0 file(s). ").And.Contain("E:\\R\\bb.docx");
        service.Verify(s => s.RecoverAsync("D:\\", c, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Without a cancel, an earlier failure does not hide it either.
        ForensicsViewModel.FirstToShow(new[] { "a.docx: the record was reused", "bb.docx: " + left }).Should().Contain("bb.docx");
        ForensicsViewModel.FirstToShow(new[] { "a.docx: the record was reused", "b: other" }).Should().StartWith("a.docx");
    }

    [Fact]
    public async Task A_Copy_Left_Behind_Is_Still_Named_When_A_Scan_Started_During_The_Recovery()
    {
        const string left = "the incomplete copy could not be removed (in use): delete E:\\R\\a.docx yourself";
        var a = Deleted("a.docx", DeletedFileVerdict.Recoverable);
        var (vm, service) = ViewModel(a);
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems[0].IsSelected = true;
        Task? scan = null;
        service.Setup(s => s.RecoverAsync("D:\\", a, "E:\\R", It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                scan = vm.ScanDeletedCommand.ExecuteAsync(null); // a new scan supersedes the recovery
                await scan;
                return new DeletedFileRecovery(false, null, 0, DeletedFileVerdict.Recoverable, 0, 0, left);
            });
        vm.ChooseRecoveryFolder = () => "E:\\R";

        await vm.RecoverDeletedCommand.ExecuteAsync(null);

        scan.Should().NotBeNull();
        vm.StatusMessage.Should().Contain("deleted file", "the newer scan owns the status line");
        vm.DeletedNote.Should().Contain("left a file behind").And.Contain("E:\\R\\a.docx").And.EndWith(ForensicsViewModel.DeletedIntro);

        // The next scan keeps the warning; the next recovery clears it.
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedNote.Should().Contain("E:\\R\\a.docx");
        service.Setup(s => s.RecoverAsync("D:\\", It.IsAny<DeletedFile>(), "E:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "E:\\R\\a.docx", 100, DeletedFileVerdict.Recoverable, 0, 0, null));
        vm.DeletedItems[0].IsSelected = true;
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedNote.Should().Be(ForensicsViewModel.DeletedIntro);
    }

    [Fact]
    public async Task A_Scan_Finishing_In_Another_Section_Keeps_That_Sections_Summary()
    {
        var (vm, service) = ViewModel();
        var pending = new TaskCompletionSource<DeletedFileScan>();
        service.Setup(s => s.ScanAsync("D:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var scan = vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.ShowSection("Streams");
        pending.SetResult(new DeletedFileScan("D:\\", new[] { Deleted("a.txt", DeletedFileVerdict.Recoverable) }, 1, false, 9000));
        await scan;
        vm.Summary.Should().BeEmpty("the Hidden Streams section is on screen");
        vm.ShowSection("Deleted");
        vm.Summary.Should().Be("1 deleted file · 1 recoverable");
    }

    [Fact]
    public void Returning_To_The_Section_Lists_New_Drives_And_Keeps_The_Choice()
    {
        var (vm, service) = ViewModel();
        vm.ShowSection("Deleted");
        vm.DeletedDrives.Should().Equal("D:\\");
        service.Setup(s => s.ScannableDrives()).Returns(new[] { "C:\\", "D:\\", "F:\\" });
        vm.ShowSection("Streams");
        vm.ShowSection("Deleted");
        vm.DeletedDrives.Should().Equal("C:\\", "D:\\", "F:\\");
        vm.SelectedDeletedDrive.Should().Be("D:\\");

        service.Setup(s => s.ScannableDrives()).Returns(new[] { "C:\\" });
        vm.LoadDeletedDrives();
        vm.DeletedDrives.Should().Equal("C:\\");
        vm.SelectedDeletedDrive.Should().Be("C:\\", "the chosen drive went away");
    }

    [Fact]
    public async Task A_Scan_Started_During_Recovery_Keeps_Cancel_Visible_Until_It_Ends()
    {
        var kept = Deleted("kept.docx", DeletedFileVerdict.Recoverable);
        var (vm, service) = ViewModel(kept);
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems[0].IsSelected = true;
        var copying = new TaskCompletionSource<DeletedFileRecovery>();
        service.Setup(s => s.RecoverAsync("D:\\", kept, "E:\\R", It.IsAny<CancellationToken>())).Returns(copying.Task);
        vm.ChooseRecoveryFolder = () => "E:\\R";
        var recovery = vm.RecoverDeletedCommand.ExecuteAsync(null);

        var scanning = new TaskCompletionSource<DeletedFileScan>();
        service.Setup(s => s.ScanAsync("D:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Returns(scanning.Task);
        var scan = vm.ScanDeletedCommand.ExecuteAsync(null);
        copying.SetResult(new DeletedFileRecovery(true, "E:\\R\\kept.docx", 100, DeletedFileVerdict.Recoverable, 0, 0, null));
        await recovery;
        vm.IsBusy.Should().BeTrue("the scan is still running, so Cancel stays visible");
        vm.StatusMessage.Should().StartWith("Reading the file table");

        scanning.SetResult(new DeletedFileScan("D:\\", new[] { kept }, 1, false, 9000));
        await scan;
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_New_Scan_Forgets_The_Old_Count_And_Saved_Rows_Are_Not_Recovered_Twice()
    {
        var half = Deleted("half.mp4", DeletedFileVerdict.Partial);
        var (vm, service) = ViewModel(half);
        vm.ShowSection("Deleted");
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.SelectedDeletedItem = vm.DeletedItems[0]; // focused, not ticked
        service.Setup(s => s.RecoverAsync("D:\\", half, "E:\\R", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeletedFileRecovery(true, "E:\\R\\half.mp4", 100, DeletedFileVerdict.Partial, 1, 0, null));
        vm.ChooseRecoveryFolder = () => "E:\\R";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems[0].StatusText.Should().Be("Recovered, may be damaged");
        vm.DeletedItems[0].Detail.Should().Contain("E:\\R\\half.mp4").And.Contain("check the copy");

        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.RecoverAsync(It.IsAny<string>(), It.IsAny<DeletedFile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        vm.StatusMessage.Should().Be("Already recovered to E:\\R\\half.mp4");

        // a second scan that is cancelled leaves an empty list, and no count from the first one
        service.Setup(s => s.ScanAsync("D:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        await vm.ScanDeletedCommand.ExecuteAsync(null);
        vm.DeletedItems.Should().BeEmpty();
        vm.Summary.Should().BeEmpty();
        vm.ShowSection("Streams");
        vm.ShowSection("Deleted");
        vm.Summary.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Superseded_Stream_Scan_Does_Not_Replace_The_Current_Status()
    {
        var forensics = new Mock<IForensicsService>();
        var streams = new TaskCompletionSource<StreamScanResult>();
        forensics.Setup(f => f.ScanStreamsAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(streams.Task);
        var deleted = new Mock<IDeletedFileService>();
        deleted.Setup(s => s.ScannableDrives()).Returns(new[] { "D:\\" });
        var reading = new TaskCompletionSource<DeletedFileScan>();
        deleted.Setup(s => s.ScanAsync("D:\\", It.IsAny<DeletedFileScanOptions>(), It.IsAny<IProgress<long>>(), It.IsAny<CancellationToken>()))
            .Returns(reading.Task);
        var vm = new ForensicsViewModel(forensics.Object, deleted.Object) { TargetPath = Path.GetTempPath() };

        var streamScan = vm.ScanStreamsCommand.ExecuteAsync(null);
        var deletedScan = vm.ScanDeletedCommand.ExecuteAsync(null);
        streams.SetResult(new StreamScanResult(Array.Empty<AlternateStream>(), 10, 0, true));
        await streamScan;
        vm.StatusMessage.Should().StartWith("Reading the file table of D:");
        vm.IsBusy.Should().BeTrue();

        reading.SetResult(new DeletedFileScan("D:\\", Array.Empty<DeletedFile>(), 0, false, 9000));
        await deletedScan;
        vm.StatusMessage.Should().Contain("No deleted files");
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public async Task A_Stream_Scan_Finishing_In_Another_Section_Keeps_That_Sections_Summary()
    {
        var forensics = new Mock<IForensicsService>();
        var streams = new TaskCompletionSource<StreamScanResult>();
        forensics.Setup(f => f.ScanStreamsAsync(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<IProgress<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(streams.Task);
        var vm = new ForensicsViewModel(forensics.Object, ViewModel().Service.Object) { TargetPath = Path.GetTempPath() };

        var scan = vm.ScanStreamsCommand.ExecuteAsync(null);
        vm.ShowSection("Deleted");
        streams.SetResult(new StreamScanResult(Array.Empty<AlternateStream>(), 10, 0, true));
        await scan;
        vm.Summary.Should().BeEmpty("Deleted Files is on screen");
        vm.ShowSection("Streams");
        vm.Summary.Should().StartWith("0 streams");
    }
}
