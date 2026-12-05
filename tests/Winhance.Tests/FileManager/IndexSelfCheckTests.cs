using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// 2.0 (plan B8, Z4): the saved file-name index checks and repairs itself. Runs the real engine on a temporary
/// folder and a temporary index file; the user's index is never touched.
/// </summary>
[Collection("NexusEngine")]
public sealed class IndexSelfCheckTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-selfcheck-" + Guid.NewGuid().ToString("N"));

    public IndexSelfCheckTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "Docs"));
        File.WriteAllText(Path.Combine(_root, "Docs", "Tax Return 2024.pdf"), "pdf");
        File.WriteAllText(Path.Combine(_root, "Docs", "notes.txt"), "notes");
    }

    private string IndexFile => Path.Combine(_root, "index", "search-index.bin");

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

    private async Task<byte[]> SavedIndexAsync()
    {
        var builder = new NexusIndexerService(null, IndexFile);
        await builder.BuildIndexAsync(new[] { Path.Combine(_root, "Docs") });
        return await File.ReadAllBytesAsync(IndexFile);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Damaged_Index_Is_Set_Aside_And_Built_Again_In_The_Background()
    {
        var good = await SavedIndexAsync();
        var bad = good.ToArray();
        var at = bad.Length - 30; // inside the last entry: the file still reads, only the checksum knows
        bad[at] ^= 0x20;
        await File.WriteAllBytesAsync(IndexFile, bad);
        var service = new NexusIndexerService(null, IndexFile) { RepairDamagedIndex = true };
        var changed = 0;
        service.IndexChanged += (_, _) => changed++;

        var loaded = await service.LoadSavedIndexAsync();

        loaded.Should().BeNull("the damaged file is not used");
        service.RepairNote.Should().Contain("damaged").And.Contain("built again");
        File.ReadAllBytes(IndexFile + ".damaged").Should().Equal(bad, "the damaged file is kept aside");
        await service.RepairBuild!;
        service.HasIndex.Should().BeTrue();
        service.RepairNote.Should().BeNull();
        changed.Should().BeGreaterThan(0);
        (await service.SearchAsync("tax")).Results.Select(e => e.Name).Should().Contain("Tax Return 2024.pdf");
        File.Exists(IndexFile).Should().BeTrue("the rebuilt index is saved");
        (await new NexusIndexerService(null, IndexFile).LoadSavedIndexAsync()).Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Reader_Only_Process_Leaves_A_Damaged_Index_Alone()
    {
        var good = await SavedIndexAsync();
        await File.WriteAllBytesAsync(IndexFile, good.Take(good.Length / 2).ToArray());
        var mcp = new NexusIndexerService(null, IndexFile); // like the MCP server: RepairDamagedIndex off

        (await mcp.LoadSavedIndexAsync()).Should().BeNull();

        mcp.RepairNote.Should().BeNull();
        mcp.RepairBuild.Should().BeNull();
        File.Exists(IndexFile).Should().BeTrue();
        File.Exists(IndexFile + ".damaged").Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Half_Written_Files_From_A_Save_That_Never_Finished_Are_Removed_At_Start()
    {
        await SavedIndexAsync();
        var leftover = Path.Combine(_root, "index", "search-index.99999.tmp");
        await File.WriteAllBytesAsync(leftover, new byte[4096]);
        var service = new NexusIndexerService(null, IndexFile) { RepairDamagedIndex = true };
        var guard = new SearchIndexGuard(service, null, TimeSpan.Zero);

        await guard.StartAsync(default);
        await guard.Run!;

        File.Exists(leftover).Should().BeFalse();
        service.HasIndex.Should().BeTrue("the start-up check loads the index, so search is ready at once");
        service.RepairNote.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Loads_Asked_For_At_The_Same_Time_Share_One_Read()
    {
        await SavedIndexAsync();
        var service = new NexusIndexerService(null, IndexFile) { RepairDamagedIndex = true };
        var changed = 0;
        service.IndexChanged += (_, _) => changed++;

        var both = await Task.WhenAll(service.LoadSavedIndexAsync(), service.LoadSavedIndexAsync());

        both.Should().AllSatisfy(i => i.Should().NotBeNull());
        changed.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Damaged_Content_Index_Is_Set_Aside_And_Built_Again_From_Its_Folders_At_Start()
    {
        File.WriteAllText(Path.Combine(_root, "Docs", "minutes.txt"), "The committee approved the harbour budget.");
        var file = Path.Combine(_root, "index", "content-index.bin");
        var content = new ContentSearchService(indexFilePath: file);
        (await content.BuildAsync(new[] { Path.Combine(_root, "Docs") }, ocr: false)).Ok.Should().BeTrue();
        var bad = await File.ReadAllBytesAsync(file);
        bad[bad.Length - 24] ^= 0x10; // the file still reads, only the checksum knows
        await File.WriteAllBytesAsync(file, bad);
        await File.WriteAllBytesAsync(Path.ChangeExtension(file, ".tmp"), new byte[512]);
        var names = new NexusIndexerService(null, IndexFile) { RepairDamagedIndex = true };
        var guard = new SearchIndexGuard(names, null, TimeSpan.Zero, content);

        await guard.StartAsync(default);
        await guard.Run!;

        File.ReadAllBytes(file + ".damaged").Should().Equal(bad, "the damaged file is kept aside");
        File.Exists(Path.ChangeExtension(file, ".tmp")).Should().BeFalse("a half-written file is removed");
        guard.ContentRepair.Should().NotBeNull();
        (await guard.ContentRepair!).Ok.Should().BeTrue();
        var status = await content.GetStatusAsync();
        status.Exists.Should().BeTrue();
        status.Error.Should().BeNull("the repair note goes once the index is built again");
        status.Ocr.Should().BeFalse("built the way it was built before");
        (await content.SearchAsync(new ContentSearchQuery("harbour"))).Hits.Select(h => h.Name).Should().Contain("minutes.txt");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Content_Index_Check_Without_Set_Aside_Only_Looks()
    {
        var file = Path.Combine(_root, "index", "content-index.bin");
        var content = new ContentSearchService(indexFilePath: file);
        (await content.CheckIndexAsync(setAside: true)).State.Should().Be("missing");
        (await content.BuildAsync(new[] { Path.Combine(_root, "Docs") }, ocr: false)).Ok.Should().BeTrue();
        (await content.CheckIndexAsync(setAside: true)).State.Should().Be("fine");
        var good = await File.ReadAllBytesAsync(file);
        await File.WriteAllBytesAsync(file, good.Take(good.Length / 2).ToArray());

        var check = await content.CheckIndexAsync(setAside: false); // like the MCP server

        check.IsDamaged.Should().BeTrue();
        check.Folders.Should().ContainSingle().Which.Should().EndWith("Docs");
        check.MovedTo.Should().BeNull();
        File.Exists(file).Should().BeTrue();
        (await content.GetStatusAsync()).Error.Should().Contain("damaged", "the status says what is wrong");
    }

    [Fact]
    public void Content_Check_Replies_Are_Read()
    {
        var c = ContentSearchService.ParseCheck("{\"ok\":true,\"state\":\"damaged\",\"folders\":[\"C:\\\\Docs\"],\"ocr\":false,\"tempBytesRemoved\":5,\"movedTo\":\"x.damaged\",\"error\":\"bad\"}");
        (c.State, c.IsDamaged, c.Ocr, c.TempBytesRemoved, c.MovedTo, c.Error).Should().Be(("damaged", true, false, 5L, "x.damaged", "bad"));
        c.Folders.Should().Equal(@"C:\Docs");
        ContentSearchService.ParseCheck("{\"ok\":false,\"error\":\"no\"}").Error.Should().Be("no");
        ContentSearchService.ParseCheck("nonsense").State.Should().Be("unchecked");
    }

    [Fact]
    public async Task Other_Content_Services_Do_Not_Check_By_Default()
    {
        IContentSearchService mock = new Moq.Mock<IContentSearchService> { CallBase = true }.Object;
        (await mock.CheckIndexAsync(true)).Should().Be(ContentIndexCheck.Unchecked);
    }

    [Fact]
    public void Other_Index_Services_Report_No_Repair_By_Default()
    {
        INexusIndexerService mock = new Moq.Mock<INexusIndexerService> { CallBase = true }.Object;
        mock.RepairNote.Should().BeNull();
    }
}
