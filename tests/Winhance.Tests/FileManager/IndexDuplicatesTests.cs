using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>1.9.0: whole-drive duplicates from the search index (sizes from the index, only candidates read).</summary>
[Collection("NexusEngine")]
public sealed class IndexDuplicatesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-dupidx-" + Guid.NewGuid().ToString("N"));

    public IndexDuplicatesTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "A"));
        Directory.CreateDirectory(Path.Combine(_root, "B", "deep"));
        var photo = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
        File.WriteAllBytes(Path.Combine(_root, "A", "photo.jpg"), photo);
        File.WriteAllBytes(Path.Combine(_root, "B", "deep", "photo copy.jpg"), photo);
        File.WriteAllBytes(Path.Combine(_root, "B", "photo again.jpg"), photo);
        var other = photo.ToArray();
        other[4000] ^= 0xFF; // same size, different content (differs past the sample at the start)
        File.WriteAllBytes(Path.Combine(_root, "A", "lookalike.jpg"), other);
        File.WriteAllBytes(Path.Combine(_root, "A", "unique.bin"), new byte[7000]);
        File.WriteAllBytes(Path.Combine(_root, "A", "tiny.txt"), new byte[10]);
        File.WriteAllBytes(Path.Combine(_root, "B", "tiny.txt"), new byte[10]);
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

    private async Task<DuplicateFinderService> FinderAsync()
    {
        var index = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        index.IsAvailable.Should().BeTrue(index.UnavailableReason);
        await index.BuildIndexAsync(new[] { _root });
        return new DuplicateFinderService(new Mock<ILogService>().Object, index);
    }

    [Fact]
    public async Task Finds_Duplicates_Across_The_Whole_Index_And_Only_Reads_Same_Size_Files()
    {
        var finder = await FinderAsync();

        var result = await finder.ScanIndexAsync(null, new DuplicateScanOptions { MinFileSize = 100 });

        var group = result.Groups.Should().ContainSingle().Which;
        group.Files.Select(f => f.Name).Should().BeEquivalentTo("photo.jpg", "photo copy.jpg", "photo again.jpg");
        group.WastedBytes.Should().Be(10000);
        result.TotalFilesScanned.Should().Be(4, "only the four 5000-byte files are candidates; unique.bin and the tiny files are not read");
    }

    [Fact]
    public async Task Folders_Limit_The_Search_And_Changed_Files_Are_Checked_On_Disk()
    {
        var finder = await FinderAsync();
        File.WriteAllBytes(Path.Combine(_root, "B", "photo again.jpg"), new byte[3]); // changed since the index was built

        // Inside B the index still says "photo again.jpg" has 5000 bytes, but it has 3 now: no pair is left there.
        var inB = await finder.ScanIndexAsync(new[] { Path.Combine(_root, "B") }, new DuplicateScanOptions { MinFileSize = 1 });
        inB.Groups.Should().BeEmpty();

        // Two folders: pairs across them count, files elsewhere do not.
        var both = await finder.ScanIndexAsync(new[] { Path.Combine(_root, "A"), Path.Combine(_root, "B") }, new DuplicateScanOptions { MinFileSize = 1 });
        both.Groups.Select(g => g.Files.Count).Should().BeEquivalentTo(new[] { 2, 2 });
        both.Groups.SelectMany(g => g.Files).Select(f => f.Name).Should().BeEquivalentTo("photo.jpg", "photo copy.jpg", "tiny.txt", "tiny.txt");
    }

    [Fact]
    public async Task Without_An_Index_It_Says_So()
    {
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(false);
        var finder = new DuplicateFinderService(new Mock<ILogService>().Object, index.Object);

        var act = () => finder.ScanIndexAsync(null, new DuplicateScanOptions());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*search index*");
    }

    [Fact]
    public async Task An_Index_Scan_Says_Which_Folders_It_Could_Not_Search_And_Honours_No_Subfolders()
    {
        var finder = await FinderAsync();
        var elsewhere = Path.Combine(Path.GetTempPath(), "winhance-not-indexed-" + Guid.NewGuid().ToString("N"));

        var result = await finder.ScanIndexAsync(new[] { Path.Combine(_root, "A"), Path.Combine(_root, "B"), elsewhere }, new DuplicateScanOptions { MinFileSize = 100 });
        result.Notes.Should().ContainSingle(n => n.Contains("Not in the search index") && n.Contains(elsewhere));
        result.Groups.Should().ContainSingle().Which.Files.Should().HaveCount(3);

        // Without subfolders, B\deep\photo copy.jpg is not part of B.
        var flat = await finder.ScanIndexAsync(new[] { Path.Combine(_root, "A"), Path.Combine(_root, "B") }, new DuplicateScanOptions { MinFileSize = 100, ScanSubfolders = false });
        flat.Groups.Should().ContainSingle().Which.Files.Select(f => f.Name).Should().BeEquivalentTo("photo.jpg", "photo again.jpg");

        // Extensions are compared the way a folder scan compares them (no dot, any case).
        var jpg = await finder.ScanIndexAsync(null, new DuplicateScanOptions { MinFileSize = 100, IncludeExtensions = new HashSet<string> { "jpg" } });
        jpg.Groups.Should().ContainSingle();
    }

    [Fact]
    public async Task Extension_Filters_Match_Any_Case_And_Exclude_The_Same_Way_As_A_Folder_Scan()
    {
        var c = Path.Combine(_root, "C");
        Directory.CreateDirectory(c);
        var bytes = Enumerable.Range(0, 3000).Select(i => (byte)(i % 13)).ToArray();
        File.WriteAllBytes(Path.Combine(c, "UPPER.JPG"), bytes);
        File.WriteAllBytes(Path.Combine(c, "lower.jpg"), bytes);
        File.WriteAllBytes(Path.Combine(c, "other.png"), bytes);
        var finder = await FinderAsync();
        var folders = new[] { c };

        var jpg = await finder.ScanIndexAsync(folders, new DuplicateScanOptions { MinFileSize = 100, IncludeExtensions = new HashSet<string> { "jpg" } });
        jpg.Groups.Should().ContainSingle().Which.Files.Select(f => f.Name).Should().BeEquivalentTo("UPPER.JPG", "lower.jpg");

        var noJpg = await finder.ScanIndexAsync(folders, new DuplicateScanOptions { MinFileSize = 100, ExcludeExtensions = new HashSet<string> { "jpg" } });
        noJpg.Groups.Should().BeEmpty("only other.png is left");

        var byFolderScan = await finder.ScanForDuplicatesAsync(folders, new DuplicateScanOptions { MinFileSize = 100, IncludeExtensions = new HashSet<string> { "jpg" } });
        byFolderScan.Groups.Should().ContainSingle().Which.Files.Should().HaveCount(2, "the folder scan agrees");
    }
}
