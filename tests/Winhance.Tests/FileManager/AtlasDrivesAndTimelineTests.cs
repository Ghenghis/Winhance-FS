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

/// <summary>Plan H4 (all drives side by side with the week's growth) and H7 (where space went, per week and kind).</summary>
public sealed class AtlasDrivesAndTimelineTests : IDisposable
{
    private const long GB = 1L << 30;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-atlas-h-" + Guid.NewGuid().ToString("N"));

    public AtlasDrivesAndTimelineTests() => Directory.CreateDirectory(_root);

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

    // ---- H4 ----

    [Fact]
    public async Task Every_Drive_Is_Listed_Fullest_First_With_Its_Growth_Since_Last_Week()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var clock = now.AddDays(-8);
        var drives = new List<DriveNow>
        {
            new(@"C:\", "Windows", false, 100 * GB, 500 * GB, @"C:\|AAAA"),
            new(@"D:\", "Data", false, 900 * GB, 1000 * GB, @"D:\|BBBB"),
            new(@"E:\", "USB", true, 10 * GB, 64 * GB, @"E:\|CCCC"),
        };
        var path = Path.Combine(_root, "drive-weeks.json");
        var service = new DriveDashboardService(null, path, () => drives, () => clock);

        var first = await service.ReadAsync();
        first.Should().OnlyContain(d => d.Grown == null, "there is no earlier reading on the first day");

        // A week and a day later: C: used 20 GB more, D: held, the USB stick (removable, not indexed) is fuller.
        clock = now;
        drives[0] = drives[0] with { Free = 80 * GB };
        drives[2] = drives[2] with { Free = 4 * GB };
        var later = await service.ReadAsync();

        later.Select(d => d.Root).Should().Equal(@"E:\", @"C:\", @"D:\");
        later[1].Grown.Should().Be(20 * GB);
        later[1].SinceUtc.Should().Be(now.AddDays(-8));
        later[2].Grown.Should().Be(0);
        later[0].Removable.Should().BeTrue();
        later[0].Grown.Should().Be(6 * GB);

        var rows = later.Select(d => new DashboardDriveRow(d, d.Root == @"D:\")).ToList();
        rows[1].GrowthText.Should().StartWith("+20 GB since ");
        rows[1].IsGrowing.Should().BeTrue();
        rows[2].GrowthText.Should().StartWith("held since ");
        rows[0].IndexedText.Should().Contain("not indexed");
        rows[2].IndexedText.Should().StartWith("indexed");
        AtlasDashboardViewModel.SummaryOf(later).Should().Contain("Fullest: E:").And.Contain("Grew most since last week: C: +20 GB");

        // The history is a small file, kept with the safe settings writer.
        DriveWeekHistory.Load(path).Drives.Keys.Should().BeEquivalentTo(@"C:\|AAAA", @"D:\|BBBB", @"E:\|CCCC");
    }

    [Fact]
    public async Task Space_Watch_Readings_Of_A_Fixed_Drive_Count_Too_And_A_Different_Stick_Keeps_Its_Own_History()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var watch = new Dictionary<string, IReadOnlyList<SpaceSample>>
        {
            [@"C:\"] = new[] { new SpaceSample(now.AddDays(-7), 120 * GB, 500 * GB) },
        };
        var drives = new List<DriveNow>
        {
            new(@"C:\", "", false, 100 * GB, 500 * GB, @"C:\|AAAA"),
            new(@"E:\", "", true, 10 * GB, 64 * GB, @"E:\|NEW1"),
        };
        var path = Path.Combine(_root, "weeks.json");
        var old = new DriveWeekHistory();
        old.Add(@"E:\|OLD0", new SpaceSample(now.AddDays(-7), 60 * GB, 64 * GB));
        old.Save(path);
        var service = new DriveDashboardService(null, path, () => drives, () => now, _ => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>(watch));

        var result = await service.ReadAsync();

        result.Single(d => d.Root == @"C:\").Grown.Should().Be(20 * GB, "Space watch read C: a week ago");
        result.Single(d => d.Root == @"E:\").Grown.Should().BeNull("another stick had that letter a week ago");
    }

    [Fact]
    public void Readings_Are_Kept_Daily_For_Two_Weeks_Then_Weekly_For_A_Year()
    {
        var now = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        var times = Enumerable.Range(0, 500).SelectMany(d => new[] { now.AddDays(-d).AddHours(-1), now.AddDays(-d).AddHours(-3) }).ToList();

        var kept = ReadingWindow.Thin(times, t => t, now);

        kept.Should().BeInAscendingOrder();
        kept.Count(t => now - t <= ReadingWindow.DailyFor).Should().BeInRange(15, 16, "one a day for two weeks");
        kept.Where(t => now - t > ReadingWindow.DailyFor).GroupBy(ReadingWindow.WeekStart).Should().OnlyContain(g => g.Count() == 1);
        kept.Min().Should().BeOnOrAfter(now - ReadingWindow.KeepFor);
        ReadingWindow.WeekStart(new DateTime(2026, 12, 13, 8, 0, 0, DateTimeKind.Utc)).Should().Be(new DateTime(2026, 12, 7, 0, 0, 0, DateTimeKind.Utc), "weeks start on Monday");
    }

    // ---- H7 ----

    private static SpaceSnapshot Snapshot(DateTime t, long downloads, long video, long documents, long profile)
    {
        var s = new SpaceSnapshot(t);
        s.Kinds[@"C:\"] = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase)
        {
            ["video"] = (video, 10),
            ["documents"] = (documents, 100),
        };
        s.Folders[@"C:\Users\me\Downloads"] = downloads;
        s.Folders[@"C:\Users\me"] = profile;
        s.Folders[@"C:\"] = profile + (100 * GB);
        return s;
    }

    [Fact]
    public async Task Seeded_Readings_Say_Downloads_Grew_40_GB_This_Month_With_The_Files()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var path = Path.Combine(_root, "space-timeline.json");
        var store = new SpaceTimelineStore();
        store.Add(Snapshot(now.AddDays(-35), 10 * GB, 50 * GB, 5 * GB, 100 * GB));
        store.Add(Snapshot(now.AddDays(-20), 22 * GB, 60 * GB, 5 * GB, 112 * GB));
        store.Add(Snapshot(now.AddDays(-1), 50 * GB, 88 * GB, 6 * GB, 141 * GB));
        store.Save(path);

        var local = now.ToLocalTime();
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(false);
        index.Setup(i => i.GetActivityAsync(It.Is<NexusActivityQuery>(q => q.Under == @"C:\Users\me\Downloads"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusActivityReport(
                new[]
                {
                    new NexusActivity(local.AddDays(-2), NexusActivityKind.Created, @"C:\Users\me\Downloads\movie.mkv", null, false, 28 * GB),
                    new NexusActivity(local.AddDays(-9), NexusActivityKind.Created, @"C:\Users\me\Downloads\disk.iso", null, false, 10 * GB),
                    new NexusActivity(local.AddDays(-15), NexusActivityKind.Created, @"C:\Users\me\Downloads\setup.exe", null, false, 2 * GB),
                },
                3,
                local.AddDays(-40),
                true));
        var service = new SpaceTimelineService(index.Object, path: path, utcNow: () => now);

        var timeline = await service.ReadAsync(TimeSpan.FromDays(30));

        timeline.FromUtc.Should().Be(now.AddDays(-35));
        timeline.ToUtc.Should().Be(now.AddDays(-1));
        var downloads = timeline.Folders.Should().ContainSingle("the user folder grew mostly through Downloads").Subject;
        SpaceTimelineService.Sentence(downloads, timeline.Period).Should().Be("Downloads grew 40 GB this month");
        downloads.FilesFromActivity.Should().BeTrue();
        downloads.Files.Select(f => (f.Name, f.Grown)).Should().Equal(("movie.mkv", 28 * GB), ("disk.iso", 10 * GB), ("setup.exe", 2 * GB));

        // The view shows the same sentence and the files.
        var vm = new AtlasTimelineViewModel(service);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Folders.Single().Sentence.Should().Be("Downloads grew 40 GB this month");
        vm.Folders.Single().Files.Select(f => f.Name).Should().Equal("movie.mkv", "disk.iso", "setup.exe");
        vm.Status.Should().Contain("3 readings kept");
    }

    [Fact]
    public void Each_Week_Shows_The_Change_Per_Kind()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc); // a Saturday
        var snaps = new List<SpaceSnapshot>
        {
            Snapshot(new DateTime(2026, 11, 29, 9, 0, 0, DateTimeKind.Utc), 10 * GB, 50 * GB, 5 * GB, 100 * GB), // Sun, the week before
            Snapshot(new DateTime(2026, 12, 4, 9, 0, 0, DateTimeKind.Utc), 10 * GB, 60 * GB, 4 * GB, 100 * GB),  // Fri, last week
            Snapshot(new DateTime(2026, 12, 11, 9, 0, 0, DateTimeKind.Utc), 10 * GB, 61 * GB, 4 * GB, 100 * GB), // Fri, this week
        };

        var weeks = SpaceTimelineService.Weeks(snaps, now);

        weeks.Should().HaveCount(2);
        weeks[0].Kinds.Should().Equal(new NexusKindTotal("video", GB, 0));
        weeks[1].Kinds.Should().Equal(new NexusKindTotal("video", 10 * GB, 0), new NexusKindTotal("documents", -GB, 0));
        weeks[1].Total.Should().Be(9 * GB);
        var row = new TimelineWeekRow(weeks[1]);
        row.TotalText.Should().Be("+9 GB");
        row.Kinds.Select(k => k.Text).Should().Equal("Video +10 GB", "Documents -1 GB");
    }

    [Fact]
    public async Task A_Reading_Is_Taken_From_The_Index_At_Most_Once_Per_Period()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var downloads = Path.Combine(_root, "Downloads");
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(true);
        index.Setup(i => i.GetKindsAsync(null, 1, It.IsAny<CancellationToken>())).ReturnsAsync(new NexusKindReport(
            new[] { new NexusKindScope(@"C:\", 70, 3, new[] { new NexusKindTotal("video", 50, 1), new NexusKindTotal("music", 0, 0), new NexusKindTotal("documents", 20, 2) }, Array.Empty<NexusTypeTotal>(), 2) },
            true,
            3));
        index.Setup(i => i.GetFolderSizesAsync(null, true, SpaceTimelineService.LargestFolders, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusFolderReport(null, 70, 3, true, 1, new[] { new NexusFolderSize(@"C:\Videos", "Videos", true, 50, 1) }));
        index.Setup(i => i.GetFolderSizesAsync(downloads, false, 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusFolderReport(downloads, 5, 1, true, 1, Array.Empty<NexusFolderSize>()));
        var path = Path.Combine(_root, "timeline.json");
        var clock = now;
        var service = new SpaceTimelineService(index.Object, path: path, utcNow: () => clock, ownFolders: () => new[] { downloads });

        (await service.RecordAsync(TimeSpan.FromDays(1))).Should().BeTrue();
        (await service.RecordAsync(TimeSpan.FromDays(1))).Should().BeFalse("one a day");
        clock = now.AddDays(1).AddMinutes(1);
        (await service.RecordAsync(TimeSpan.FromDays(1))).Should().BeTrue();

        var store = SpaceTimelineStore.Load(path);
        store.Snapshots.Should().HaveCount(2);
        var s = store.Snapshots[0];
        s.Kinds[@"C:\"].Should().ContainKey("video").And.ContainKey("documents").And.NotContainKey("music");
        s.Folders.Should().Contain(@"C:\Videos", 50).And.Contain(downloads, 5);
        File.ReadAllText(path).Length.Should().BeLessThan(2000, "a reading is small");
    }

    [Fact]
    public async Task Without_Readings_The_Timeline_Says_How_It_Fills()
    {
        var service = new SpaceTimelineService(null, path: Path.Combine(_root, "none.json"));

        var timeline = await service.ReadAsync(TimeSpan.FromDays(30));

        timeline.Folders.Should().BeEmpty();
        timeline.Note.Should().Contain("No readings yet");
        SpaceTimelineService.PeriodText(TimeSpan.FromDays(7)).Should().Be("this week");
        SpaceTimelineService.PeriodText(TimeSpan.FromDays(90)).Should().Be("in the last 90 days");
    }

    // ---- Drive Atlas pages ----

    [Fact]
    public async Task The_All_Drives_Page_Loads_When_First_Shown_And_Opens_An_Indexed_Drive()
    {
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(true);
        index.Setup(i => i.GetKindsAsync(null, DriveAtlasViewModel.MaxTypes, It.IsAny<CancellationToken>())).ReturnsAsync(new NexusKindReport(
            new[] { new NexusKindScope(@"D:\", 10, 1, new[] { new NexusKindTotal("video", 10, 1) }, new[] { new NexusTypeTotal("mkv", "video", 10, 1, 10, @"D:\a.mkv", null) }, 1) },
            true,
            1));
        var dashboard = new Mock<IDriveDashboardService>();
        dashboard.Setup(d => d.ReadAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new DriveUse(@"C:\", "", false, 100, 10, null, null),
            new DriveUse(@"D:\", "", false, 100, 50, 5, DateTime.UtcNow.AddDays(-7)),
        });
        var vm = new DriveAtlasViewModel(index.Object) { Dashboard = new AtlasDashboardViewModel(dashboard.Object) };
        await vm.RefreshCommand.ExecuteAsync(null);

        vm.ShowKinds.Should().BeTrue("Kinds of file stays the first page");
        vm.ShowAllDrives = true;
        vm.Dashboard.Drives.Should().HaveCount(2, "the page read the drives when first shown");
        vm.Dashboard.Drives[0].Indexed.Should().BeFalse();
        vm.Dashboard.Drives[1].Indexed.Should().BeTrue();

        vm.Dashboard.OpenCommand.Execute(vm.Dashboard.Drives[0]);
        vm.ShowAllDrives.Should().BeTrue("a drive outside the index cannot open its kinds");
        vm.Dashboard.Summary.Should().Contain("not in the search index");

        vm.Dashboard.OpenCommand.Execute(vm.Dashboard.Drives[1]);
        vm.ShowKinds.Should().BeTrue();
        vm.SelectedDrive!.Path.Should().Be(@"D:\");
    }
}
