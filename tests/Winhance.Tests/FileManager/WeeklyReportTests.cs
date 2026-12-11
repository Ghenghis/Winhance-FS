using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>The weekly report (2.2, plan Z14, G14): sources, the 7-day window, the schedule, saving and pruning.</summary>
public sealed class WeeklyReportTests : IDisposable
{
    private const long GB = 1024L * 1024 * 1024;
    private const long MB = 1024L * 1024;
    private static readonly DateTime Now = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime From = Now - WeeklyReportService.Week;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-weekly-" + Guid.NewGuid().ToString("N")[..10]);

    public WeeklyReportTests() => Directory.CreateDirectory(_dir);

    private string ReportFile => Path.Combine(_dir, "weekly-reports.json");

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

    // ---- Sources ----

    [Fact]
    public async Task Drive_Space_Compares_Each_Drive_At_The_Start_And_End_Of_The_Week()
    {
        var history = new Dictionary<string, IReadOnlyList<SpaceSample>>
        {
            [@"C:\"] = new[] { new SpaceSample(From.AddDays(-1), 100 * GB, 500 * GB), new SpaceSample(From.AddDays(3), 90 * GB, 500 * GB), new SpaceSample(Now.AddHours(-1), 80 * GB, 500 * GB) },
            [@"D:\"] = new[] { new SpaceSample(From.AddDays(2), 10 * GB, 900 * GB), new SpaceSample(Now.AddHours(-2), 25 * GB, 900 * GB) },
            [@"E:\"] = new[] { new SpaceSample(From.AddDays(1), 50 * GB, 900 * GB), new SpaceSample(Now.AddHours(-2), (50 * GB) + (10 * MB), 900 * GB) },
            [@"F:\"] = new[] { new SpaceSample(From.AddDays(-20), 5 * GB, 900 * GB) }, // nothing in the week
        };
        var log = new NoticeLog(Path.Combine(_dir, "log.json"), utcNow: () => Now.AddDays(-2));
        log.Add(new Notice(NoticeKind.SpaceRunningOut, "C: will be full in about 4 days", "...", TimeSpan.FromDays(1)));
        log.Add(new Notice(NoticeKind.CleanFinished, "Clean-up finished", "...", TimeSpan.Zero));
        var source = new SpaceReportSource(_ => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>(history), log);

        var lines = await source.GetLinesAsync(From, Now);

        lines.Select(l => l.Text).Should().HaveCount(4);
        lines[0].Text.Should().StartWith("C: has 20 GB less free space");
        lines[1].Text.Should().StartWith("D: has 15 GB more free space");
        lines[2].Text.Should().StartWith("E: free space held");
        lines[3].Text.Should().Contain("Space watch warned").And.Contain("C: will be full in about 4 days");
        lines.Should().OnlyContain(l => l.Link == WeeklyReportLink.DriveAtlas);
    }

    [Fact]
    public async Task Drive_Space_Without_Readings_Says_So()
    {
        var source = new SpaceReportSource(_ => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>(new Dictionary<string, IReadOnlyList<SpaceSample>>()));

        (await source.GetLinesAsync(From, Now)).Should().ContainSingle().Which.Text.Should().StartWith("No free-space readings");
    }

    [Fact]
    public async Task Clean_Ups_Add_Up_What_The_Weeks_Clean_Ups_Removed()
    {
        var time = Now.AddDays(-10);
        var log = new NoticeLog(Path.Combine(_dir, "log.json"), utcNow: () => time);
        log.Add(new Notice(NoticeKind.CleanFinished, "Clean-up finished", "old one", TimeSpan.Zero) { Bytes = 9 * GB });
        time = Now.AddDays(-3);
        log.Add(new Notice(NoticeKind.CleanFinished, "Clean-up finished", "Recovered 2 GB", TimeSpan.Zero) { Bytes = 2 * GB, Items = 40 });
        time = Now.AddDays(-1);
        log.Add(new Notice(NoticeKind.CleanFinished, "Clean-up finished", "Sent 3 item(s)", TimeSpan.Zero) { Bytes = GB, Items = 3 });
        log.Add(new Notice(NoticeKind.FilesRecovered, "Deleted files recovered", "not a clean-up", TimeSpan.Zero));

        var lines = await new CleanupReportSource(log).GetLinesAsync(From, Now);

        lines[0].Text.Should().Be("2 clean-ups removed 3 GB");
        lines.Skip(1).Select(l => l.Text).Should().Equal(
            $"{Day(Now.AddDays(-1))}: Sent 3 item(s)",
            $"{Day(Now.AddDays(-3))}: Recovered 2 GB");
        lines.Should().OnlyContain(l => l.Link == WeeklyReportLink.CleanupSuggestions);
        (await new CleanupReportSource(new NoticeLog(Path.Combine(_dir, "empty.json"))).GetLinesAsync(From, Now)).Should().BeEmpty();
    }

    [Fact]
    public async Task Leaks_Found_Anywhere_In_The_Week_Are_Listed_Once()
    {
        // A program leaking 1 MB a minute for two hours on Thursday, another steady one; history is in local time.
        var leaky = new HistoryProcess("leaky.exe", 4242, 1);
        var steady = new HistoryProcess("steady.exe", 7, 2);
        var start = Now.AddDays(-4).ToLocalTime();
        var points = Enumerable.Range(0, 241).Select(i => start.AddSeconds(i * 30)).ToList();
        var all = new MemoryHistoryRange(
            start,
            start.AddHours(2),
            Array.Empty<SystemPoint>(),
            new[]
            {
                new ProcessHistory(leaky, points.Select((t, i) => new ProcessPoint(t, (ulong)((200 + (i / 2.0)) * MB), 0, 0, 100, 10, 0)).ToList()),
                new ProcessHistory(steady, points.Select(t => new ProcessPoint(t, 300 * (ulong)MB, 0, 0, 100, 10, 0)).ToList()),
            });
        var history = new Mock<IMemoryHistoryService>();
        history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(true, start.Date, Now.ToLocalTime(), 100, 1000, false, null));
        history.Setup(h => h.ReadAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime f, DateTime t, CancellationToken _) => LeakReportSource.Slice(all, f, t));
        history.Setup(h => h.FindLeaks(It.IsAny<MemoryHistoryRange>())).Returns((MemoryHistoryRange r) => LeakDetector.Find(r));

        var lines = await new LeakReportSource(history.Object).GetLinesAsync(From, Now);

        var line = lines.Should().ContainSingle("the leak is found in several windows but listed once").Which;
        line.Text.Should().StartWith("leaky.exe (4242) keeps growing: +").And.Contain(" h, from ");
        line.Link.Should().Be(WeeklyReportLink.MemoryCleaner);
    }

    [Fact]
    public async Task Leaks_Say_When_Memory_History_Recorded_Nothing_Or_Found_Nothing()
    {
        var history = new Mock<IMemoryHistoryService>();
        history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(false, null, null, 0, 0, false, null));
        history.Setup(h => h.ReadAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime f, DateTime t, CancellationToken _) => MemoryHistoryRange.Empty(f, t));
        history.Setup(h => h.FindLeaks(It.IsAny<MemoryHistoryRange>())).Returns(Array.Empty<LeakSuspect>());
        (await new LeakReportSource(history.Object).GetLinesAsync(From, Now)).Should().ContainSingle().Which.Text.Should().StartWith("Memory history recorded nothing");

        history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(true, From.ToLocalTime().Date, Now.ToLocalTime(), 10, 10, false, null));
        var sample = new SystemPoint(Now.AddDays(-1).ToLocalTime(), 0, 0, 0, 0);
        history.Setup(h => h.ReadAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime f, DateTime t, CancellationToken _) => new MemoryHistoryRange(f, t, new[] { sample }.Where(p => p.Time > f && p.Time <= t).ToList(), Array.Empty<ProcessHistory>()));
        (await new LeakReportSource(history.Object).GetLinesAsync(From, Now)).Should().ContainSingle().Which.Text.Should().StartWith("No program grew");
    }

    [Fact]
    public async Task Duplicate_Downloads_Found_In_The_Week_Are_Counted_With_Their_Size()
    {
        var watch = new Mock<IDuplicateWatchService>();
        watch.Setup(w => w.GetFound()).Returns(new[]
        {
            new DuplicateDownload(@"C:\Users\u\Downloads\a.iso", 3 * GB, Now, new[] { @"D:\iso\a.iso" }, Now.AddDays(-1)),
            new DuplicateDownload(@"C:\Users\u\Downloads\b.pdf", GB, Now, new[] { @"C:\docs\b.pdf" }, Now.AddDays(-2)),
            new DuplicateDownload(@"C:\Users\u\Downloads\old.zip", GB, Now, new[] { @"C:\old.zip" }, Now.AddDays(-9)),
        });

        var lines = await new DuplicateReportSource(watch.Object).GetLinesAsync(From, Now);

        lines.Select(l => l.Text).Should().Equal(
            "2 new downloads were exact copies of files already on the PC (4 GB)",
            @"a.iso (3 GB), same as D:\iso\a.iso",
            @"b.pdf (1 GB), same as C:\docs\b.pdf");
        lines.Should().OnlyContain(l => l.Link == WeeklyReportLink.DuplicateFinder);
    }

    [Fact]
    public async Task Deleted_Files_Count_The_Weeks_Deletions_And_Recoveries()
    {
        static RecentlyDeletedFile File(string name, DateTime? deletedUtc, DeletedFileVerdict verdict) =>
            new("C:", new DeletedFile(1, name, @"C:\x\" + name, true, false, 10 * MB, null, verdict, null, 0, 1) { Deleted = deletedUtc?.ToLocalTime() });
        var watch = new Mock<IDeletedFileWatch>();
        watch.Setup(w => w.AutoCheck).Returns(true);
        watch.Setup(w => w.Current).Returns(new RecentlyDeletedList(Now, new[]
        {
            File("a.docx", Now.AddDays(-1), DeletedFileVerdict.Recoverable),
            File("b.docx", Now.AddDays(-2), DeletedFileVerdict.Overwritten),
            File("c.docx", null, DeletedFileVerdict.Recoverable), // deletion time unknown: not counted
        }));
        var log = new NoticeLog(Path.Combine(_dir, "log.json"), utcNow: () => Now.AddDays(-1));
        log.Add(new Notice(NoticeKind.FilesRecovered, "Deleted files recovered", "Recovered 3 of 3", TimeSpan.Zero) { Items = 3, Bytes = 30 * MB });

        var lines = await new DeletedReportSource(watch.Object, log).GetLinesAsync(From, Now);

        lines.Select(l => l.Text).Should().Equal(
            "You recovered 3 deleted files (30 MB)",
            "2 files were deleted outside the Recycle Bin (20 MB); 1 can still be recovered");
        lines.Should().OnlyContain(l => l.Link == WeeklyReportLink.RecentlyDeleted);
    }

    [Fact]
    public async Task Autopilot_Counts_What_It_Did_Would_Have_Done_And_Had_Undone()
    {
        static AutopilotActionRecord Act(string id, DateTime at, AutopilotActionKind kind, AutopilotActionStatus status, string program = "app.exe") =>
            new(id, at, "r", "rule", kind, program, 1, 1, status);
        var autopilot = new Mock<IAutopilotService>();
        autopilot.Setup(a => a.GetActions(It.IsAny<DateTime>())).Returns(new[]
        {
            Act("1", Now.AddDays(-1), AutopilotActionKind.Trim, AutopilotActionStatus.Done),
            Act("2", Now.AddDays(-2), AutopilotActionKind.LowerPriority, AutopilotActionStatus.Done, "other.exe"),
            Act("3", Now.AddDays(-20), AutopilotActionKind.EfficiencyMode, AutopilotActionStatus.Done) with { UndoneUtc = Now.AddDays(-1) },
            Act("4", Now.AddDays(-3), AutopilotActionKind.Trim, AutopilotActionStatus.WouldHave),
            Act("5", Now.AddDays(-3), AutopilotActionKind.Trim, AutopilotActionStatus.Failed),
            Act("6", Now.AddDays(-30), AutopilotActionKind.Trim, AutopilotActionStatus.Done),
        });

        var lines = (await new AutopilotReportSource(autopilot.Object).GetLinesAsync(From, Now)).Select(l => l.Text).ToList();

        lines.Should().HaveCount(4);
        lines[0].Should().Contain("2 times").And.Contain("app.exe").And.Contain("other.exe");
        lines[1].Should().Contain("1 action was undone", "an action from before the week was undone in it");
        lines[2].Should().Contain("would have");
        lines[3].Should().Contain("did not complete");
    }

    [Fact]
    public async Task Downloads_Tidy_Counts_Moves_Undos_And_The_Dry_Run()
    {
        var tidy = new Mock<IDownloadsTidyService>();
        tidy.Setup(t => t.Moves).Returns(new[]
        {
            new DownloadsTidyMove("1", "a", "b", "Documents", 2 * MB, Now.AddDays(-1)),
            new DownloadsTidyMove("2", "a", "b", "Documents", 2 * MB, Now.AddDays(-2)) { UndoneUtc = Now.AddDays(-1) },
            new DownloadsTidyMove("3", "a", "b", "Pictures", 4 * MB, Now.AddDays(-3)),
            new DownloadsTidyMove("4", "a", "b", "Pictures", 4 * MB, Now.AddDays(-30)),
        });
        tidy.Setup(t => t.State).Returns(DownloadsTidyState.On);
        tidy.Setup(t => t.TrialReport).Returns(Array.Empty<DownloadsTidyPlanned>());

        var lines = await new DownloadsTidyReportSource(tidy.Object).GetLinesAsync(From, Now);

        lines.Select(l => l.Text).Should().Equal(
            "Sorted 3 downloads (8 MB) into folders: Documents 2, Pictures 1",
            "1 move was undone");
        lines.Should().OnlyContain(l => l.Link == WeeklyReportLink.DownloadsTidy);

        tidy.Setup(t => t.Moves).Returns(Array.Empty<DownloadsTidyMove>());
        tidy.Setup(t => t.State).Returns(DownloadsTidyState.TrialReady);
        tidy.Setup(t => t.TrialReport).Returns(new[] { new DownloadsTidyPlanned("a", "b", "Documents", 1, Now.AddHours(-5)) });
        (await new DownloadsTidyReportSource(tidy.Object).GetLinesAsync(From, Now)).Should().ContainSingle()
            .Which.Text.Should().Be("Dry run: it would have sorted 1 download; the report waits for Accept or Cancel");

        tidy.Setup(t => t.State).Returns(DownloadsTidyState.Off);
        (await new DownloadsTidyReportSource(tidy.Object).GetLinesAsync(From, Now)).Should().BeEmpty("off and nothing moved is a quiet week");
    }

    [Fact]
    public async Task Drive_Catalogs_Built_In_The_Week_Are_Listed()
    {
        var catalogs = new Mock<IDriveCatalogService>();
        catalogs.Setup(c => c.Catalogs).Returns(new[]
        {
            new DriveCatalog("1A2B-3C4D", "Backup", @"E:\", "NTFS", 1, 1, 12_000, 300, Now.AddDays(-2), Now, "mft"),
            new DriveCatalog("5E6F-7A8B", string.Empty, @"F:\", "exFAT", 1, 1, 50, 3, Now.AddDays(-20), Now, "scan"),
        });

        var lines = await new CatalogReportSource(catalogs.Object).GetLinesAsync(From, Now);

        lines.Select(l => l.Text).Should().Equal(
            "1 drive was catalogued: their files stay searchable when unplugged",
            $"Backup (1A2B-3C4D): {12_000:N0} files, {Day(Now.AddDays(-2))}");
        lines.Should().OnlyContain(l => l.Link == WeeklyReportLink.DriveCatalogs);
    }

    // ---- The report ----

    [Fact]
    public async Task A_Report_Covers_The_Last_Seven_Days_With_Sections_In_Order()
    {
        var second = new FakeSource("b", 20, "line b");
        var first = new FakeSource("a", 10, "line a");
        var service = Service(new[] { second, first }, () => Now);

        var report = await service.BuildNowAsync();

        report.FromUtc.Should().Be(Now.AddDays(-7));
        report.ToUtc.Should().Be(Now);
        first.Asked.Should().Equal((Now.AddDays(-7), Now));
        report.Sections.Select(s => s.Id).Should().Equal("a", "b");
        report.Sections[0].Lines.Should().Equal(new WeeklyReportLine("line a", WeeklyReportLink.DriveAtlas));
        report.Scheduled.Should().BeFalse();
    }

    [Fact]
    public async Task A_Source_That_Throws_Or_Hangs_Does_Not_Break_The_Report()
    {
        var hangs = new Mock<IWeeklyReportSource>();
        hangs.Setup(s => s.Id).Returns("hangs");
        hangs.Setup(s => s.Title).Returns("Hangs");
        hangs.Setup(s => s.Order).Returns(3);
        hangs.Setup(s => s.GetLinesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<IReadOnlyList<WeeklyReportLine>>().Task); // never completes
        var service = Service(
            new IWeeklyReportSource[] { new FakeSource("ok", 1, "fine"), new FakeSource("bad", 2, null), hangs.Object },
            () => Now,
            new WeeklyReportTimings(TimeSpan.Zero, TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(200)));

        var report = await service.BuildNowAsync();

        report.Sections.Select(s => s.Id).Should().Equal("ok", "bad", "hangs");
        report.Sections[0].Problem.Should().BeNull();
        report.Sections[0].Lines.Should().ContainSingle();
        report.Sections[1].Problem.Should().Be("It could not be read: source failed");
        report.Sections[2].Problem.Should().Be("It took too long to read.");
        File.Exists(ReportFile).Should().BeTrue();
    }

    [Fact]
    public async Task A_Weekly_Report_Is_Built_When_The_Last_One_Is_Seven_Days_Old()
    {
        var now = Now;
        var notices = new RecordingNotices();
        var service = Service(new[] { new FakeSource("a", 1, "x") }, () => now, notices: notices);

        service.IsDue(now).Should().BeTrue("there is no report yet");
        (await service.BuildIfDueAsync()).Should().NotBeNull();
        notices.Posted.Should().ContainSingle().Which.Kind.Should().Be(NoticeKind.WeeklyReportReady);
        notices.Posted[0].Elapsed.Should().Be(WeeklyReportService.Week, "a background notice is not dropped as watched");

        now = Now.AddDays(6);
        (await service.BuildIfDueAsync()).Should().BeNull("the last one is six days old");
        await service.BuildNowAsync(); // a report built by hand does not move the schedule
        now = Now.AddDays(7);
        (await service.BuildIfDueAsync()).Should().NotBeNull();
        notices.Posted.Should().HaveCount(2, "only weekly reports post a notice");
        service.Reports.Should().HaveCount(2).And.OnlyContain(r => r.Scheduled, "the newer weekly report replaced the one built by hand");

        now = Now.AddDays(-30); // the clock was set back: a report in the future does not hold the schedule
        service.IsDue(now).Should().BeTrue();
    }

    [Fact]
    public async Task The_Schedule_Runs_By_Itself_And_The_Env_Switch_Stops_It()
    {
        var timings = new WeeklyReportTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5));
        var notices = new RecordingNotices();
        using (var service = Service(new[] { new FakeSource("a", 1, "x") }, () => Now, timings, notices, enabled: () => true))
        {
            await service.StartAsync(CancellationToken.None);
            await WaitUntil(() => service.Reports.Count == 1 && notices.Posted.Count == 1);
            await Task.Delay(100);
            service.Reports.Should().ContainSingle("one report a week, not one per look");
            await service.StopAsync(CancellationToken.None);
        }

        Environment.SetEnvironmentVariable("WINHANCE_WEEKLY_REPORT", "0");
        try
        {
            WeeklyReportService.Enabled.Should().BeFalse();
            using var off = new WeeklyReportService(new[] { new FakeSource("a", 1, "x") }, notices, timings: timings, file: Path.Combine(_dir, "off.json"), utcNow: () => Now);
            await off.StartAsync(CancellationToken.None);
            await Task.Delay(200);
            off.Reports.Should().BeEmpty();
            File.Exists(Path.Combine(_dir, "off.json")).Should().BeFalse();
            await off.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_WEEKLY_REPORT", null);
        }

        WeeklyReportService.Enabled.Should().BeTrue();
    }

    [Fact]
    public async Task Eight_Weeks_Are_Kept_And_Come_Back_After_A_Restart()
    {
        var now = Now;
        var service = Service(new[] { new FakeSource("a", 1, "x") }, () => now);
        for (var week = 0; week < 10; week++)
        {
            (await service.BuildIfDueAsync()).Should().NotBeNull();
            now = now.AddDays(7);
        }

        await service.BuildNowAsync();
        await service.BuildNowAsync();

        service.Reports.Should().HaveCount(IWeeklyReportService.Keep + 1, "eight weekly reports and the last one built by hand");
        service.Reports.Count(r => !r.Scheduled).Should().Be(1);
        service.Reports.Select(r => r.ToUtc).Should().BeInDescendingOrder();
        service.Reports.Last().ToUtc.Should().Be(Now.AddDays(14), "the two oldest weeks were dropped");

        var reloaded = Service(new[] { new FakeSource("a", 1, "x") }, () => now);
        reloaded.Reports.Should().BeEquivalentTo(service.Reports, o => o.WithStrictOrdering());
        reloaded.Reports[0].Sections[0].Lines[0].Link.Should().Be(WeeklyReportLink.DriveAtlas);
    }

    [Fact]
    public void A_Link_This_Version_Does_Not_Know_Reads_As_None()
    {
        var json = WeeklyReportService.ToJson(new[] { new WeeklyReport(From, Now, true, new[] { new WeeklyReportSection("a", "A", new[] { new WeeklyReportLine("x", WeeklyReportLink.MemoryCleaner) }) }) })
            .Replace("MemoryCleaner", "SomethingNewer");

        WeeklyReportService.Parse(json)!.Single().Sections[0].Lines[0].Link.Should().Be(WeeklyReportLink.None);
    }

    [Fact]
    public async Task A_Report_That_Cannot_Be_Saved_Says_So_And_Its_Notice_Waits_For_The_Save()
    {
        var file = Path.Combine(_dir, "blocked", "weekly-reports.json");
        Directory.CreateDirectory(file); // a folder where the file should be: every save fails
        var notices = new RecordingNotices();
        var service = new WeeklyReportService(new[] { new FakeSource("a", 1, "x") }, notices, file: file, utcNow: () => Now, enabled: () => true);

        (await service.BuildIfDueAsync()).Should().NotBeNull();
        service.SaveProblem.Should().NotBeNull();
        service.Reports.Should().ContainSingle("it is kept in memory");
        notices.Posted.Should().BeEmpty("the notice waits until the report is saved");

        Directory.Delete(file);
        (await service.BuildIfDueAsync()).Should().BeNull("this week's report exists; only its save was due");
        service.SaveProblem.Should().BeNull();
        File.Exists(file).Should().BeTrue();
        notices.Posted.Should().ContainSingle().Which.Kind.Should().Be(NoticeKind.WeeklyReportReady);
    }

    // ---- Notice log ----

    [Fact]
    public void Every_Notice_Is_Logged_Even_When_Its_Kind_Is_Turned_Off()
    {
        var logFile = Path.Combine(_dir, "notice-log.json");
        var service = new NoticeService(Path.Combine(_dir, "notices.json"), new NoticeLog(logFile, utcNow: () => Now));
        service.SetEnabled(NoticeKind.CleanFinished, false);
        var shown = new List<Notice>();
        service.Posted += (_, n) => shown.Add(n);

        service.Post(new Notice(NoticeKind.CleanFinished, "Clean-up finished", "Recovered 1 GB", TimeSpan.Zero) { Bytes = GB, Items = 5 });

        shown.Should().BeEmpty();
        var entry = new NoticeLog(logFile).Between(Now.AddMinutes(-1), Now.AddMinutes(1)).Should().ContainSingle().Which;
        entry.Should().Be(new NoticeLogEntry(Now, NoticeKind.CleanFinished, "Clean-up finished", "Recovered 1 GB", GB, 5));
        File.ReadAllText(logFile).Should().Contain("\"CleanFinished\"", "kinds are saved by name, so kinds added later do not shift them");
    }

    [Fact]
    public void The_Notice_Log_Keeps_Sixty_Days()
    {
        var time = Now.AddDays(-61);
        var log = new NoticeLog(Path.Combine(_dir, "notice-log.json"), utcNow: () => time);
        log.Add(new Notice(NoticeKind.CleanFinished, "old", "old", TimeSpan.Zero));
        time = Now;
        log.Add(new Notice(NoticeKind.CleanFinished, "new", "new", TimeSpan.Zero));

        new NoticeLog(Path.Combine(_dir, "notice-log.json")).Between(DateTime.MinValue, DateTime.MaxValue).Select(e => e.Title).Should().Equal("new");
    }

    // ---- View model ----

    [Fact]
    public async Task The_Page_Shows_The_Newest_Week_And_Opens_A_Lines_Page()
    {
        var service = Service(new[] { new FakeSource("a", 1, "line a"), new FakeSource("quiet", 2) }, () => Now);
        var opened = new List<WeeklyReportLink>();
        var page = new WeeklyReportViewModel(service, a => a()) { Open = opened.Add };
        page.Refresh();
        page.IsEmpty.Should().BeTrue();

        await page.BuildNowCommand.ExecuteAsync(null);

        page.Weeks.Should().ContainSingle().Which.IsByHand.Should().BeTrue();
        page.SelectedWeek.Should().BeSameAs(page.Weeks[0]);
        page.Sections.Select(s => s.Title).Should().Equal("Title a", "Title quiet");
        page.Sections[1].IsQuiet.Should().BeTrue();
        page.StatusMessage.Should().Be("The report for the last 7 days was built.");
        page.OpenLineCommand.Execute(page.Sections[0].Lines[0]);
        opened.Should().Equal(WeeklyReportLink.DriveAtlas);
    }

    // ---- Review fixes (PR #23) ----

    [Fact]
    public async Task A_Week_Recorded_Before_A_Restart_Is_Read_Even_When_Recording_Is_Off_Now()
    {
        var history = new Mock<IMemoryHistoryService>();
        history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(false, null, null, 0, 0, false, null)); // nothing sampled since this start
        var sample = new SystemPoint(Now.AddDays(-2).ToLocalTime(), 0, 0, 0, 0);
        history.Setup(h => h.ReadAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime f, DateTime t, CancellationToken _) => new MemoryHistoryRange(f, t, new[] { sample }.Where(p => p.Time > f && p.Time <= t).ToList(), Array.Empty<ProcessHistory>()));
        history.Setup(h => h.FindLeaks(It.IsAny<MemoryHistoryRange>())).Returns(Array.Empty<LeakSuspect>());

        var lines = await new LeakReportSource(history.Object).GetLinesAsync(From, Now);

        lines.Should().ContainSingle().Which.Text.Should().StartWith("No program grew", "the week's files were read");
    }

    [Fact]
    public async Task A_Leak_That_Ended_Before_The_Week_Is_Not_Listed()
    {
        var early = new HistoryProcess("early.exe", 11, 1);
        var history = new Mock<IMemoryHistoryService>();
        history.Setup(h => h.GetStatus()).Returns(new MemoryHistoryStatus(true, null, Now.ToLocalTime(), 1, 1, false, null));
        var sample = new SystemPoint(Now.AddDays(-1).ToLocalTime(), 0, 0, 0, 0);
        history.Setup(h => h.ReadAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((DateTime f, DateTime t, CancellationToken _) => new MemoryHistoryRange(f, t, new[] { sample }.Where(p => p.Time > f && p.Time <= t).ToList(), Array.Empty<ProcessHistory>()));

        // Grew from two hours to one hour before the week began (inside the detector's look-back).
        var since = From.ToLocalTime().AddHours(-2);
        history.Setup(h => h.FindLeaks(It.IsAny<MemoryHistoryRange>())).Returns(new[]
        {
            new LeakSuspect(LeakKind.Memory, early, "early.exe (11) keeps growing", string.Empty, 100 * MB, 100 * MB, TimeSpan.FromHours(1), 0.99, since),
        });

        var lines = await new LeakReportSource(history.Object).GetLinesAsync(From, Now);

        lines.Should().ContainSingle().Which.Text.Should().StartWith("No program grew");
    }

    [Fact]
    public async Task Duplicates_Dealt_With_Since_Are_Still_Counted()
    {
        var log = new NoticeLog(Path.Combine(_dir, "log.json"), utcNow: () => Now.AddDays(-1));
        log.Add(new Notice(NoticeKind.DuplicateDownload, "You already have this download", "a.iso ...", TimeSpan.Zero) { Items = 1, Bytes = 3 * GB });
        log.Add(new Notice(NoticeKind.DuplicateDownload, "You already have this download", "b.pdf ...", TimeSpan.Zero) { Items = 1, Bytes = GB });
        var watch = new Mock<IDuplicateWatchService>();
        watch.Setup(w => w.GetFound()).Returns(Array.Empty<DuplicateDownload>()); // both deleted or dismissed

        var lines = await new DuplicateReportSource(watch.Object, log).GetLinesAsync(From, Now);

        lines.Should().ContainSingle().Which.Text.Should().Be("2 new downloads were exact copies of files already on the PC (4 GB); 2 dealt with since");
    }

    [Fact]
    public async Task A_Week_Whose_Parts_Could_Not_Be_Read_Is_Not_Called_Quiet()
    {
        var notices = new RecordingNotices();
        var service = Service(new[] { new FakeSource("a", 1, null), new FakeSource("b", 2, null) }, () => Now, notices: notices);

        await service.BuildIfDueAsync();

        var message = notices.Posted.Should().ContainSingle().Subject.Message;
        message.Should().NotContain("quiet week").And.Contain("could be read");
    }

    [Fact]
    public async Task The_Page_Hears_When_A_Later_Save_Clears_The_Save_Problem()
    {
        var file = Path.Combine(_dir, "blocked", "weekly-reports.json");
        Directory.CreateDirectory(file);
        var service = new WeeklyReportService(new[] { new FakeSource("a", 1, "x") }, new RecordingNotices(), file: file, utcNow: () => Now, enabled: () => true);
        await service.BuildIfDueAsync();
        service.SaveProblem.Should().NotBeNull();
        var heard = 0;
        service.Changed += (_, _) => heard++;

        Directory.Delete(file);
        await service.BuildIfDueAsync();

        service.SaveProblem.Should().BeNull();
        heard.Should().Be(1, "the page drops its save warning");
    }

    [Fact]
    public async Task A_Pause_During_A_Scheduled_Build_Keeps_Nothing_And_It_Is_Built_After_Resume()
    {
        var work = new BackgroundWork();
        var reading = new TaskCompletionSource();
        var slow = new Mock<IWeeklyReportSource>();
        slow.Setup(s => s.Id).Returns("slow");
        slow.Setup(s => s.Title).Returns("Slow");
        slow.Setup(s => s.GetLinesAsync(It.IsAny<DateTime>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
            .Returns(async (DateTime _, DateTime _, CancellationToken ct) =>
            {
                reading.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return (IReadOnlyList<WeeklyReportLine>)Array.Empty<WeeklyReportLine>();
            });
        var service = new WeeklyReportService(new[] { slow.Object }, null, work: work, file: ReportFile, utcNow: () => Now, enabled: () => true);

        var build = service.BuildIfDueAsync();
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        work.Pause();

        (await build.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull("a paused build keeps nothing");
        service.Reports.Should().BeEmpty("no section is saved as failed because of a pause");
        service.IsDue(Now).Should().BeTrue("it is built again after Resume");
    }

    // ---- Helpers ----

    private WeeklyReportService Service(
        IEnumerable<IWeeklyReportSource> sources,
        Func<DateTime> utcNow,
        WeeklyReportTimings? timings = null,
        INoticeService? notices = null,
        Func<bool>? enabled = null) =>
        new(sources, notices, timings: timings, file: ReportFile, utcNow: utcNow, enabled: enabled ?? (() => true));

    private static string Day(DateTime utc) => utc.ToLocalTime().ToString("ddd d MMM", System.Globalization.CultureInfo.CurrentCulture);

    private static async Task WaitUntil(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++)
        {
            await Task.Delay(10);
        }

        condition().Should().BeTrue();
    }

    /// <summary>A source with fixed lines; with null lines it throws.</summary>
    private sealed class FakeSource(string id, int order, params string[]? lines) : IWeeklyReportSource
    {
        public List<(DateTime From, DateTime To)> Asked { get; } = new();

        public string Id => id;

        public string Title => "Title " + id;

        public int Order => order;

        public Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default)
        {
            Asked.Add((fromUtc, toUtc));
            if (lines == null)
            {
                throw new InvalidOperationException("source failed");
            }

            return Task.FromResult<IReadOnlyList<WeeklyReportLine>>(lines.Select(l => new WeeklyReportLine(l, WeeklyReportLink.DriveAtlas)).ToList());
        }
    }

    private sealed class RecordingNotices : INoticeService
    {
        event EventHandler<Notice>? INoticeService.Posted
        {
            add { }
            remove { }
        }

        public List<Notice> Posted { get; } = new();

        public IReadOnlyList<NoticeKind> Kinds { get; } = Enum.GetValues<NoticeKind>();

        public bool IsEnabled(NoticeKind kind) => true;

        public void SetEnabled(NoticeKind kind, bool enabled)
        {
        }

        public void Post(Notice notice)
        {
            lock (Posted)
            {
                Posted.Add(notice);
            }
        }
    }
}
