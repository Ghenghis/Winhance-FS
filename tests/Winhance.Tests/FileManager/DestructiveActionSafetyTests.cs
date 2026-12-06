using System;
using System.IO;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Plan B6, open items of docs/DESTRUCTIVE_ACTIONS.md: nothing is overwritten or deleted beyond what was asked.</summary>
public sealed class DestructiveActionSafetyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-b6-" + Guid.NewGuid().ToString("N")[..10]);

    public DestructiveActionSafetyTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Write(string name, string text, DateTime? modified = null)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (modified != null)
        {
            File.SetLastWriteTime(path, modified.Value);
        }

        return path;
    }

    [Fact]
    public async Task Replacing_A_File_With_A_Previous_Version_Keeps_The_Current_One()
    {
        var current = Write("report.docx", "current text");
        var snapshot = Write(Path.Combine("snapshot", "report.docx"), "older text");
        var version = new PreviousVersion(
            new ShadowCopyInfo("{id}", @"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy1", @"C:\", new DateTime(2026, 12, 1, 9, 0, 0)),
            current, snapshot, IsFolder: false, Size: new FileInfo(snapshot).Length, Modified: DateTime.Now, VersionState.Different);

        var result = await new ForensicsService(null).RestorePreviousVersionAsync(version, current, overwrite: true);

        result.Success.Should().BeTrue(result.Error);
        File.ReadAllText(current).Should().Be("older text");
        result.KeptPath.Should().NotBeNull();
        Path.GetFileName(result.KeptPath!).Should().StartWith("report (before restore ").And.EndWith(").docx");
        File.ReadAllText(result.KeptPath!).Should().Be("current text", "the replaced file is kept, not overwritten");

        // Without permission to replace, nothing changes.
        (await new ForensicsService(null).RestorePreviousVersionAsync(version, current, overwrite: false)).Success.Should().BeFalse();
    }

    [Fact]
    public void Kept_Names_Never_Collide()
    {
        var path = Write("a.txt", "x");
        var now = new DateTime(2026, 12, 6, 14, 12, 0);
        var first = ForensicsService.KeptName(path, now);
        Path.GetFileName(first).Should().Be("a (before restore 2026-12-06 1412).txt");
        File.WriteAllText(first, "y");
        Path.GetFileName(ForensicsService.KeptName(path, now)).Should().Be("a (before restore 2026-12-06 1412) 2.txt");
    }

    [Fact]
    public void A_Downloaded_Answer_File_Keeps_A_Different_One_That_Was_There()
    {
        var path = Write("autounattend.xml", "<mine/>");
        var now = new DateTime(2026, 12, 6, 14, 12, 0);
        WimUtilService.KeepExisting(path, "<mine/>", now).Should().BeNull("the same file needs no copy");
        var kept = WimUtilService.KeepExisting(path, "<downloaded/>", now);
        kept.Should().NotBeNull();
        Path.GetFileName(kept!).Should().Be("autounattend (before download 2026-12-06 1412).xml");
        File.ReadAllText(kept!).Should().Be("<mine/>");
        File.Exists(path).Should().BeFalse("the download is written in its place next");
        WimUtilService.KeepExisting(Path.Combine(_dir, "none.xml"), "x", now).Should().BeNull();
    }

    [Fact]
    public void Clean_Selected_Deletes_Only_Old_Temp_Files_And_Empty_Folders()
    {
        var old = DateTime.Now.AddDays(-3);
        var oldFile = Write(Path.Combine("temp", "old.tmp"), "old", old);
        var readOnly = Write(Path.Combine("temp", "sub", "locked.tmp"), "old", old);
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var fresh = Write(Path.Combine("temp", "fresh.tmp"), "new");
        Directory.CreateDirectory(Path.Combine(_dir, "temp", "empty"));

        var (bytes, deleted, kept) = SpaceRecoveryViewModel.CleanTempFolder(Path.Combine(_dir, "temp"), TimeSpan.FromHours(24));

        deleted.Should().Be(2);
        kept.Should().Be(1);
        bytes.Should().Be(6);
        File.Exists(oldFile).Should().BeFalse();
        File.Exists(readOnly).Should().BeFalse("read-only old temp files are removed too");
        File.Exists(fresh).Should().BeTrue("files from the last 24 hours may be in use");
        Directory.Exists(Path.Combine(_dir, "temp", "sub")).Should().BeFalse("emptied folders are removed");
        Directory.Exists(Path.Combine(_dir, "temp", "empty")).Should().BeFalse();
        Directory.Exists(Path.Combine(_dir, "temp")).Should().BeTrue("never the temp folder itself");
    }

    [Fact]
    public void Clean_Selected_Does_Not_Follow_A_Junction_Out_Of_The_Temp_Folder()
    {
        var outside = Write(Path.Combine("outside", "precious.txt"), "keep", DateTime.Now.AddDays(-30));
        var temp = Path.Combine(_dir, "temp");
        Directory.CreateDirectory(temp);
        var link = Path.Combine(temp, "link");
        var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{Path.GetDirectoryName(outside)}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
        })!;
        made.WaitForExit();
        if (!Directory.Exists(link))
        {
            return; // junctions cannot be made here
        }

        SpaceRecoveryViewModel.CleanTempFolder(temp, TimeSpan.FromHours(24));
        File.Exists(outside).Should().BeTrue("a junction in a temp folder is not followed");
    }
}
