using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Space watch (2.1, plan Z5, H11, H7): drive forecasts, fast-growing folders, quiet notices.</summary>
public sealed class SpaceWatchTests : IDisposable
{
    private const long GB = SpaceTrend.GB;
    private const long Total = 500 * GB;
    private static readonly DateTime Start = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-spacewatch-" + Guid.NewGuid().ToString("N")[..10]);

    public SpaceWatchTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private string HistoryFile => Path.Combine(_dir, "space-history.json");

    /// <summary>A sample every 30 minutes for <paramref name="hours"/> hours; <paramref name="free"/> gives the free
    /// space at each hour from the start.</summary>
    private static List<SpaceSample> Every30Min(double hours, Func<double, double> free, long total = Total)
    {
        var list = new List<SpaceSample>();
        for (var h = 0.0; h <= hours; h += 0.5)
        {
            list.Add(new SpaceSample(Start.AddHours(h), (long)free(h), total));
        }

        return list;
    }

    // ---- Forecast ----

    [Fact]
    public void A_Drive_Whose_Free_Space_Holds_Is_Steady()
    {
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => 200 * GB + (h % 2 == 0 ? 0 : 50 * 1024 * 1024)));

        trend.State.Should().Be(SpaceTrendState.Steady);
        trend.DaysToFull.Should().BeNull();
        trend.Free.Should().BeGreaterThan(199 * GB);
        trend.Total.Should().Be(Total);
    }

    [Fact]
    public void A_Filling_Drive_Says_When_It_Is_Full()
    {
        // 10 GB a day; 60 GB free at the end; "full" on a 500 GB drive is 2 % = 10 GB, so about 5 days are left.
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => (60 + 30 - (h / 24 * 10)) * GB));

        trend.State.Should().Be(SpaceTrendState.Filling);
        trend.BytesPerDay.Should().BeApproximately(10.0 * GB, 0.2 * GB);
        trend.Floor.Should().Be(Total / 50);
        trend.DaysToFull.Should().BeApproximately(5, 0.2);
        SpaceWatchService.IsRunningOut(trend).Should().BeTrue("full within a week");
    }

    [Fact]
    public void A_Slowly_Filling_Drive_Is_Forecast_But_Not_Worth_A_Notice()
    {
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => (200 - (h / 24 * 2)) * GB));

        trend.State.Should().Be(SpaceTrendState.Filling);
        trend.DaysToFull.Should().BeApproximately((194.0 - 10) / 2, 2);
        SpaceWatchService.IsRunningOut(trend).Should().BeFalse("more than a week left");
    }

    [Fact]
    public void A_Drive_Getting_Emptier_Is_Freeing_Space()
    {
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => (100 + (h / 24 * 5)) * GB));

        trend.State.Should().Be(SpaceTrendState.Freeing);
        trend.BytesPerDay.Should().BeApproximately(-5.0 * GB, 0.2 * GB);
        trend.DaysToFull.Should().BeNull();
    }

    [Fact]
    public void A_PC_That_Runs_Eight_Hours_A_Day_Gets_A_Per_Day_Rate()
    {
        // The app runs 08:00 to 16:00; the drive fills 1 GB an hour while it runs and not at all while the PC is off.
        var samples = new List<SpaceSample>();
        double used = 0;
        for (var day = 0; day < 3; day++)
        {
            for (var h = 8.0; h <= 16; h += 0.5)
            {
                samples.Add(new SpaceSample(Start.AddDays(day).AddHours(h), (long)((300 - used) * GB), Total));
                used += h < 16 ? 0.5 : 0;
            }
        }

        var trend = SpaceTrend.Fit(@"C:\", samples);

        trend.State.Should().Be(SpaceTrendState.Filling);
        trend.BytesPerDay.Should().BeInRange(7.0 * GB, 9.5 * GB, "8 GB a calendar day, not 24 GB a running day");
    }

    [Fact]
    public void Space_Used_While_The_App_Was_Closed_Counts_As_Gradual()
    {
        // Two days of readings with a day in between when the app did not run; 12 GB went meanwhile.
        var day1 = Every30Min(10, _ => 200 * GB);
        var day3 = Every30Min(10, _ => 188 * GB).Select(s => s with { Time = s.Time.AddDays(2) });
        var trend = SpaceTrend.Fit(@"C:\", day1.Concat(day3));

        trend.State.Should().Be(SpaceTrendState.Filling, "a change across a gap is not a one-off copy");
        trend.BytesPerDay.Should().BeGreaterThan(3.0 * GB);
    }

    [Fact]
    public void A_Single_Big_Copy_Does_Not_Make_A_Steady_Drive_Look_Like_It_Is_Filling()
    {
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => (h < 40 ? 200 : 160) * GB));

        trend.State.Should().Be(SpaceTrendState.Steady, "40 GB copied once is not a trend");
        trend.Free.Should().Be(160 * GB, "the forecast starts from the space left after the copy");
    }

    [Fact]
    public void A_Single_Big_Delete_Does_Not_Hide_A_Drive_That_Keeps_Filling()
    {
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => ((h < 30 ? 100 : 150) - (h / 24 * 10)) * GB));

        trend.State.Should().Be(SpaceTrendState.Filling);
        trend.BytesPerDay.Should().BeApproximately(10.0 * GB, 0.3 * GB);
    }

    [Fact]
    public void Big_Copies_That_Keep_Coming_Are_The_Trend()
    {
        // 20 GB every day at 10:00 (a nightly backup, a recording): three steps make a pattern.
        var trend = SpaceTrend.Fit(@"C:\", Every30Min(72, h => (300 - (20 * Math.Floor((h + 14) / 24))) * GB));

        trend.State.Should().Be(SpaceTrendState.Filling);
        trend.BytesPerDay.Should().BeGreaterThan(15.0 * GB);
    }

    [Fact]
    public void A_Forecast_Waits_For_About_A_Day_Of_Readings()
    {
        SpaceTrend.Fit(@"C:\", Every30Min(6, h => (200 - h) * GB)).State.Should().Be(SpaceTrendState.Learning);
        SpaceTrend.Fit(@"C:\", Array.Empty<SpaceSample>()).State.Should().Be(SpaceTrendState.Learning);
        SpaceTrend.Fit(@"C:\", Every30Min(24, h => 200 * GB)).State.Should().Be(SpaceTrendState.Steady);
    }

    [Fact]
    public void After_A_Week_Away_The_Forecast_Uses_The_Readings_From_Before()
    {
        var before = Every30Min(48, h => (200 - (h / 24 * 4)) * GB);
        var after = Every30Min(2, h => (192 - (h / 24 * 4)) * GB).Select(s => s with { Time = s.Time.AddDays(9) });

        var trend = SpaceTrend.Fit(@"C:\", before.Concat(after));

        trend.State.Should().NotBe(SpaceTrendState.Learning);
        trend.History.Should().BeGreaterThan(TimeSpan.FromDays(9));
    }

    [Fact]
    public void A_Drive_That_Changed_Size_Starts_Its_History_Again()
    {
        var old = Every30Min(48, h => (200 - (h / 24 * 30)) * GB, total: 250 * GB);
        var now = Every30Min(4, _ => 900 * GB, total: 1000 * GB).Select(s => s with { Time = s.Time.AddDays(2).AddHours(1) });

        var trend = SpaceTrend.Fit(@"D:\", old.Concat(now));

        trend.State.Should().Be(SpaceTrendState.Learning, "the old disk's readings do not belong to the new one");
        trend.Total.Should().Be(1000 * GB);
    }

    // ---- Fast-growing folders ----

    private static NexusActivity Ev(double hoursAgo, NexusActivityKind kind, string path, long size, string? oldPath = null) =>
        new(Now.AddHours(-hoursAgo), kind, path, oldPath, false, size);

    private static readonly DateTime Now = new(2026, 12, 10, 18, 0, 0, DateTimeKind.Local);

    private static DateTime DayAgo => Now.AddDays(-1);

    [Fact]
    public void New_Files_Count_Whole_And_Changed_Files_Count_What_They_Added()
    {
        var files = FolderGrowthFinder.GrownFiles(
            new[]
            {
                Ev(48, NexusActivityKind.Modified, @"D:\VMs\disk.vhdx", 40 * GB), // size before the day
                Ev(3, NexusActivityKind.Modified, @"D:\VMs\disk.vhdx", 46 * GB),
                Ev(2, NexusActivityKind.Created, @"D:\Downloads\film.mkv", 7 * GB),
                Ev(5, NexusActivityKind.Modified, @"D:\Logs\app.txt", 1 * GB), // first seen today: grows from here
                Ev(1, NexusActivityKind.Modified, @"D:\Logs\app.txt", 3 * GB),
                Ev(1, NexusActivityKind.Modified, @"D:\Docs\same.docx", 100),
            },
            DayAgo);

        files.Select(f => (f.Path, f.Grown / GB, f.IsNew)).Should().Equal(
            (@"D:\Downloads\film.mkv", 7L, true),
            (@"D:\VMs\disk.vhdx", 6L, false),
            (@"D:\Logs\app.txt", 2L, false));
    }

    [Fact]
    public void Moves_Carry_A_File_Along_And_Deletes_Count_Against_The_Folder()
    {
        var files = FolderGrowthFinder.GrownFiles(
            new[]
            {
                Ev(40, NexusActivityKind.Created, @"D:\Old\photos.zip", 9 * GB),
                Ev(5, NexusActivityKind.Moved, @"D:\Archive\photos.zip", 9 * GB, @"D:\Old\photos.zip"), // existed before: no growth
                Ev(4, NexusActivityKind.Created, @"D:\Downloads\setup.iso", 6 * GB),
                Ev(3, NexusActivityKind.Moved, @"D:\ISOs\setup.iso", 6 * GB, @"D:\Downloads\setup.iso"), // new today: grows where it is now
                Ev(2, NexusActivityKind.Created, @"D:\Temp\build.bin", 8 * GB),
                Ev(1, NexusActivityKind.Deleted, @"D:\Temp\build.bin", 8 * GB), // came and went
                Ev(30, NexusActivityKind.Created, @"D:\Temp\old.bin", 2 * GB),
                Ev(1, NexusActivityKind.Deleted, @"D:\Temp\old.bin", 0), // had 2 GB before today
            },
            DayAgo);

        files.Should().HaveCount(2);
        files[0].Should().Be(new GrownFile(@"D:\ISOs\setup.iso", 6 * GB, 6 * GB, true));
        files[1].Should().Be(new GrownFile(@"D:\Temp\old.bin", -2 * GB, 0, false));
    }

    [Fact]
    public void The_Deepest_Folder_That_Grew_Five_GB_Is_Named_With_Its_Largest_Files()
    {
        var files = FolderGrowthFinder.GrownFiles(
            new[]
            {
                Ev(5, NexusActivityKind.Created, @"C:\Users\Me\Videos\Raw\a.mov", 4 * GB),
                Ev(4, NexusActivityKind.Created, @"C:\Users\Me\Videos\Raw\b.mov", 3 * GB),
                Ev(3, NexusActivityKind.Created, @"C:\Users\Me\Videos\Raw\c.mov", 100),
                Ev(2, NexusActivityKind.Created, @"C:\Users\Me\Documents\x.pdf", 1 * GB),
                Ev(2, NexusActivityKind.Created, @"C:\Users\Me\Pictures\p.jpg", 1 * GB),
            },
            DayAgo);

        var folders = FolderGrowthFinder.FastFolders(files);

        folders.Should().ContainSingle("Videos, Me and Users grew only by what Raw added");
        folders[0].Folder.Should().Be(@"C:\Users\Me\Videos\Raw");
        folders[0].Grown.Should().Be((7 * GB) + 100);
        folders[0].Files.Select(f => f.Name).Should().Equal("a.mov", "b.mov", "c.mov");
    }

    [Fact]
    public void A_Parent_Is_Named_Too_When_It_Grew_Five_GB_Beyond_The_Folder_Inside_It_And_Roots_Never_Are()
    {
        var files = new List<GrownFile>
        {
            new(@"D:\Downloads\Big\one.iso", 6 * GB, 6 * GB, true),
            new(@"D:\Downloads\a.zip", 3 * GB, 3 * GB, true),
            new(@"D:\Downloads\b.zip", 3 * GB, 3 * GB, true),
            new(@"E:\x\y.bin", 3 * GB, 3 * GB, true),
            new(@"E:\z\w.bin", 3 * GB, 3 * GB, true),
        };

        var folders = FolderGrowthFinder.FastFolders(files);

        folders.Select(f => (f.Folder, f.Grown / GB)).Should().Equal((@"D:\Downloads", 12L), (@"D:\Downloads\Big", 6L));
        folders.Should().NotContain(f => f.Folder == @"E:\", "a drive root is covered by its forecast");
    }

    [Fact]
    public void A_Folder_Whose_Growth_Was_Deleted_Again_Is_Not_Named()
    {
        var files = new List<GrownFile>
        {
            new(@"D:\Work\new.bin", 6 * GB, 6 * GB, true),
            new(@"D:\Work\old.bin", -4 * GB, 0, false),
        };

        FolderGrowthFinder.FastFolders(files).Should().BeEmpty("net growth is 2 GB");
    }

    [Fact]
    public void A_File_That_Shrank_Counts_Against_Its_Folder()
    {
        var files = FolderGrowthFinder.GrownFiles(
            new[]
            {
                Ev(1, NexusActivityKind.Created, @"D:\Work\new.bin", 6 * GB),
                Ev(2, NexusActivityKind.Modified, @"D:\Work\db.dat", 1 * GB),
                Ev(30, NexusActivityKind.Modified, @"D:\Work\db.dat", 8 * GB), // its size before the day
            },
            DayAgo);

        files.Should().Contain(new GrownFile(@"D:\Work\db.dat", -7 * GB, 1 * GB, false));
        FolderGrowthFinder.FastFolders(files).Should().BeEmpty("the folder shrank by 1 GB overall");
    }

    [Fact]
    public void A_File_Created_And_Renamed_In_The_Same_Second_Grows_Under_Its_New_Name()
    {
        var at = Now.AddHours(-1);
        var files = FolderGrowthFinder.GrownFiles(
            new[]
            {
                // Newest first, as the activity log gives them; both in the same second.
                new NexusActivity(at, NexusActivityKind.Renamed, @"D:\Videos\movie.iso", @"D:\Videos\movie.bin", false, 6 * GB),
                new NexusActivity(at, NexusActivityKind.Created, @"D:\Videos\movie.bin", null, false, 6 * GB),
            },
            DayAgo);

        files.Should().Equal(new GrownFile(@"D:\Videos\movie.iso", 6 * GB, 6 * GB, true));
    }

    [Fact]
    public void Nested_Named_Folders_Are_Subtracted_Once()
    {
        var files = new List<GrownFile>
        {
            new(@"C:\A\a.bin", 6 * GB, 6 * GB, true),
            new(@"C:\A\B\b.bin", 6 * GB, 6 * GB, true),
            new(@"C:\A\B\C\c.bin", 6 * GB, 6 * GB, true),
        };

        FolderGrowthFinder.FastFolders(files).Select(f => (f.Folder, f.Grown / GB)).Should().Equal(
            (@"C:\A", 18L), (@"C:\A\B", 12L), (@"C:\A\B\C", 6L));
    }

    // ---- History file ----

    [Fact]
    public void UI_Sweeps_Can_Keep_Their_Own_History_File()
    {
        var own = Path.Combine(Path.GetTempPath(), "winhance-e2e-" + Guid.NewGuid().ToString("N"), "space-history.json");
        SpaceHistory.DefaultPath.Should().EndWith(Path.Combine("Winhance", "space-history.json"));
        Environment.SetEnvironmentVariable("WINHANCE_SPACE_HISTORY", own);
        try
        {
            SpaceHistory.DefaultPath.Should().Be(own);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_SPACE_HISTORY", null);
        }
    }

    [Fact]
    public void The_History_Survives_A_Save_And_A_Load()
    {
        var history = new SpaceHistory();
        history.Add(@"C:\", new SpaceSample(Start, 100 * GB, Total)).Should().BeTrue();
        history.Add(@"C:\", new SpaceSample(Start.AddMinutes(2), 99 * GB, Total)).Should().BeFalse("a restart within minutes adds no sample");
        history.Add(@"C:\", new SpaceSample(Start.AddMinutes(30), 99 * GB, Total)).Should().BeTrue();
        history.Add(@"D:\", new SpaceSample(Start, 5 * GB, 10 * GB));
        history.MarkNotified(SpaceHistory.DriveKey(@"c:\"), Start.AddHours(1));
        history.Save(HistoryFile);

        var loaded = SpaceHistory.Load(HistoryFile);

        loaded.Drives.Keys.Should().BeEquivalentTo(@"C:\", @"D:\");
        loaded.Drives[@"C:\"].Should().Equal(new SpaceSample(Start, 100 * GB, Total), new SpaceSample(Start.AddMinutes(30), 99 * GB, Total));
        loaded.Notified[SpaceHistory.DriveKey(@"C:\")].Should().Be(Start.AddHours(1));
    }

    [Fact]
    public void A_Damaged_History_File_Falls_Back_To_The_Last_Good_Copy_Or_Starts_Empty()
    {
        var history = new SpaceHistory();
        history.Add(@"C:\", new SpaceSample(Start, 100 * GB, Total));
        history.Save(HistoryFile);
        history.Add(@"C:\", new SpaceSample(Start.AddHours(1), 90 * GB, Total));
        history.Save(HistoryFile); // the first save is now the .bak

        File.WriteAllText(HistoryFile, "{\"version\":1,\"drives\":{\"C:\\\\\":[[17");
        var restored = SpaceHistory.Load(HistoryFile);
        restored.Drives[@"C:\"].Should().ContainSingle("the last good copy holds one sample");
        File.Exists(HistoryFile + ".damaged").Should().BeTrue();

        File.WriteAllText(HistoryFile, "\0\0\0");
        File.Delete(HistoryFile + ".bak");
        SpaceHistory.Load(HistoryFile).Drives.Should().BeEmpty("nothing good is left, so the history starts again");
        SpaceHistory.Load(Path.Combine(_dir, "missing.json")).Drives.Should().BeEmpty();
    }

    [Fact]
    public void Old_Samples_And_Old_Notice_Times_Are_Dropped()
    {
        var history = new SpaceHistory();
        history.Add(@"C:\", new SpaceSample(Start, 100 * GB, Total));
        history.Add(@"C:\", new SpaceSample(Start.AddDays(29), 90 * GB, Total));
        history.Add(@"E:\", new SpaceSample(Start, 1 * GB, 2 * GB));
        history.MarkNotified("drive:C:\\", Start);

        history.Prune(Start.AddDays(31));

        history.Drives.Keys.Should().Equal(@"C:\");
        history.Drives[@"C:\"].Should().ContainSingle();
        history.Notified.Should().BeEmpty();
    }

    // ---- Notices ----

    [Fact]
    public void A_Notice_Is_Posted_At_Most_Once_A_Day_Per_Drive_Or_Folder()
    {
        var history = new SpaceHistory();
        var key = SpaceHistory.FolderKey(@"D:\Downloads\");

        history.MayNotify(key, Start).Should().BeTrue();
        history.MarkNotified(key, Start);
        history.MayNotify(SpaceHistory.FolderKey(@"d:\downloads"), Start.AddHours(23)).Should().BeFalse("the same folder, any case");
        history.MayNotify(SpaceHistory.FolderKey(@"D:\Videos"), Start.AddHours(1)).Should().BeTrue("another folder");
        history.MayNotify(key, Start.AddHours(24)).Should().BeTrue("a day later");
        history.MayNotify(key, Start.AddHours(-5)).Should().BeTrue("the clock was set back");
    }

    [Fact]
    public async Task The_Service_Forecasts_Every_Drive_Names_Fast_Folders_And_Notifies_Once_A_Day()
    {
        // Three days of history in which C: lost 10 GB a day; it has 40 GB left.
        var history = new SpaceHistory();
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        for (var h = 72.0; h >= 0.5; h -= 0.5)
        {
            history.Add(@"C:\", new SpaceSample(now.AddHours(-h), (long)((40 + (h / 24 * 10)) * GB), Total));
            history.Add(@"D:\", new SpaceSample(now.AddHours(-h), 800 * GB, 1000 * GB));
        }

        history.Save(HistoryFile);
        var localNow = now.ToLocalTime();
        var events = new[]
        {
            new NexusActivity(localNow.AddHours(-3), NexusActivityKind.Created, @"C:\Users\Me\Downloads\game.iso", null, false, 6 * GB),
            new NexusActivity(localNow.AddHours(-2), NexusActivityKind.Created, @"C:\Users\Me\Downloads\notes.txt", null, false, 1000),
        };
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.Setup(i => i.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new NexusActivityReport(events, events.Length, localNow.AddDays(-20), true));
        var posted = new List<Notice>();
        var notices = new Mock<INoticeService>();
        notices.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(posted.Add);
        var clock = now;
        var watch = new SpaceWatchService(
            index.Object,
            notices.Object,
            historyPath: HistoryFile,
            readDrives: () => new[] { new DriveReading(@"C:\", 40 * GB, Total), new DriveReading(@"D:\", 800 * GB, 1000 * GB) },
            utcNow: () => clock);
        var changed = 0;
        watch.Changed += (_, _) => changed++;

        var report = await watch.CheckNowAsync();

        report.Drives.Select(d => (d.Root, d.State)).Should().Equal((@"C:\", SpaceTrendState.Filling), (@"D:\", SpaceTrendState.Steady));
        report.Drives[0].DaysToFull.Should().BeApproximately(3, 0.3, "(40 GB - 10 GB floor) at 10 GB a day");
        report.ActivityAvailable.Should().BeTrue();
        report.GrewFast.Should().ContainSingle().Which.Folder.Should().Be(@"C:\Users\Me\Downloads");
        watch.Current.Should().BeSameAs(report);
        changed.Should().Be(1);
        posted.Select(n => n.Kind).Should().Equal(NoticeKind.SpaceRunningOut, NoticeKind.FolderGrewFast);
        posted[0].Title.Should().Be("C: will be full in about 3 days");
        posted[0].Message.Should().Contain("game.iso (6 GB)");
        posted[1].Title.Should().Be("Downloads grew 6 GB today");
        posted[1].OpenPath.Should().Be(@"C:\Users\Me\Downloads");
        posted.Should().OnlyContain(n => n.Elapsed >= NoticeBarViewModel.WatchedLongEnough, "a background notice is shown even when Winhance is in front");

        clock = now.AddMinutes(30);
        await watch.CheckNowAsync();
        posted.Should().HaveCount(2, "nothing again within the day");

        // A restart reads the notice times from the file.
        clock = now.AddHours(2);
        var again = new SpaceWatchService(index.Object, notices.Object, historyPath: HistoryFile, readDrives: () => new[] { new DriveReading(@"C:\", 39 * GB, Total) }, utcNow: () => clock);
        await again.CheckNowAsync();
        posted.Should().HaveCount(2);

        clock = now.AddHours(25);
        await again.CheckNowAsync();
        posted.Select(n => n.Kind).Should().Contain(NoticeKind.SpaceRunningOut).And.HaveCount(3, "a day later C: is still filling; the folder grew nothing new in its last 24 hours");
    }

    [Fact]
    public async Task Without_The_Search_Engine_Only_The_Forecast_Is_There_And_Nothing_Fails()
    {
        var unavailable = new Mock<INexusIndexerService>();
        unavailable.SetupGet(i => i.IsAvailable).Returns(false);
        var watch = new SpaceWatchService(unavailable.Object, null, historyPath: HistoryFile, readDrives: () => new[] { new DriveReading(@"C:\", 40 * GB, Total) }, utcNow: () => Start);

        var report = await watch.CheckNowAsync();

        report.ActivityAvailable.Should().BeFalse();
        report.GrewFast.Should().BeEmpty();
        report.Drives.Should().ContainSingle().Which.State.Should().Be(SpaceTrendState.Learning);
        File.Exists(HistoryFile).Should().BeTrue("the reading was kept");

        var broken = new Mock<INexusIndexerService>();
        broken.SetupGet(i => i.IsAvailable).Returns(true);
        broken.Setup(i => i.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("no activity"));
        var quiet = new SpaceWatchService(broken.Object, null, historyPath: HistoryFile, readDrives: () => Array.Empty<DriveReading>(), utcNow: () => Start.AddHours(1));

        (await quiet.CheckNowAsync()).ActivityAvailable.Should().BeFalse();
    }

    [Fact]
    public async Task Stopping_And_Disposing_Twice_Is_Safe()
    {
        var watch = new SpaceWatchService(null, null, timings: new SpaceWatchTimings(TimeSpan.FromHours(1), TimeSpan.FromHours(1)), historyPath: HistoryFile, readDrives: () => Array.Empty<DriveReading>());
        await watch.StartAsync(CancellationToken.None);
        await watch.StopAsync(CancellationToken.None);

        watch.Dispose();
        var again = () => watch.Dispose();

        again.Should().NotThrow();
    }

    [Fact]
    public void The_Settings_Page_Gets_A_Switch_For_Each_New_Notice()
    {
        var service = new Winhance.Infrastructure.Features.Common.Services.NoticeService(Path.Combine(_dir, "notices.json"));

        service.Kinds.Should().Contain(new[] { NoticeKind.SpaceRunningOut, NoticeKind.FolderGrewFast });
        INoticeService.TitleOf(NoticeKind.SpaceRunningOut).Should().Be("Drive filling up");
        INoticeService.DescriptionOf(NoticeKind.FolderGrewFast).Should().Contain("5 GB");
    }

    // ---- Drive Atlas ----

    [Fact]
    public void The_Drive_Atlas_Shows_Each_Drive_Forecast_And_The_Folders_That_Grew()
    {
        var report = new SpaceWatchReport(
            new[]
            {
                new DriveTrend(@"C:\", Total, 40 * GB, 10.0 * GB, 3.2, SpaceTrendState.Filling, 10 * GB, TimeSpan.FromDays(3)),
                new DriveTrend(@"D:\", Total, 300 * GB, 0, null, SpaceTrendState.Steady, 10 * GB, TimeSpan.FromDays(3)),
                new DriveTrend(@"E:\", Total, 300 * GB, 0, null, SpaceTrendState.Learning, 10 * GB, TimeSpan.FromHours(2)),
            },
            new[] { new FolderGrowth(@"C:\Users\Me\Downloads", 6 * GB, new[] { new GrownFile(@"C:\Users\Me\Downloads\game.iso", 6 * GB, 6 * GB, true) }) },
            true,
            Start);
        var watch = new Mock<ISpaceWatchService>();
        watch.SetupGet(w => w.Current).Returns(report);
        var searched = new List<string>();
        var selected = new List<string>();
        var opened = new List<string>();
        var vm = new DriveAtlasViewModel(null)
        {
            Dispatch = a => a(),
            ShowInSearch = searched.Add,
            OpenInBrowser = opened.Add,
            SelectInExplorer = selected.Add,
        };
        vm.HasSpaceWatch.Should().BeFalse();

        vm.Watch = watch.Object;

        vm.HasSpaceWatch.Should().BeTrue();
        vm.Trends.Select(t => $"{t.Drive} {t.Text}").Should().Equal(
            "C: fills in about 3 days at the current rate",
            "D: steady",
            "E: learning: a forecast needs about a day of readings");
        vm.Trends[0].IsWarning.Should().BeTrue();
        vm.Trends[1].IsWarning.Should().BeFalse();
        vm.HasGrewFast.Should().BeTrue();
        vm.ActivityAvailable.Should().BeTrue();
        var folder = vm.GrewFast.Single();
        var file = folder.Files.Single();
        file.SizeText.Should().StartWith("+");

        vm.OpenGrownFileCommand.Execute(file);
        vm.FindGrownFileCommand.Execute(file);
        vm.OpenGrewFolderCommand.Execute(folder);

        selected.Should().Equal(@"C:\Users\Me\Downloads\game.iso");
        searched.Should().Equal(new[] { "\"game.iso\"" }, "the name itself, quoted so it is not read as query syntax");
        opened.Should().Equal(@"C:\Users\Me\Downloads");

        // A later check replaces what is shown.
        watch.SetupGet(w => w.Current).Returns(report with { GrewFast = Array.Empty<FolderGrowth>(), ActivityAvailable = false });
        watch.Raise(w => w.Changed += null, EventArgs.Empty);
        vm.HasGrewFast.Should().BeFalse();
        vm.ActivityAvailable.Should().BeFalse();
    }

    [Fact]
    public void Forecast_Text_Covers_A_Day_Or_Less_And_Freeing()
    {
        DriveTrend T(SpaceTrendState s, double? days) => new(@"C:\", Total, 1, 1, days, s, 1, TimeSpan.FromDays(1));

        DriveAtlasViewModel.TrendText(T(SpaceTrendState.Filling, 0.4)).Should().Be("fills within a day at the current rate");
        DriveAtlasViewModel.TrendText(T(SpaceTrendState.Filling, 1.2)).Should().Be("fills in about a day at the current rate");
        DriveAtlasViewModel.TrendText(T(SpaceTrendState.Freeing, null)).Should().Be("freeing space");
    }
}
