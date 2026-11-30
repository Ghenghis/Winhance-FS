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

/// <summary>1.9.0: cleanup suggestions and sending the chosen ones to the Recycle Bin (with Undo).</summary>
public sealed class CleanupAdvisorTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-cleanup-" + Guid.NewGuid().ToString("N"));

    public CleanupAdvisorTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Make(string relative, int bytes, int daysOld)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
        var when = Now.AddDays(-daysOld);
        File.SetCreationTimeUtc(path, when);
        File.SetLastWriteTimeUtc(path, when);
        return path;
    }

    private void Age(string relativeFolder, int daysOld)
    {
        var path = Path.Combine(_root, relativeFolder);
        Directory.SetCreationTimeUtc(path, Now.AddDays(-daysOld));
        Directory.SetLastWriteTimeUtc(path, Now.AddDays(-daysOld));
    }

    private CleanupOptions Options() => new(
        DownloadsFolder: Path.Combine(_root, "Downloads"),
        TempFolders: new[] { Path.Combine(_root, "Temp") },
        CacheFolders: new[]
        {
            new CleanupLocation(Path.Combine(_root, "CrashDumps"), "Crash dumps", CleanupKind.CrashDump),
            new CleanupLocation(Path.Combine(_root, "old-dumps"), "Old error reports", CleanupKind.CrashDump),
            new CleanupLocation(Path.Combine(_root, "npm-cache"), "npm cache", CleanupKind.Cache),
            new CleanupLocation(Path.Combine(_root, "empty-cache"), "Empty cache", CleanupKind.Cache),
        });

    [Fact]
    public async Task Suggests_Old_Installers_Old_Temp_Items_Caches_And_Crash_Dumps_But_Nothing_Recent()
    {
        Make("Downloads/setup-old.exe", 1000, 90);
        Make("Downloads/tool.msi", 500, 45);
        Make("Downloads/setup-new.exe", 1000, 3);
        Make("Downloads/photo.jpg", 1000, 400); // not an installer
        Make("Temp/old.tmp", 100, 30);
        Make("Temp/new.tmp", 100, 1);
        Make("Temp/oldfolder/a.bin", 200, 20);
        Make("Temp/oldfolder/b.bin", 300, 15);
        Age("Temp/oldfolder", 20);
        Make("Temp/busy/old.bin", 100, 60);
        Make("Temp/busy/fresh.bin", 100, 0); // something still writes here: the folder is kept
        Make("CrashDumps/app.dmp", 4000, 2); // a fresh crash: suggested, not ticked
        Make("old-dumps/old.dmp", 4000, 60);
        Age("old-dumps", 60);
        Make("npm-cache/_cacache/x", 700, 100);
        Directory.CreateDirectory(Path.Combine(_root, "empty-cache"));

        var report = await new CleanupAdvisor(null, () => Now).FindAsync(Options());

        var byName = report.Suggestions.ToDictionary(s => Path.GetFileName(s.Path), StringComparer.OrdinalIgnoreCase);
        byName.Keys.Should().BeEquivalentTo("setup-old.exe", "tool.msi", "old.tmp", "oldfolder", "CrashDumps", "old-dumps", "npm-cache");
        byName["oldfolder"].Size.Should().Be(500);
        byName["oldfolder"].IsDirectory.Should().BeTrue();
        byName["setup-old.exe"].Kind.Should().Be(CleanupKind.OldInstaller);
        report.Suggestions.Where(s => s.Recommended).Select(s => Path.GetFileName(s.Path))
            .Should().BeEquivalentTo(new[] { "old.tmp", "oldfolder", "old-dumps" }, "only clearly disposable items are pre-ticked: old temporary items and old crash dumps");
        report.Skipped.Should().ContainSingle().Which.Should().Contain("search engine");
    }

    [Fact]
    public async Task Large_Untouched_Files_Come_From_The_Index_And_Are_Checked_On_Disk()
    {
        var old = Make("Data/old-video.mkv", 3000, 800);
        var touched = Make("Data/touched.mkv", 3000, 10); // the index is stale: changed since
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(true);
        string? asked = null;
        index.Setup(i => i.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), NexusSort.Size))
            .Callback((string q, int _, CancellationToken _, NexusSort _) => asked = q)
            .ReturnsAsync(new NexusSearchResult(3, 1, new[]
            {
                new NexusFileEntry { Path = old, Name = "old-video.mkv", Size = 3000 },
                new NexusFileEntry { Path = touched, Name = "touched.mkv", Size = 3000 },
                new NexusFileEntry { Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "big.bin"), Name = "big.bin", Size = 3000 },
            }));

        var report = await new CleanupAdvisor(index.Object, () => Now).FindAsync(Options() with { LargeFileBytes = 2000 });

        asked.Should().Contain("size:>").And.Contain("dm:>365d").And.Contain("file:");
        var large = report.Suggestions.Where(s => s.Kind == CleanupKind.LargeUntouched).ToList();
        large.Should().ContainSingle().Which.Path.Should().Be(Path.GetFullPath(old));
        large[0].Recommended.Should().BeFalse();
    }

    [Fact]
    public void System_Folders_Are_Never_Suggested_From_The_Index()
    {
        CleanupAdvisor.IsSystemPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "x.iso")).Should().BeTrue();
        CleanupAdvisor.IsSystemPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "App", "data.bin")).Should().BeTrue();
        CleanupAdvisor.IsSystemPath(@"C:\pagefile.sys").Should().BeTrue();
        CleanupAdvisor.IsSystemPath(Path.Combine(_root, "video.mkv")).Should().BeFalse();
    }

    [Fact]
    public async Task Chosen_Items_Go_To_The_Recycle_Bin_After_Asking_And_Undo_Brings_Them_Back()
    {
        Make("Temp/old.tmp", 100, 30);
        Make("Temp/oldfolder/a.bin", 200, 20);
        Age("Temp/oldfolder", 20);
        Make("Downloads/setup-old.exe", 1000, 90);
        var bin = Path.Combine(_root, "bin");
        Directory.CreateDirectory(bin);
        var recycled = new List<string>();
        RecycleOutcome Recycle(string path)
        {
            var target = Path.Combine(bin, Guid.NewGuid().ToString("N"));
            if (Directory.Exists(path))
            {
                Directory.Move(path, target);
            }
            else
            {
                File.Move(path, target);
            }

            recycled.Add(path);
            return new RecycleOutcome(null, null);
        }

        var undo = new FileUndoService();
        var vm = new CleanupViewModel(new CleanupAdvisor(null, () => Now), new FileTransferService { Recycle = Recycle }, undo)
        {
            Options = Options(),
        };
        var questions = new List<string>();
        vm.Confirm = q =>
        {
            questions.Add(q);
            return questions.Count > 1; // "no" the first time
        };

        await vm.FindCommand.ExecuteAsync(null);
        vm.Items.Should().HaveCount(3);
        vm.Items.Where(i => i.IsSelected).Select(i => i.Name).Should().BeEquivalentTo("old.tmp", "oldfolder");
        vm.SelectionSummary.Should().Contain("2 ticked");

        await vm.RecycleSelectedCommand.ExecuteAsync(null);
        recycled.Should().BeEmpty("the user said no");
        File.Exists(Path.Combine(_root, "Temp", "old.tmp")).Should().BeTrue();

        await vm.RecycleSelectedCommand.ExecuteAsync(null);
        questions[1].Should().Contain("2 item(s)").And.Contain("Undo");
        recycled.Should().HaveCount(2);
        vm.Items.Should().ContainSingle().Which.Name.Should().Be("setup-old.exe", "unticked items stay");
        File.Exists(Path.Combine(_root, "Downloads", "setup-old.exe")).Should().BeTrue();
        undo.CanUndo.Should().BeTrue();
        undo.NextDescription.Should().Contain("Clean up 2");
    }
}
