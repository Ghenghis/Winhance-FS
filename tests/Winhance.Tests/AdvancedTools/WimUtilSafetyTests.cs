using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Models;
using Winhance.Core.Features.Common.Models;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.SoftwareApps.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Common.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// Plan B6: WIM Util's file handling, without DISM or administrator rights. It deletes only the image it names,
/// keeps an answer file it would replace, removes only its own working folder, and checks an ISO before use.
/// </summary>
public sealed class WimUtilSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-wim-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly HttpClient _http = new();
    private readonly WimUtilService _service;

    public WimUtilSafetyTests()
    {
        Directory.CreateDirectory(_dir);
        _service = new WimUtilService(
            Mock.Of<IPowerShellExecutionService>(),
            Mock.Of<ILogService>(),
            _http,
            Mock.Of<IWinGetService>(),
            Mock.Of<ILocalizationService>());
    }

    public void Dispose()
    {
        _http.Dispose();
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_dir, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task Deleting_An_Image_Removes_Only_That_File()
    {
        Write(@"sources\install.wim", "wim");
        Write(@"sources\install.esd", "esd");
        Write(@"sources\boot.wim", "boot");

        (await _service.DeleteImageFileAsync(_dir, ImageFormat.Wim)).Should().BeTrue();

        File.Exists(Path.Combine(_dir, "sources", "install.wim")).Should().BeFalse();
        File.Exists(Path.Combine(_dir, "sources", "install.esd")).Should().BeTrue();
        File.Exists(Path.Combine(_dir, "sources", "boot.wim")).Should().BeTrue();
        (await _service.DeleteImageFileAsync(_dir, ImageFormat.Wim)).Should().BeFalse("it is already gone");
    }

    [Fact]
    public async Task Detection_Reports_Which_Image_Is_There()
    {
        (await _service.DetectAllImageFormatsAsync(_dir)).NeitherExists.Should().BeTrue("there is no sources folder");

        Write(@"sources\install.esd", "esd");
        var found = await _service.DetectAllImageFormatsAsync(_dir);

        found.HasEsdOnly.Should().BeTrue();
        found.EsdInfo!.FileSizeBytes.Should().Be(3);
    }

    [Fact]
    public async Task Adding_An_Answer_File_Keeps_A_Different_One_That_Was_There()
    {
        Write("autounattend.xml", "<mine/>");
        var added = Write(@"elsewhere\new.xml", "<new/>");

        (await _service.AddXmlToImageAsync(added, _dir)).Should().BeTrue();

        File.ReadAllText(Path.Combine(_dir, "autounattend.xml")).Should().Be("<new/>");
        var kept = Directory.GetFiles(_dir, "autounattend (before adding *).xml").Should().ContainSingle().Subject;
        File.ReadAllText(kept).Should().Be("<mine/>");

        // The same file again needs no copy.
        (await _service.AddXmlToImageAsync(added, _dir)).Should().BeTrue();
        Directory.GetFiles(_dir, "autounattend*.xml").Should().HaveCount(2);
    }

    [Fact]
    public async Task Adding_An_Answer_File_Needs_The_Image_Folder()
    {
        var added = Write("new.xml", "<new/>");
        var missing = Path.Combine(_dir, "not-extracted");

        (await _service.AddXmlToImageAsync(added, missing)).Should().BeFalse();
        Directory.Exists(missing).Should().BeFalse();
        (await _service.AddXmlToImageAsync(Path.Combine(_dir, "none.xml"), _dir)).Should().BeFalse();
    }

    [Fact]
    public async Task Clean_Up_Removes_Only_A_WinhanceWIM_Working_Folder()
    {
        var mine = Write(@"My Files\keep.txt", "keep");
        (await _service.CleanupWorkingDirectoryAsync(Path.Combine(_dir, "My Files"))).Should().BeFalse();
        File.Exists(mine).Should().BeTrue();

        Write(@"WinhanceWIM\sources\install.wim", "wim");
        (await _service.CleanupWorkingDirectoryAsync(Path.Combine(_dir, "WinhanceWIM") + "\\")).Should().BeTrue();
        Directory.Exists(Path.Combine(_dir, "WinhanceWIM")).Should().BeFalse();
        (await _service.CleanupWorkingDirectoryAsync(Path.Combine(_dir, "WinhanceWIM"))).Should().BeTrue("nothing left to remove");
    }

    [Fact]
    public void Clearing_A_Folder_Removes_A_Link_Inside_But_Not_What_It_Points_To()
    {
        var outside = Write(@"outside\precious.txt", "keep");
        var tree = Path.Combine(_dir, "WinhanceWIM");
        var readOnly = Write(@"WinhanceWIM\sources\boot.wim", "boot");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var link = Path.Combine(tree, "sources", "linked");
        using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", $"/c mklink /J \"{link}\" \"{Path.GetDirectoryName(outside)}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!)
        {
            p.WaitForExit();
            p.ExitCode.Should().Be(0);
        }

        File.Exists(Path.Combine(link, "precious.txt")).Should().BeTrue("the junction works");

        WimUtilService.DeleteTree(tree);

        Directory.Exists(tree).Should().BeFalse();
        File.ReadAllText(outside).Should().Be("keep", "the folder a junction points to is never emptied");
    }

    [Fact]
    public async Task An_Iso_Is_Checked_Before_Use()
    {
        static string Sized(string path, long length)
        {
            using var f = new FileStream(path, FileMode.Create);
            f.SetLength(length);
            return path;
        }

        (await _service.ValidateIsoFileAsync(Path.Combine(_dir, "missing.iso"))).Should().BeFalse();
        (await _service.ValidateIsoFileAsync(Sized(Path.Combine(_dir, "disc.img"), 2 << 20))).Should().BeFalse("not an .iso");
        (await _service.ValidateIsoFileAsync(Sized(Path.Combine(_dir, "tiny.iso"), 10))).Should().BeFalse("too small");
        (await _service.ValidateIsoFileAsync(Sized(Path.Combine(_dir, "windows.iso"), 2 << 20))).Should().BeTrue();
    }

    [Fact]
    public void Paths_In_Scripts_Are_Quoted_So_A_Name_Cannot_End_The_Literal()
    {
        WimUtilService.PsQuote(@"C:\x';Remove-Item C:\ -Recurse;'.iso").Should().Be(@"'C:\x'';Remove-Item C:\ -Recurse;''.iso'");
    }
    // ISO extraction with the disk-image commands answered by the test (nothing is mounted or dismounted) and the
    // "mounted" drive pointing at a folder holding sources and boot.
    private sealed class IsoRun : IProgress<TaskProgressDetail>
    {
        public ConcurrentQueue<string> Commands { get; } = new();

        public ConcurrentQueue<TaskProgressDetail> Reports { get; } = new();

        public Mock<ILogService> Log { get; } = new();

        public CancellationTokenSource Cancel { get; } = new();

        public void Report(TaskProgressDetail value) => Reports.Enqueue(value);

        public int Dismounts => Commands.Count(c => c.StartsWith("Dismount-DiskImage", StringComparison.Ordinal));
    }

    private static ProcessRunResult Answer(string output, int exitCode = 0) =>
        new(exitCode, output, string.Empty, ProcessTermination.None, TimeSpan.FromMilliseconds(10));

    private static ProcessRunResult Stopped(ProcessTermination why, bool confirmed = true) =>
        new(ProcessRunner.StoppedExitCode, string.Empty, string.Empty, why, TimeSpan.FromSeconds(1), confirmed);

    private (WimUtilService Service, string Iso, string Work) IsoSetup(IsoRun run, Func<string, ProcessRunResult> answer)
    {
        var iso = Path.Combine(_dir, "windows.iso");
        using (var f = new FileStream(iso, FileMode.Create))
        {
            f.SetLength(2 << 20);
        }

        var drive = Path.Combine(_dir, "drive");
        Write(@"drive\sources\install.wim", "wim");
        Write(@"drive\boot\boot.sdi", "sdi");

        var service = new WimUtilService(
            Mock.Of<IPowerShellExecutionService>(),
            run.Log.Object,
            _http,
            Mock.Of<IWinGetService>(),
            Mock.Of<ILocalizationService>())
        {
            IsoCommandRunner = (command, _, _) =>
            {
                run.Commands.Enqueue(command);
                return Task.FromResult(answer(command));
            },
            DriveRoot = _ => drive,
        };
        return (service, iso, Path.Combine(_dir, "work"));
    }

    [Fact]
    public async Task An_Iso_That_Was_Already_Mounted_Is_Used_And_Left_Mounted()
    {
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
            c.Contains(").Attached", StringComparison.Ordinal) ? Answer("True")
            : c.Contains("Get-Volume", StringComparison.Ordinal) ? Answer("Q")
            : Answer(string.Empty));

        (await service.ExtractIsoAsync(iso, work, run)).Should().BeTrue();
        service.IsoCleanupWarning.Should().BeNull("nothing was left to clean up");

        File.Exists(Path.Combine(work, "sources", "install.wim")).Should().BeTrue();
        run.Commands.Should().NotContain(c => c.Contains(" Mount-DiskImage", StringComparison.Ordinal) || c.StartsWith("Mount-DiskImage", StringComparison.Ordinal));
        run.Dismounts.Should().Be(0, "the user's own mount is not ours to dismount");
    }

    [Fact]
    public async Task Cancelling_While_Using_An_Iso_Mounted_Before_Does_Not_Dismount_It()
    {
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
        {
            if (c.Contains(").Attached", StringComparison.Ordinal))
            {
                return Answer("True");
            }

            if (c.Contains("Get-Volume", StringComparison.Ordinal))
            {
                run.Cancel.Cancel();
                return Stopped(ProcessTermination.Cancelled);
            }

            return Answer(string.Empty);
        });

        await FluentActions.Awaiting(() => service.ExtractIsoAsync(iso, work, run, run.Cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        run.Dismounts.Should().Be(0, "the ISO was mounted before this run");
    }

    [Fact]
    public async Task A_Mount_That_Failed_Is_Not_Dismounted()
    {
        // The attachment check said "not mounted", but the mount failed (for example File Explorer mounted it in the
        // meantime): without the marker nothing shows this run attached it, so nothing is dismounted.
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
            c.Contains(").Attached", StringComparison.Ordinal) ? Answer("False")
            : c.Contains("Get-Volume", StringComparison.Ordinal) ? Answer(string.Empty, exitCode: 1)
            : Answer(string.Empty));

        (await service.ExtractIsoAsync(iso, work, run)).Should().BeFalse();
        run.Dismounts.Should().Be(0, "this run did not attach the ISO");
        service.IsoCleanupWarning.Should().BeNull();
    }

    [Fact]
    public async Task A_Dismount_After_A_Cancel_That_Fails_Is_Reported()
    {
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
        {
            if (c.Contains(").Attached", StringComparison.Ordinal))
            {
                return Answer("False");
            }

            if (c.StartsWith("Dismount-DiskImage", StringComparison.Ordinal))
            {
                return Answer(string.Empty, exitCode: 1);
            }

            if (c.Contains("Mount-DiskImage", StringComparison.Ordinal))
            {
                run.Cancel.Cancel();
                return Stopped(ProcessTermination.Cancelled);
            }

            return Answer(string.Empty);
        });

        await FluentActions.Awaiting(() => service.ExtractIsoAsync(iso, work, run, run.Cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>("the cancel still stands");
        run.Dismounts.Should().Be(1);
        service.IsoCleanupWarning.Should().Contain("exit code 1").And.Contain("may still be mounted");
        run.Log.Verify(l => l.LogInformation(It.Is<string>(m => m.Contains("dismounted successfully"))), Times.Never);
    }

    [Fact]
    public async Task A_Dismount_That_Succeeded_Is_Not_Repeated_After_A_Cancel()
    {
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
        {
            if (c.Contains(").Attached", StringComparison.Ordinal))
            {
                return Answer("False");
            }

            if (c.StartsWith("Dismount-DiskImage", StringComparison.Ordinal))
            {
                run.Cancel.Cancel();
                return Answer(string.Empty);
            }

            return c.Contains("Get-Volume", StringComparison.Ordinal) ? Answer($"{WimUtilService.AttachedMarker}\r\nQ") : Answer(string.Empty);
        });

        await FluentActions.Awaiting(() => service.ExtractIsoAsync(iso, work, run, run.Cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        run.Dismounts.Should().Be(1, "the dismount had already succeeded");
    }

    [Fact]
    public async Task Cancelling_A_Mount_This_Run_Started_Dismounts_It()
    {
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
        {
            if (c.Contains(").Attached", StringComparison.Ordinal))
            {
                return Answer("False");
            }

            if (c.Contains("Mount-DiskImage", StringComparison.Ordinal) && !c.StartsWith("Dismount", StringComparison.Ordinal))
            {
                run.Cancel.Cancel();
                return Stopped(ProcessTermination.Cancelled);
            }

            return Answer(string.Empty);
        });

        await FluentActions.Awaiting(() => service.ExtractIsoAsync(iso, work, run, run.Cancel.Token))
            .Should().ThrowAsync<OperationCanceledException>();
        run.Dismounts.Should().Be(1, "it may have attached before the mount was stopped");
    }

    [Fact]
    public async Task A_Dismount_That_Does_Not_Finish_Keeps_The_Files_And_Is_Reported()
    {
        var run = new IsoRun();
        var (service, iso, work) = IsoSetup(run, c =>
            c.Contains(").Attached", StringComparison.Ordinal) ? Answer("False")
            : c.StartsWith("Dismount-DiskImage", StringComparison.Ordinal) ? Stopped(ProcessTermination.TimedOut, confirmed: false)
            : c.Contains("Get-Volume", StringComparison.Ordinal) ? Answer($"{WimUtilService.AttachedMarker}\r\nQ")
            : Answer(string.Empty));

        (await service.ExtractIsoAsync(iso, work, run)).Should().BeTrue("the files were copied");
        service.IsoCleanupWarning.Should().Contain("may still be mounted", "the caller can tell the user");

        File.Exists(Path.Combine(work, "sources", "install.wim")).Should().BeTrue();
        run.Dismounts.Should().Be(1);
        var last = run.Reports.Last();
        last.TerminalOutput.Should().Contain("may still be mounted");
        last.LogLevel.Should().Be(Winhance.Core.Features.Common.Enums.LogLevel.Warning);
        run.Log.Verify(l => l.LogWarning(It.Is<string>(m => m.Contains("may still be mounted"))), Times.Once);
    }
}
