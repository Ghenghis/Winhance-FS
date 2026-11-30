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
              {"record":40,"name":"a.txt","path":"D:\\Docs\\a.txt","folderKnown":true,"folderDeleted":false,"size":10,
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
        DeletedFileService.ParseRecovery(file, """{"ok":false,"error":"record was reused"}""").Error.Should().Be("record was reused");
    }

    [Fact]
    public async Task The_Engine_Refuses_Bad_Drives_And_The_Same_Drive()
    {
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
        vm.StatusMessage.Should().Contain("1 recoverable, 1 partly, 1 erased");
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
            .ReturnsAsync(new DeletedFileRecovery(true, "E:\\Rescue\\kept.docx", 100, DeletedFileVerdict.Recoverable, 0, 0, null));
        vm.ChooseRecoveryFolder = () => "E:\\Rescue";
        await vm.RecoverDeletedCommand.ExecuteAsync(null);
        service.Verify(s => s.RecoverAsync("D:\\", erased, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        vm.StatusMessage.Should().Be("Recovered 1 of 2 file(s) to E:\\Rescue; 1 could not be recovered.");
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
        vm.StatusMessage.Should().Be("Recovered 1 of 1 file(s) to E:\\R; 1 may be damaged (parts were reused or erased).");
    }
}
