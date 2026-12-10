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

/// <summary>
/// Offline drive catalogs (2.1, plan Z7): a drive is catalogued when it arrives, stays searchable when it leaves, and
/// its hits are merged into name search marked "not connected". "Drives" here are temporary folders handed out by a
/// fake volume source; catalogs go to a temporary folder, never the user's.
/// </summary>
[Collection("NexusEngine")]
public sealed class DriveCatalogTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-catalog-" + Guid.NewGuid().ToString("N"));
    private readonly FakeVolumes _volumes = new();
    // A minute ahead of the real clock (whole seconds, as stored): the engine stamps a build with the real time.
    private DateTime _now = DateTime.UnixEpoch.AddSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);

    public DriveCatalogTests()
    {
        Directory.CreateDirectory(Path.Combine(Drive, "Photos", "2019"));
        File.WriteAllBytes(Path.Combine(Drive, "Photos", "2019", "beach.jpg"), new byte[3000]);
        File.WriteAllText(Path.Combine(Drive, "Photos", "2019", "beach-sunset.jpg"), "x");
        File.WriteAllText(Path.Combine(Drive, "taxes 2024.pdf"), "pdf");
    }

    private string Drive => Path.Combine(_root, "drive");

    private string Catalogs => Path.Combine(_root, "catalogs");

    private RemovableVolume Stick => new(Drive, "TEST-0001", "Backup-2", "exFAT", 64_000_000_000, 1_000);

    private static NexusSearchResult Nothing => new(0, 0, Array.Empty<NexusFileEntry>());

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

    private DriveCatalogService NewService(INexusIndexerService? main = null, IBackgroundWork? work = null) =>
        new(new DriveCatalogStore(null, Catalogs), _volumes, main, timings: DriveCatalogTimings.Default, work: work, clock: () => _now);

    private static async Task SettleAsync(DriveCatalogService service)
    {
        await service.WhenIdleAsync();
        await service.RefreshListAsync();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Is_Catalogued_When_It_Arrives_And_Stays_Searchable_When_It_Leaves()
    {
        using var service = NewService();
        service.IsAvailable.Should().BeTrue();
        _volumes.Present.Add(Stick);

        await service.CheckNowAsync();
        await SettleAsync(service);

        var catalog = service.Catalogs.Should().ContainSingle().Subject;
        catalog.Serial.Should().Be("TEST-0001");
        catalog.Label.Should().Be("Backup-2");
        catalog.Files.Should().Be(3);
        catalog.TotalBytes.Should().Be(64_000_000_000);
        catalog.ConnectedAt.Should().Be(Drive);
        File.Exists(Path.Combine(Catalogs, "TEST-0001.wfscat")).Should().BeTrue();

        // Connected: the hit opens normally.
        var here = await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance);
        here.Total.Should().Be(2);
        var first = here.Results[0];
        first.Name.Should().Be("beach.jpg");
        first.Catalog!.Connected.Should().BeTrue();
        first.NotConnected.Should().BeFalse();
        first.Missing.Should().BeFalse();
        File.Exists(first.Path).Should().BeTrue();

        // Unplugged: still found, marked not connected, with its label and when it was last seen.
        _volumes.Present.Clear();
        _now = _now.AddMinutes(5);
        await service.CheckNowAsync();
        service.Catalogs.Single().IsConnected.Should().BeFalse();
        Directory.Delete(Drive, recursive: true);

        var away = await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance);
        away.Results.Should().HaveCount(2);
        away.Results.Should().OnlyContain(e => e.NotConnected && !e.Missing);
        away.Results[0].Catalog!.Label.Should().Be("Backup-2");
        away.Results[0].Size.Should().Be(3000);
        away.Results[0].Catalog!.LastSeenUtc.Should().Be(_now.AddMinutes(-5), "seen until the last look that found it");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Drives_Are_Read_Only_When_The_Drive_List_Changes()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        _volumes.GetVolumesCalls.Should().Be(1);

        await service.CheckNowAsync();
        await service.CheckNowAsync();
        _volumes.GetVolumesCalls.Should().Be(1, "an unchanged fingerprint costs nothing");
        service.Builds.Should().Be(1);

        _volumes.Present.Clear();
        await service.CheckNowAsync();
        _volumes.GetVolumesCalls.Should().Be(2);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Plugged_In_Again_Is_Catalogued_Again_Only_When_Its_Catalog_Is_Old()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(1);

        // Out and back in a minute later (the catalog's build time is real time; the clock follows it).
        _now = service.Catalogs.Single().BuiltUtc.AddMinutes(1);
        _volumes.Present.Clear();
        await service.CheckNowAsync();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(1, "a catalog a minute old is kept");

        File.WriteAllText(Path.Combine(Drive, "new file.txt"), "n");
        _now = service.Catalogs.Single().BuiltUtc + DriveCatalogTimings.Default.RebuildAfter;
        _volumes.Present.Clear();
        await service.CheckNowAsync();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(2);
        service.Catalogs.Single().Files.Should().Be(4);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_That_Stays_Plugged_In_Is_Refreshed_Now_And_Then()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);

        _now = service.Catalogs.Single().BuiltUtc + DriveCatalogTimings.Default.RefreshWhileConnected;
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(2);
        _volumes.GetVolumesCalls.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_In_The_Main_Index_Is_Not_Catalogued()
    {
        var main = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        await main.BuildIndexAsync(new[] { Drive });
        using var service = NewService(main);
        _volumes.Present.Add(Stick);

        await service.CheckNowAsync();
        await SettleAsync(service);

        service.Builds.Should().Be(0);
        service.Catalogs.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Removed_Before_Its_Turn_Is_Not_Catalogued()
    {
        var work = new BackgroundWork();
        work.Pause();
        using var service = NewService(work: work);
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync(); // queued, held by Pause

        _volumes.Present.Clear();
        await service.CheckNowAsync();
        work.Resume();
        await SettleAsync(service);

        service.Builds.Should().Be(0);
        service.Catalogs.Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Forget_Removes_The_Catalog_And_Nothing_On_The_Drive()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);

        (await service.ForgetAsync("TEST-0001")).Should().BeTrue();

        service.Catalogs.Should().BeEmpty();
        (await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance)).Results.Should().BeEmpty();
        File.Exists(Path.Combine(Drive, "Photos", "2019", "beach.jpg")).Should().BeTrue();
        Directory.EnumerateFiles(Catalogs).Should().BeEmpty();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Search_Without_The_Background_Check_Looks_At_The_Drives_Itself()
    {
        // The MCP server never runs the check: connected drives are looked up when it searches.
        using (var app = NewService())
        {
            _volumes.Present.Add(Stick);
            await app.CheckNowAsync();
            await SettleAsync(app);
        }

        using var mcp = NewService();
        var here = await mcp.AddCatalogHitsAsync(Nothing, "taxes", 10, NexusSort.Relevance);
        here.Results.Should().ContainSingle().Which.NotConnected.Should().BeFalse();

        _volumes.Present.Clear();
        var away = await mcp.AddCatalogHitsAsync(Nothing, "taxes", 10, NexusSort.Relevance);
        away.Results.Should().ContainSingle().Which.NotConnected.Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void Merge_Orders_By_Rank_With_The_Main_Index_First_On_Ties()
    {
        static NexusFileEntry E(string name, ulong? rank, bool catalog = false) => new()
        {
            Name = name,
            Path = @"C:\" + name,
            Rank = rank,
            Catalog = catalog ? new DriveCatalogSource("S", "L", DateTime.UtcNow, false) : null,
        };

        var main = new NexusSearchResult(10, 3, new[] { E("a", 1), E("c", 5), E("e", 9) });
        var cat = new NexusSearchResult(7, 4, new[] { E("b", 1, true), E("d", 6, true) });

        var merged = DriveCatalogStore.Merge(main, cat, 4);

        merged.Results.Select(e => e.Name).Should().Equal("a", "b", "c", "d");
        merged.Total.Should().Be(17);
        merged.Milliseconds.Should().Be(4);
        DriveCatalogStore.Merge(main, Nothing, 50).Should().BeSameAs(main);

        // An older engine without ranks: main results stay first.
        var old = new NexusSearchResult(1, 0, new[] { E("x", null) });
        DriveCatalogStore.Merge(old, cat, 10).Results.Select(e => e.Name).Should().Equal("x", "b", "d");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void Mark_Gives_Connected_Drives_Their_Current_Path()
    {
        var source = new DriveCatalogSource("AAAA-0001", "Stick", DateTime.UtcNow, false) { CatalogRoot = @"E:\" };
        var hits = new[]
        {
            new NexusFileEntry { Name = "a.txt", Path = @"E:\docs\a.txt", Folder = @"E:\docs", Catalog = source },
            new NexusFileEntry { Name = "b.txt", Path = @"E:\b.txt", Folder = @"E:\", Catalog = source },
            new NexusFileEntry { Name = "main.txt", Path = @"C:\main.txt" },
        };

        var back = DriveCatalogStore.Mark(hits, new Dictionary<string, string> { ["aaaa-0001"] = @"F:\" }, p => p == @"F:\docs\a.txt");
        back[0].Path.Should().Be(@"F:\docs\a.txt");
        back[0].Folder.Should().Be(@"F:\docs");
        back[0].Catalog!.Connected.Should().BeTrue();
        back[0].Missing.Should().BeFalse();
        back[1].Path.Should().Be(@"F:\b.txt");
        back[1].Folder.Should().Be(@"F:\");
        back[1].Missing.Should().BeTrue("connected, but the file is gone");
        back[2].Should().BeSameAs(hits[2]);

        var away = DriveCatalogStore.Mark(hits, new Dictionary<string, string>(), _ => throw new InvalidOperationException("never looks at an absent drive"));
        away[0].Path.Should().Be(@"E:\docs\a.txt");
        away[0].NotConnected.Should().BeTrue();
        away[0].Missing.Should().BeFalse();

        DriveCatalogStore.Rebase(@"E:\x", @"E:\", @"E:\").Should().Be(@"E:\x");
        DriveCatalogStore.Rebase(@"D:\Data2\x", @"D:\Data", @"G:\").Should().Be(@"D:\Data2\x", "only whole folder names");
        DriveCatalogStore.Rebase(@"D:\Data\x", @"D:\Data", @"G:\").Should().Be(@"G:\x");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void The_System_Volume_Source_Never_Lists_The_System_Drive()
    {
        var source = new SystemRemovableVolumeSource();
        source.Fingerprint().Should().MatchRegex("^[0-9A-F]{8}");
        var system = Path.GetPathRoot(Environment.SystemDirectory);
        source.GetVolumes().Should().NotContain(v => string.Equals(v.Root, system, StringComparison.OrdinalIgnoreCase));
        SystemRemovableVolumeSource.FormatSerial(0x1A2B3C4D).Should().Be("1A2B-3C4D");
        SystemRemovableVolumeSource.FormatSerial(0x00000A0B).Should().Be("0000-0A0B");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void NeedsBuild_When_There_Is_No_Catalog_Or_It_Is_Old()
    {
        var now = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        var catalog = new DriveCatalog("S", "L", @"E:\", "FAT32", 0, 0, 1, 1, now.AddMinutes(-5), now, "scan");
        DriveCatalogService.NeedsBuild(null, now, TimeSpan.FromMinutes(10)).Should().BeTrue();
        DriveCatalogService.NeedsBuild(catalog, now, TimeSpan.FromMinutes(10)).Should().BeFalse();
        DriveCatalogService.NeedsBuild(catalog, now, TimeSpan.FromMinutes(5)).Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SearchTab_Shows_Files_On_A_Drive_That_Is_Not_Connected()
    {
        var main = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        var other = Path.Combine(_root, "pc");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "beach notes.txt"), "n");
        await main.BuildIndexAsync(new[] { other });
        using var service = NewService(main);
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        _volumes.Present.Clear();
        await service.CheckNowAsync();

        var vm = new FastSearchViewModel(main, service);
        await vm.EnsureLoadedAsync();
        vm.HasCatalogs.Should().BeTrue();
        vm.CatalogedDrives.Should().ContainSingle().Which.Name.Should().Be("Backup-2");
        vm.CatalogedDrives[0].IsAway.Should().BeTrue();

        vm.Query = "beach";
        await vm.SearchNowCommand.ExecuteAsync(null);

        vm.Results.Select(r => r.Name).Should().BeEquivalentTo("beach.jpg", "beach-sunset.jpg", "beach notes.txt");
        vm.Results[0].Name.Should().Be("beach.jpg", "exact name first, from whichever drive");
        var offline = vm.Results.Single(r => r.Name == "beach.jpg");
        offline.OpenablePath.Should().BeNull();
        offline.DriveNote.Should().Contain("Backup-2").And.Contain("not connected").And.Contain("last seen");
        offline.Opacity.Should().BeLessThan(1);
        var local = vm.Results.Single(r => r.Name == "beach notes.txt");
        local.OpenablePath.Should().NotBeNull();
        local.HasDriveNote.Should().BeFalse();
        vm.ResultSummary.Should().Contain("2 on drives not connected");

        vm.OpenItemCommand.Execute(offline);
        vm.StatusMessage.Should().Contain("not connected").And.Contain("Plug it in");

        await vm.ForgetCatalogCommand.ExecuteAsync(vm.CatalogedDrives[0]);
        vm.HasCatalogs.Should().BeFalse();
        vm.Results.Select(r => r.Name).Should().Equal("beach notes.txt");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public void The_System_Volume_Source_Notices_A_Fixed_Drive_Swapped_At_The_Same_Letter()
    {
        // Fixed drives are named by their volume (from the mount list, the disk is not read), so a different
        // external disk at the same letter changes the fingerprint. The system drive is a fixed drive.
        new SystemRemovableVolumeSource().Fingerprint().Should().Contain("Volume{");
        var system = Path.GetPathRoot(Environment.SystemDirectory)!;
        SystemRemovableVolumeSource.VolumeName(system).Should().StartWith(@"\\?\Volume{");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task The_Last_Change_Announced_After_A_Build_Shows_The_Drive_No_Longer_Being_Catalogued()
    {
        using var service = NewService();
        var building = new List<bool>();
        service.CatalogsChanged += (_, _) => building.Add(service.Catalogs.Any(c => c.IsBuilding));
        _volumes.Present.Add(Stick);

        await service.CheckNowAsync();
        await service.WhenIdleAsync();

        service.Builds.Should().Be(1);
        building.Should().NotBeEmpty();
        building[^1].Should().BeFalse("listeners must not be left showing a finished build as running");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Failed_First_Build_Is_Tried_Again_While_The_Drive_Stays_Plugged_In()
    {
        var blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "a file where the catalog folder should be");
        using var service = new DriveCatalogService(new DriveCatalogStore(null, Path.Combine(blocked, "catalogs")), _volumes, timings: DriveCatalogTimings.Default, clock: () => _now);
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(0);

        File.Delete(blocked); // the folder can be written again
        _now = _now.AddMinutes(1);
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(0, "not tried again at once");

        _now = _now + DriveCatalogTimings.Default.RebuildAfter;
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(1);
        service.Catalogs.Should().ContainSingle().Which.Serial.Should().Be("TEST-0001");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Swapped_In_At_The_Same_Letter_Does_Not_Open_The_Other_Drives_Files()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);

        // Another card in the same reader before the next look at the drives.
        _volumes.Present.Clear();
        _volumes.Present.Add(Stick with { Serial = "TEST-0002", Label = "Other card" });

        var found = await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance);
        found.Results.Should().HaveCount(2).And.OnlyContain(e => e.NotConnected);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Added_To_The_Main_Index_Is_Left_Out_At_Once()
    {
        var main = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        var other = Path.Combine(_root, "pc");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "notes.txt"), "n");
        await main.BuildIndexAsync(new[] { other });
        using var service = NewService(main);
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(1);

        await main.BuildIndexAsync(new[] { other, Drive });

        (await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance)).Results.Should().BeEmpty(
            "the main index has these files now; the catalog would list them twice");
        _now = service.Catalogs.Single().BuiltUtc + DriveCatalogTimings.Default.RefreshWhileConnected;
        await service.CheckNowAsync();
        await SettleAsync(service);
        service.Builds.Should().Be(1, "a drive in the main index is not catalogued again");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Back_Under_Another_Letter_Is_Announced()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        var announced = 0;
        service.CatalogsChanged += (_, _) => announced++;

        var elsewhere = Path.Combine(_root, "F-drive");
        _volumes.Present.Clear();
        _volumes.Present.Add(Stick with { Root = elsewhere });
        await service.CheckNowAsync();

        announced.Should().BeGreaterThan(0, "search rows must follow the drive to its new place");
        service.Catalogs.Single().ConnectedAt.Should().Be(elsewhere);
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_Drive_Dropped_From_The_Main_Index_Is_Searched_Again_At_Once()
    {
        using (var app = NewService())
        {
            _volumes.Present.Add(Stick);
            await app.CheckNowAsync();
            await SettleAsync(app);
        }

        var main = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        var other = Path.Combine(_root, "pc");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "notes.txt"), "n");
        await main.BuildIndexAsync(new[] { other, Drive });
        using var service = NewService(main);
        await service.CheckNowAsync(); // the stick is in the main index: its catalog is left out
        (await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance)).Results.Should().BeEmpty();

        await main.BuildIndexAsync(new[] { other });

        (await service.AddCatalogHitsAsync(Nothing, "beach", 50, NexusSort.Relevance)).Results.Should().HaveCount(2,
            "the main index no longer has these files");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Search_Without_The_Background_Check_Finds_A_Catalog_Made_After_Its_First_Search()
    {
        using var mcp = NewService();
        (await mcp.AddCatalogHitsAsync(Nothing, "taxes", 10, NexusSort.Relevance)).Results.Should().BeEmpty();

        using (var app = NewService())
        {
            _volumes.Present.Add(Stick);
            await app.CheckNowAsync();
            await SettleAsync(app);
        }

        (await mcp.AddCatalogHitsAsync(Nothing, "taxes", 10, NexusSort.Relevance)).Results.Should().ContainSingle();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task Shutdown_Does_Not_Wait_For_A_Stalled_Last_Seen_Write()
    {
        using var service = NewService();
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        using var stalled = new ManualResetEventSlim(false);
        service.TouchStore = (_, _, _) => stalled.Wait(TimeSpan.FromSeconds(30));

        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var stop = service.StopAsync(timeout.Token);
        var first = await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(10)));
        stalled.Set();

        first.Should().BeSameAs(stop, "the host's stop timeout ends the wait for the last-seen write");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SearchTab_Asks_Both_Sources_In_The_Same_Order()
    {
        FastSearchViewModel? vm = null;
        var engine = new Mock<INexusIndexerService>();
        engine.Setup(e => e.IsAvailable).Returns(true);
        engine.Setup(e => e.HasIndex).Returns(true);
        engine.Setup(e => e.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<NexusSort>()))
            .Returns(() =>
            {
                vm!.SelectedSort = FastSearchViewModel.SortChoices[1]; // the user picks "Largest first" meanwhile
                return Task.FromResult(Nothing);
            });
        var asked = new List<NexusSort>();
        var catalogs = new Mock<IDriveCatalogService>();
        catalogs.Setup(c => c.IsAvailable).Returns(true);
        catalogs.Setup(c => c.AddCatalogHitsAsync(It.IsAny<NexusSearchResult>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<NexusSort>(), It.IsAny<CancellationToken>()))
            .Returns((NexusSearchResult main, string _, int _, NexusSort sort, CancellationToken _) =>
            {
                asked.Add(sort);
                return Task.FromResult(main);
            });
        vm = new FastSearchViewModel(engine.Object, catalogs.Object) { HasCatalogs = true };

        vm.Query = "beach";
        await vm.SearchNowCommand.ExecuteAsync(null);

        asked.Should().NotBeEmpty();
        asked[0].Should().Be(NexusSort.Relevance, "the catalogs are asked in the order the main index was asked in");
    }

    private static NexusSearchResult OneCatalogHit(bool connected) => new(1, 1, new[]
    {
        new NexusFileEntry
        {
            Path = @"E:\beach.jpg", Name = "beach.jpg", Folder = @"E:\", Size = 10,
            Catalog = new DriveCatalogSource("TEST-0001", "Backup-2", DateTime.UtcNow, connected),
        },
    });

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SearchTab_Clears_Its_Rows_When_No_Search_Source_Is_Left()
    {
        var engine = new Mock<INexusIndexerService>();
        engine.Setup(e => e.IsAvailable).Returns(true);
        engine.Setup(e => e.HasIndex).Returns(false);
        engine.Setup(e => e.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<NexusSort>())).ReturnsAsync(Nothing);
        var catalogs = new Mock<IDriveCatalogService>();
        catalogs.Setup(c => c.IsAvailable).Returns(true);
        catalogs.Setup(c => c.AddCatalogHitsAsync(It.IsAny<NexusSearchResult>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<NexusSort>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OneCatalogHit(connected: false));
        var vm = new FastSearchViewModel(engine.Object, catalogs.Object) { HasCatalogs = true };
        vm.Query = "beach";
        await vm.SearchNowCommand.ExecuteAsync(null);
        vm.Results.Should().ContainSingle();

        vm.HasCatalogs = false; // the last catalog was forgotten; there is no main index
        await vm.SearchNowCommand.ExecuteAsync(null);

        vm.Results.Should().BeEmpty();
        vm.SelectedResult.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SearchTab_A_Search_Running_When_A_Drive_Comes_Back_Does_Not_Show_It_As_Away()
    {
        var engine = new Mock<INexusIndexerService>();
        engine.Setup(e => e.IsAvailable).Returns(true);
        engine.Setup(e => e.HasIndex).Returns(true);
        engine.Setup(e => e.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<NexusSort>())).ReturnsAsync(Nothing);
        var connected = false;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drive = new DriveCatalog("TEST-0001", "Backup-2", @"E:\", "exFAT", 0, 0, 3, 2, DateTime.UtcNow, DateTime.UtcNow, "scan");
        var catalogs = new Mock<IDriveCatalogService>();
        catalogs.Setup(c => c.IsAvailable).Returns(true);
        catalogs.Setup(c => c.Catalogs).Returns(() => new[] { connected ? drive with { ConnectedAt = @"E:\" } : drive });
        catalogs.Setup(c => c.AddCatalogHitsAsync(It.IsAny<NexusSearchResult>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<NexusSort>(), It.IsAny<CancellationToken>()))
            .Returns(async (NexusSearchResult main, string query, int _, NexusSort _, CancellationToken _) =>
            {
                if (query != "beach")
                {
                    return main; // the search typing started: nothing on the drives
                }

                var now = connected; // the drive as it was when this search looked
                await release.Task;
                return OneCatalogHit(now);
            });
        var vm = new FastSearchViewModel(engine.Object, catalogs.Object);
        catalogs.Raise(c => c.CatalogsChanged += null, EventArgs.Empty); // the list as it is now: the drive is away
        vm.HasCatalogs.Should().BeTrue();

        vm.Query = "beach";
        await Task.Delay(400); // the search typing started is still running, no rows shown yet ...
        vm.Results.Should().BeEmpty();
        connected = true;
        catalogs.Raise(c => c.CatalogsChanged += null, EventArgs.Empty); // ... when the drive comes back
        release.SetResult();

        for (var i = 0; i < 100 && vm.Results.SingleOrDefault()?.OpenablePath == null; i++)
        {
            await Task.Delay(20);
        }

        vm.Results.Should().ContainSingle().Which.OpenablePath.Should().NotBeNull("the drive is connected");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task SearchTab_Results_Follow_A_Drive_That_Is_Plugged_In_Again()
    {
        var main = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        using var service = NewService(main);
        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();
        await SettleAsync(service);
        _volumes.Present.Clear();
        await service.CheckNowAsync();

        var vm = new FastSearchViewModel(main, service);
        await vm.EnsureLoadedAsync();
        vm.Query = "beach";
        await vm.SearchNowCommand.ExecuteAsync(null);
        await Task.Delay(500); // the search typing started is over too
        vm.Results.Single(r => r.Name == "beach.jpg").OpenablePath.Should().BeNull();

        _volumes.Present.Add(Stick);
        await service.CheckNowAsync();

        for (var i = 0; i < 100 && vm.Results.SingleOrDefault(r => r.Name == "beach.jpg")?.OpenablePath == null; i++)
        {
            await Task.Delay(50);
        }

        vm.Results.Single(r => r.Name == "beach.jpg").OpenablePath.Should().NotBeNull("its drive is connected again");
    }

    private sealed class FakeVolumes : IRemovableVolumeSource
    {
        public List<RemovableVolume> Present { get; } = new();

        public int GetVolumesCalls { get; private set; }

        public string Fingerprint() => string.Join("|", Present.Select(v => v.Root + "#" + v.Serial));

        public IReadOnlyList<RemovableVolume> GetVolumes()
        {
            GetVolumesCalls++;
            return Present.ToList();
        }
    }
}
