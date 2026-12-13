using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan H8 and H9: a drive of the index exported as one compressed catalog file (imported in Search, searched
/// read-only by the MCP server) or as a streamed CSV; pictures counted per year. Everything happens in temporary
/// folders: a temporary index file and a temporary catalog folder, never the user's.
/// </summary>
[Collection("NexusEngine")]
public sealed class CatalogExportTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-export-" + Guid.NewGuid().ToString("N"));

    public CatalogExportTests()
    {
        Directory.CreateDirectory(Path.Combine(Data, "Photos", "2019"));
        File.WriteAllBytes(Path.Combine(Data, "Photos", "2019", "beach.jpg"), new byte[3000]);
        File.WriteAllBytes(Path.Combine(Data, "Photos", "2019", "sunset, evening.jpg"), new byte[1200]);
        File.WriteAllBytes(Path.Combine(Data, "Photos", "old.png"), new byte[500]);
        File.WriteAllText(Path.Combine(Data, "taxes 2024.pdf"), "pdf");
        var y2019 = new DateTime(2019, 7, 1, 12, 0, 0, DateTimeKind.Local);
        File.SetLastWriteTime(Path.Combine(Data, "Photos", "2019", "beach.jpg"), y2019);
        File.SetLastWriteTime(Path.Combine(Data, "Photos", "2019", "sunset, evening.jpg"), y2019.AddDays(1));
        File.SetLastWriteTime(Path.Combine(Data, "Photos", "old.png"), new DateTime(2012, 3, 1, 9, 0, 0, DateTimeKind.Local));
    }

    private string Data => Path.Combine(_root, "data");

    private string Exports => Path.Combine(_root, "exports");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private async Task<NexusIndexerService> IndexedAsync()
    {
        var index = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        index.IsAvailable.Should().BeTrue(index.UnavailableReason);
        await index.BuildIndexAsync(new[] { Data });
        return index;
    }

    private DriveCatalogService Catalogs() =>
        new(new DriveCatalogStore(null, Path.Combine(_root, "catalogs")), new FakeNoVolumes(), null);

    [Fact]
    [Trait("Category", "Backend")]
    public async Task An_Exported_Catalog_Is_Searched_Read_Only_And_Imported_After_The_Files_Are_Gone()
    {
        var index = await IndexedAsync();
        var file = Path.Combine(Exports, "data.wfscatalog");

        var done = await index.ExportCatalogAsync(Data, file, "Old laptop");

        done.Catalog.Files.Should().Be(4);
        done.Catalog.Folders.Should().Be(2);
        done.Catalog.Label.Should().Be("Old laptop");
        done.Entries.Should().Be(6);
        done.Bytes.Should().Be(new FileInfo(file).Length);
        Directory.Delete(Data, recursive: true);

        using var catalogs = Catalogs();
        var (catalog, found) = await catalogs.SearchExportedAsync(file, "beach", 10, NexusSort.Relevance);
        catalog.Label.Should().Be("Old laptop");
        found.Total.Should().Be(1);
        found.Results[0].Size.Should().Be(3000);
        found.Results[0].NotConnected.Should().BeTrue();
        Directory.Exists(Path.Combine(_root, "catalogs")).Should().BeFalse("searching an export writes nothing");

        var imported = await catalogs.ImportAsync(file);
        imported.Files.Should().Be(4);
        catalogs.Catalogs.Should().ContainSingle(c => c.Serial == imported.Serial);
        var hits = await catalogs.AddCatalogHitsAsync(new NexusSearchResult(0, 0, Array.Empty<NexusFileEntry>()), "ext:pdf", 10, NexusSort.Relevance);
        hits.Results.Should().ContainSingle(h => h.Name == "taxes 2024.pdf" && h.NotConnected && h.Catalog!.Label == "Old laptop");
        File.Exists(file).Should().BeTrue("the export is only read");

        var notCatalog = Path.Combine(Exports, "notes.wfscatalog");
        await File.WriteAllTextAsync(notCatalog, "not a catalog");
        var bad = async () => await catalogs.ImportAsync(notCatalog);
        await bad.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Not a Winhance-FS catalog*");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Csv_Export_Streams_Path_Size_Modified_And_Kind_Gzipped_On_Request()
    {
        var index = await IndexedAsync();
        var file = Path.Combine(Exports, "data.csv.gz");

        var done = await index.ExportCsvAsync(Path.Combine(Data, "Photos"), file, gzip: true);

        done.Rows.Should().Be(3);
        done.Bytes.Should().Be(new FileInfo(file).Length);
        using var reader = new StreamReader(new GZipStream(File.OpenRead(file), CompressionMode.Decompress));
        var lines = (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines[0].Should().Be("path,size,modified,kind");
        lines.Should().HaveCount(4);
        lines.Should().Contain(l => l.Contains(@"2019\beach.jpg,3000,2019-0") && l.EndsWith("Z,pictures"));
        lines.Should().Contain(l => l.Contains("\"") && l.Contains("sunset, evening.jpg\",1200,"), "a name with a comma is quoted");
        lines.Should().NotContain(l => l.Contains("taxes"), "only the folder asked for");

        var plain = await index.ExportCsvAsync(null, Path.Combine(Exports, "all.csv"), gzip: false);
        plain.Rows.Should().Be(4);
        (await File.ReadAllTextAsync(plain.File)).Should().StartWith("path,size,modified,kind\n");

        var outside = async () => await index.ExportCsvAsync(@"Z:\nowhere", Path.Combine(Exports, "z.csv"), gzip: false);
        await outside.Should().ThrowAsync<InvalidOperationException>();
        File.Exists(Path.Combine(Exports, "z.csv")).Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Pictures_Are_Counted_Per_Year_Of_Their_Modified_Time()
    {
        var index = await IndexedAsync();

        var report = await index.GetYearsAsync(null, "photos");

        report.Kinds.Should().Equal("pictures");
        report.Files.Should().Be(3);
        report.Years.Select(y => (y.Year, y.Files)).Should().Equal((2019, 2L), (2012, 1L));
        report.Years[0].LargestPath.Should().EndWith("beach.jpg");
        report.Years[0].Size.Should().Be(4200);
        var unknown = async () => await index.GetYearsAsync(null, "spaceships");
        await unknown.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Kind not understood*");

        var largest = await index.SearchAsync("kind:pictures", 1, sort: NexusSort.Size);
        largest.Results.Single().Name.Should().Be("beach.jpg");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Drive_Atlas_Exports_The_Selected_Drive_And_Search_Imports_It()
    {
        var index = await IndexedAsync();
        var atlas = new DriveAtlasViewModel(index);
        await atlas.RefreshCommand.ExecuteAsync(null);
        atlas.SelectedDrive.Should().NotBeNull();
        string? suggested = null;
        var catalogFile = Path.Combine(Exports, "atlas.wfscatalog");
        atlas.PickSaveFile = (name, _) =>
        {
            suggested = name;
            return name.EndsWith(".wfscatalog", StringComparison.Ordinal) ? catalogFile : Path.Combine(Exports, "atlas.csv.gz");
        };

        await atlas.ExportCatalogCommand.ExecuteAsync(null);
        suggested.Should().Be("data.wfscatalog");
        File.Exists(catalogFile).Should().BeTrue(atlas.Status);
        atlas.Status.Should().Contain("Exported 4 files");
        await atlas.ExportCsvCommand.ExecuteAsync(null);
        suggested.Should().Be("data.csv.gz");
        atlas.Status.Should().Contain("Exported 4 files").And.Contain("atlas.csv.gz");

        atlas.PickSaveFile = (_, _) => null;
        var before = atlas.Status;
        await atlas.ExportCatalogCommand.ExecuteAsync(null);
        atlas.Status.Should().Be(before, "a cancelled dialog does nothing");

        using var catalogs = Catalogs();
        var search = new FastSearchViewModel(index, catalogs) { PickCatalogFile = () => catalogFile };
        await search.ImportCatalogCommand.ExecuteAsync(null);
        search.StatusMessage.Should().Contain("Imported the catalog of data: 4 files");
        catalogs.Catalogs.Should().ContainSingle();
    }

    [Theory]
    [InlineData(@"D:\", "D-drive")]
    [InlineData(@"C:\Users\Me\Pictures", "Pictures")]
    [InlineData(@"\\server\share\Photos\", "Photos")]
    public void Export_Files_Are_Named_After_The_Drive_Or_Folder(string path, string expected) =>
        DriveAtlasViewModel.ExportName(path).Should().Be(expected);

    [Fact]
    public void A_Year_Report_Is_Read_From_The_Engine_Reply()
    {
        var report = NexusIndexerService.ParseYears(
            """{"ok":true,"folder":"D:\\Photos","kinds":["pictures"],"files":5,"size":900,"undated":1,"ms":3,"years":[{"year":2019,"files":4,"size":900,"largest":500,"largestPath":"D:\\Photos\\a.jpg"}]}""");
        report.Folder.Should().Be(@"D:\Photos");
        report.Undated.Should().Be(1);
        report.Years.Single().Should().Be(new NexusYearTotal(2019, 4, 900, 500, @"D:\Photos\a.jpg"));
        var failed = () => NexusIndexerService.ParseYears("""{"ok":false,"error":"No index yet"}""");
        failed.Should().Throw<InvalidOperationException>().WithMessage("No index yet");
    }

    private sealed class FakeNoVolumes : IRemovableVolumeSource
    {
        public string Fingerprint() => "none";

        public System.Collections.Generic.IReadOnlyList<RemovableVolume> GetVolumes() => Array.Empty<RemovableVolume>();
    }
}
