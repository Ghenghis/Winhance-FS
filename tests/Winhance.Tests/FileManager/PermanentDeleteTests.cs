using System;
using System.Collections.Generic;
using System.IO;
using FluentAssertions;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// A delete is only called "to the Recycle Bin" where there is one. On network and removable drives it is asked
/// as a permanent delete, by name (release plan B6).
/// </summary>
public sealed class PermanentDeleteTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-permdel-" + Guid.NewGuid().ToString("N"));

    public PermanentDeleteTests() => Directory.CreateDirectory(_root);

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
    public void Network_Paths_Have_No_Recycle_Bin_And_The_System_Drive_Has_One()
    {
        RecycleBinInfo.Available(@"\\server\share\report.docx").Should().BeFalse();
        RecycleBinInfo.Available(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "win.ini")).Should().BeTrue();
        RecycleBinInfo.Available(string.Empty).Should().BeFalse();
        // Asked of the volume that holds the path (a disk can be mounted at a folder), also for a path not there yet.
        RecycleBinInfo.Available(Path.Combine(_root, "not", "there", "yet.txt")).Should().BeTrue();
    }

    [Fact]
    public void An_Item_On_A_Drive_Without_A_Recycle_Bin_Is_Kept_Not_Deleted_By_The_Shell()
    {
        // No fake and no check: the path that used to reach the shell, which deletes permanently there.
        var outcome = RecycleBin.Send(@"\\server.invalid\share\report.docx", null, null);

        outcome.Error.Should().Be(RecycleBin.NoRecycleBinMessage);
    }

    [Fact]
    public void The_Question_Names_What_Is_Deleted_And_Says_When_It_Is_Permanent()
    {
        DualPaneBrowserViewModel.DeleteQuestion(new[] { "report.docx" }, Array.Empty<string>())
            .Should().Contain("\"report.docx\"").And.Contain("Recycle Bin").And.NotContain("Permanently");

        var many = DualPaneBrowserViewModel.DeleteQuestion(new[] { "a", "b", "c", "d", "e", "f", "g" }, Array.Empty<string>());
        many.Should().Contain("7 items (a, b, c, d, e, and 2 more)").And.Contain("They go to the Recycle Bin");

        var permanent = DualPaneBrowserViewModel.DeleteQuestion(Array.Empty<string>(), new[] { "usb.txt" });
        permanent.Should().StartWith("Permanently delete \"usb.txt\"?").And.Contain("cannot be undone").And.NotContain("Ctrl+Z");

        var both = DualPaneBrowserViewModel.DeleteQuestion(new[] { "local.txt" }, new[] { "usb.txt" });
        both.Should().StartWith("Permanently delete \"usb.txt\"?").And.Contain("Also delete \"local.txt\" to the Recycle Bin");
    }

    [Fact]
    public void A_Permanent_Delete_Removes_Files_And_Folders_And_Reports_What_It_Could_Not()
    {
        var file = Path.Combine(_root, "a.txt");
        var folder = Path.Combine(_root, "folder");
        var kept = Path.Combine(_root, "kept.txt");
        File.WriteAllText(file, "x");
        Directory.CreateDirectory(Path.Combine(folder, "inner"));
        File.WriteAllText(Path.Combine(folder, "inner", "b.txt"), "y");
        File.WriteAllText(kept, "z");
        var errors = new List<string>();

        int removed;
        using (new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            removed = DualPaneBrowserViewModel.DeletePermanently(new[] { file, folder, kept, Path.Combine(_root, "gone.txt") }, errors);
        }

        removed.Should().Be(2);
        File.Exists(file).Should().BeFalse();
        Directory.Exists(folder).Should().BeFalse();
        File.Exists(kept).Should().BeTrue("a file in use is reported, not forced");
        errors.Should().HaveCount(2);
        errors.Should().Contain(e => e.StartsWith("kept.txt:"));
        errors.Should().Contain(e => e.StartsWith("gone.txt:") && e.Contains("no longer exists"));
    }
}
