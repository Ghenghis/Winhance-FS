using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Winhance.Tests.FileManager;

/// <summary>Plan H12: where a file's pieces lie on the volume (read-only), from FSCTL_GET_RETRIEVAL_POINTERS.</summary>
public sealed class FileExtentReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-extents-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public FileExtentReaderTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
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
    public async Task A_Normal_File_Has_At_Least_One_Piece_On_The_Volume()
    {
        var file = Path.Combine(_root, "normal.bin");
        await File.WriteAllBytesAsync(file, new byte[1 << 20]);

        var map = await new FileExtentReader().ReadAsync(file);

        map.Path.Should().Be(file);
        map.FileSize.Should().Be(1 << 20);
        map.ClusterSize.Should().BeGreaterThan(0);
        map.VolumeClusters.Should().BeGreaterThan(0);
        map.Extents.Should().NotBeEmpty();
        map.Pieces.Should().BeGreaterThanOrEqualTo(1);
        map.Extents.Where(e => e.Lcn >= 0).Sum(e => e.Clusters * map.ClusterSize).Should().BeGreaterThanOrEqualTo(1 << 20, "the clusters hold the whole file");
        map.Note.Should().BeNull();
        _output.WriteLine($"{map.FileSystem}, SSD: {map.IsSsd}, {map.Extents.Count} run(s), {map.Pieces} piece(s)");
    }

    [Fact]
    public async Task A_File_Written_Interleaved_With_Another_Shows_Its_Pieces()
    {
        // Two files grow in turns, each write forced to disk, so the drive tends to give them clusters in turns.
        var a = Path.Combine(_root, "a.bin");
        var b = Path.Combine(_root, "b.bin");
        var chunk = new byte[64 * 1024];
        new Random(7).NextBytes(chunk);
        using (var fa = new FileStream(a, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        using (var fb = new FileStream(b, FileMode.Create, FileAccess.Write, FileShare.Read, 4096, FileOptions.WriteThrough))
        {
            for (var i = 0; i < 48; i++)
            {
                fa.Write(chunk);
                fa.Flush(flushToDisk: true);
                fb.Write(chunk);
                fb.Flush(flushToDisk: true);
            }
        }

        var map = await new FileExtentReader().ReadAsync(a);

        map.Pieces.Should().BeGreaterThanOrEqualTo(1);
        if (map.Pieces == 1)
        {
            // Some drives place each file in one run however it is written (delayed allocation): nothing more to see.
            _output.WriteLine($"Skipped: {map.FileSystem} kept the file in one piece (SSD: {map.IsSsd}).");
            return;
        }

        map.Pieces.Should().BeGreaterThan(1);
        var vm = new AtlasPiecesViewModel(null);
        vm.Show(map);
        vm.Pieces.Should().HaveCount(map.Pieces);
        vm.Summary.Should().Contain($"{map.Pieces} pieces");
        _output.WriteLine($"{map.Pieces} pieces in {map.Extents.Count} runs on {map.FileSystem}");
    }

    [Fact]
    public async Task A_Missing_File_Says_So()
    {
        var act = () => new FileExtentReader().ReadAsync(Path.Combine(_root, "gone.bin"));

        await act.Should().ThrowAsync<FileNotFoundException>();
    }

    [Fact]
    public void Runs_That_Follow_Each_Other_Are_One_Piece_And_Holes_Are_Not_Counted()
    {
        var extents = new[]
        {
            new FileExtent(0, 100, 10),
            new FileExtent(10, 110, 5), // follows on: same piece
            new FileExtent(15, -1, 8),  // a hole (sparse or compressed)
            new FileExtent(23, 500, 2),
            new FileExtent(25, 50, 1),
        };

        FileExtentReader.Pieces(extents).Should().Be(3);
        AtlasPiecesViewModel.Merged(extents).Should().Equal((100L, 15L), (500L, 2L), (50L, 1L));
    }

    [Fact]
    public void The_Strip_Marks_Where_The_Pieces_Lie_On_The_Volume()
    {
        var map = new FileExtentMap(@"C:\f.bin", 4096 * 30, 4096, 1000, "NTFS", false, new[] { new FileExtent(0, 0, 10), new FileExtent(10, 500, 10), new FileExtent(20, 990, 10) }, 3, null);

        var strip = AtlasPiecesViewModel.StripOf(map, 10);

        strip.Sum(p => p.Share).Should().BeApproximately(1.0, 1e-9);
        strip.Select(p => Math.Round(p.Share * 10)).Should().Equal(1, 4, 1, 3, 1);
        strip[0].Name.Should().Be("part of the file");
        strip[1].Name.Should().Be("other data or free space");

        var vm = new AtlasPiecesViewModel(null);
        vm.Show(map);
        vm.Summary.Should().Be("In 3 pieces: fragmented");
        vm.Detail.Should().Contain("hard disk");
        vm.Pieces[1].Text.Should().Contain("Piece 2");
    }
}
