using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Models;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.SoftwareApps.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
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
}
