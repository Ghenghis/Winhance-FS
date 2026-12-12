using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Xunit;
using Xunit.Abstractions;

namespace Winhance.Tests.Common;

/// <summary>Health watch (2.3, plan Z16): disk verdicts, what to back up first, one quiet notice.</summary>
public sealed class DriveHealthTests : IDisposable
{
    private const long GB = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-drivehealth-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly ITestOutputHelper _output;

    public DriveHealthTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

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

    private string StateFile => Path.Combine(_dir, "drive-health.json");

    private static DiskReading Ssd(int number = 0, string letter = "C:") => new(number, "Samsung SSD 970")
    {
        Serial = "S1234",
        MediaType = 4,
        BusType = 17,
        HealthStatus = 0,
        OperationalStatus = new[] { 2 },
        Letters = new[] { letter },
        Temperature = 40,
        TemperatureMax = 85,
        Wear = 3,
        ReadErrorsUncorrected = 0,
        WriteErrorsUncorrected = 0,
    };

    private static HealthEvent Event(string provider, int id, int? disk = null, string? letter = null, double daysAgo = 1) =>
        new(provider, id, Now.AddDays(-daysAgo), disk, letter);

    private static DriveHealth Only(DriveHealthInputs inputs) =>
        DriveHealthRules.Build(inputs, Now).Disks.Should().ContainSingle().Subject;

    private static DriveHealthInputs Inputs(DiskReading disk, IEnumerable<HealthEvent>? events = null, IEnumerable<VolumeReading>? volumes = null) =>
        new(new[] { disk }, (volumes ?? new[] { new VolumeReading(disk.Letters.FirstOrDefault() ?? "C:", disk.Number, false) }).ToList(), (events ?? Array.Empty<HealthEvent>()).ToList());

    // ---- Verdicts ----

    [Fact]
    public void A_Drive_That_Reports_Itself_Healthy_With_A_Clean_Log_Is_Healthy()
    {
        var disk = Only(Inputs(Ssd()));

        disk.State.Should().Be(DriveHealthState.Healthy);
        disk.Signs.Should().BeEmpty();
        disk.Letters.Should().Equal("C:");
        disk.Temperature.Should().Be(40);
        disk.Label.Should().Be("Disk 0 (C:)");
    }

    [Fact]
    public void A_Drive_That_Predicts_Its_Failure_Is_A_Warning()
    {
        var disk = Only(Inputs(Ssd() with { PredictFailure = true }));

        disk.State.Should().Be(DriveHealthState.Warning);
        disk.Signs[0].Should().Be("the drive itself predicts it will fail (SMART)");
        disk.Headline.Should().Be("predicts it will fail");
    }

    [Fact]
    public void Predictive_Failure_In_The_Operational_Status_Or_An_Unhealthy_Rating_Is_A_Warning()
    {
        Only(Inputs(Ssd() with { OperationalStatus = new[] { 5 } })).State.Should().Be(DriveHealthState.Warning);
        Only(Inputs(Ssd() with { HealthStatus = 2 })).State.Should().Be(DriveHealthState.Warning);
        Only(Inputs(Ssd() with { HealthStatus = 1 })).State.Should().Be(DriveHealthState.Warning);
        Only(Inputs(Ssd() with { OperationalStatus = new[] { 0xD004 } })).Signs.Should().Contain(s => s.Contains("Failed media"));
        Only(Inputs(Ssd() with { ReadErrorsUncorrected = 3 })).Signs.Should().Contain("the drive reported 3 read or write errors it could not correct");
    }

    [Fact]
    public void Bad_Blocks_In_The_Event_Log_Are_A_Warning_On_The_Disk_They_Name()
    {
        var events = Enumerable.Range(0, 3).Select(_ => Event("disk", 7, disk: 1));
        var report = DriveHealthRules.Build(
            new DriveHealthInputs(new[] { Ssd(0, "C:"), Ssd(1, "D:") with { Serial = "S9" } }, new[] { new VolumeReading("C:", 0, false), new VolumeReading("D:", 1, false) }, events.ToList()),
            Now);

        report.Disks.Should().HaveCount(2);
        report.Disks[0].State.Should().Be(DriveHealthState.Healthy);
        var d = report.Disks[1];
        d.State.Should().Be(DriveHealthState.Warning);
        d.Signs.Should().Contain("Windows logged 3 bad blocks on this disk in the last 7 days");
        d.Short.Should().Be("3 bad blocks");
        DriveHealthRules.Summary(report).Should().Be("Disk 1 (D:): warning, 3 bad blocks; 1 healthy");
    }

    [Fact]
    public void Events_Older_Than_Seven_Days_Are_Not_Counted()
    {
        Only(Inputs(Ssd(), new[] { Event("disk", 7, disk: 0, daysAgo: 8) })).State.Should().Be(DriveHealthState.Healthy);
    }

    [Fact]
    public void A_Corrupt_File_System_Is_A_Warning_On_The_Disk_Of_Its_Volume()
    {
        var disk = Only(Inputs(Ssd(), new[] { Event("Microsoft-Windows-Ntfs", 55, letter: "C:") }));

        disk.State.Should().Be(DriveHealthState.Warning);
        disk.Signs.Should().ContainSingle().Which.Should().StartWith("the file system on C: is damaged");
        disk.Headline.Should().Be("has a damaged file system on C:");
    }

    [Fact]
    public void A_Dirty_Volume_Is_A_Warning_That_Windows_Will_Check_At_The_Next_Start()
    {
        var disk = Only(Inputs(Ssd(), volumes: new[] { new VolumeReading("C:", 0, true) }));

        disk.State.Should().Be(DriveHealthState.Warning);
        disk.Signs.Should().Equal("the file system on C: needs repair; Windows will check it at the next start");
    }

    [Fact]
    public void A_Couple_Of_Retries_And_A_Reset_Are_Worth_Watching_Not_A_Warning()
    {
        var disk = Only(Inputs(Ssd(), new[] { Event("disk", 153, disk: 0), Event("disk", 153, disk: 0), Event("stornvme", 129, letter: "C:") }));

        disk.State.Should().Be(DriveHealthState.Watch);
        disk.Signs.Should().Contain("Windows had to retry reading or writing twice on this disk in the last 7 days");
        disk.Signs.Should().Contain("the disk controller reset the disk once in the last 7 days");
        disk.Short.Should().Be("2 retries");
    }

    [Fact]
    public void Many_Retries_Make_A_Warning()
    {
        var events = Enumerable.Range(0, DriveHealthRules.ManyRetries).Select(_ => Event("disk", 153, disk: 0));

        Only(Inputs(Ssd(), events)).State.Should().Be(DriveHealthState.Warning);
    }

    [Fact]
    public void A_Hot_Drive_Is_Worth_Watching()
    {
        var disk = Only(Inputs(Ssd() with { Temperature = 80, TemperatureMax = 0 }));

        disk.State.Should().Be(DriveHealthState.Watch);
        disk.Signs.Should().Equal("the drive is hot (80 °C)");
    }

    [Fact]
    public void A_Drive_Whose_Health_Cannot_Be_Read_Is_Unknown_Never_Healthy()
    {
        var usb = new DiskReading(2, "WD Elements") { BusType = 7, HealthStatus = 5, Letters = new[] { "E:" } };
        var report = DriveHealthRules.Build(
            new DriveHealthInputs(new[] { Ssd(), Ssd(1, "D:"), usb }, Array.Empty<VolumeReading>(), Array.Empty<HealthEvent>()),
            Now);

        var disk = report.Disks.Single(d => d.Number == 2);
        disk.State.Should().Be(DriveHealthState.Unknown);
        disk.Short.Should().Be("USB bridge hides SMART");
        DriveHealthRules.Summary(report).Should().Be("2 healthy, 1 unknown (USB bridge hides SMART)");
    }

    [Fact]
    public void A_Drive_With_Unreadable_Health_But_Bad_Blocks_Is_Still_A_Warning()
    {
        var usb = new DiskReading(2, "WD Elements") { BusType = 7, Letters = new[] { "E:" } };

        Only(Inputs(usb, new[] { Event("disk", 7, disk: 2) })).State.Should().Be(DriveHealthState.Warning);
    }

    [Fact]
    public void Events_That_Name_No_Disk_Are_Collected_Apart_And_Never_More_Than_A_Watch()
    {
        var events = Enumerable.Range(0, 20).Select(_ => Event("storahci", 129)).Append(Event("disk", 51, disk: 7));
        var report = DriveHealthRules.Build(Inputs(Ssd(), events), Now);

        report.Disks.Should().HaveCount(2, "the event for disk 7, which is not attached now, is left out");
        var unnamed = report.Disks[1];
        unnamed.Number.Should().Be(DriveHealth.UnnamedDisk);
        unnamed.State.Should().Be(DriveHealthState.Watch);
        report.Disks[0].State.Should().Be(DriveHealthState.Healthy);
    }

    [Fact]
    public void All_Healthy_Reads_As_One_Short_Line()
    {
        var report = DriveHealthRules.Build(
            new DriveHealthInputs(new[] { Ssd(0, "C:"), Ssd(1, "D:"), Ssd(2, "E:") }, Array.Empty<VolumeReading>(), Array.Empty<HealthEvent>()),
            Now);

        DriveHealthRules.Summary(report).Should().Be("3 disks healthy");
    }

    [Fact]
    public void Event_Data_Is_Placed_On_Its_Disk_Or_Volume()
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [@"\Device\HarddiskVolume3"] = "C:",
            [@"\\?\Volume{f5b1280e-4843-4399-a499-1ae424a920fc}"] = "C:",
        };

        DriveHealthReader.Place(new[] { @"\Device\Harddisk1\DR2", "3", "0" }, aliases).Should().Be(((int?)1, (string?)null));
        DriveHealthReader.Place(new[] { "d:", @"\Device\HarddiskVolume12", "0" }, aliases).Should().Be(((int?)null, (string?)"D:"));
        DriveHealthReader.Place(new[] { @"\\?\Volume{f5b1280e-4843-4399-a499-1ae424a920fc}", @"\Device\HarddiskVolume3" }, aliases).Should().Be(((int?)null, (string?)"C:"));
        DriveHealthReader.Place(new[] { @"\Device\RaidPort0" }, aliases).Should().Be(((int?)null, (string?)null));
    }

    // ---- What to back up first ----

    [Fact]
    public void Known_Folders_On_The_Disk_Come_First_In_A_Fixed_Order_With_Downloads_Last()
    {
        var known = new[]
        {
            new BackupCandidate("Downloads", @"C:\Users\a\Downloads", 90 * GB),
            new BackupCandidate("Music", @"C:\Users\a\Music", 1 * GB),
            new BackupCandidate("Pictures", @"C:\Users\a\Pictures", 40 * GB),
            new BackupCandidate("Desktop", @"C:\Users\a\Desktop", 2 * GB),
            new BackupCandidate("Documents", @"C:\Users\a\Documents", 12 * GB),
            new BackupCandidate("Videos", @"D:\Videos", 300 * GB),
        };
        var top = new[] { new BackupCandidate(@"C:\Games", @"C:\Games", 500 * GB) };

        var order = DriveHealthRules.BackupOrder(new[] { "C:" }, known, top);

        order.Select(f => f.Name).Should().Equal("Documents", "Desktop", "Pictures", "Music", "Downloads");
        DriveHealthRules.BackupText(order.Take(3).ToList()).Should().Be("Documents (12 GB), Desktop (2 GB), Pictures (40 GB)");
    }

    [Fact]
    public void A_Disk_Without_Known_Folders_Names_Its_Largest_Top_Level_Folders_But_Not_Windows_Or_Programs()
    {
        var known = new[] { new BackupCandidate("Documents", @"C:\Users\a\Documents", 12 * GB) };
        var top = new[]
        {
            new BackupCandidate(@"D:\Program Files", @"D:\Program Files", 900 * GB),
            new BackupCandidate(@"D:\Photos", @"D:\Photos", 50 * GB),
            new BackupCandidate(@"D:\Games", @"D:\Games", 200 * GB),
            new BackupCandidate(@"D:\Old", @"D:\Old", null),
            new BackupCandidate(@"D:\$Recycle.Bin", @"D:\$Recycle.Bin", 5 * GB),
            new BackupCandidate(@"D:\Windows", @"D:\Windows", 30 * GB),
        };

        var order = DriveHealthRules.BackupOrder(new[] { "D:" }, known, top);

        order.Select(f => f.Path).Should().Equal(@"D:\Games", @"D:\Photos", @"D:\Old");
        DriveHealthRules.BackupText(order).Should().EndWith(@"D:\Old (size unknown)");
    }

    [Fact]
    public void The_Notice_Names_The_Disk_Its_Letters_The_Sign_And_What_To_Back_Up_First()
    {
        var disk = Only(Inputs(Ssd() with { PredictFailure = true }));
        var folders = new[]
        {
            new BackupCandidate("Documents", @"C:\Users\a\Documents", 12 * GB),
            new BackupCandidate("Desktop", @"C:\Users\a\Desktop", 2 * GB),
            new BackupCandidate("Pictures", @"C:\Users\a\Pictures", 40 * GB),
        };

        var notice = DriveHealthRules.FailingNotice(disk, folders);

        notice.Kind.Should().Be(NoticeKind.DriveFailing);
        notice.Elapsed.Should().Be(TimeSpan.Zero);
        notice.Title.Should().Be("C: may be failing");
        notice.Message.Should().Be("Disk 'Samsung SSD 970' (C:) predicts it will fail. Back up first: Documents (12 GB), Desktop (2 GB), Pictures (40 GB).");
        notice.OpenPath.Should().Be(@"C:\Users\a\Documents");
    }

    [Fact]
    public void The_Notice_Kind_Has_A_Title_And_A_Description()
    {
        INoticeService.TitleOf(NoticeKind.DriveFailing).Should().Be("Drive may be failing");
        INoticeService.DescriptionOf(NoticeKind.DriveFailing).Should().NotBeEmpty();
    }

    // ---- The service ----

    [Fact]
    public async Task A_Failing_Disk_Gets_One_Notice_In_Three_Days()
    {
        var now = Now;
        var notices = new Notices();
        var reads = 0;
        using var service = new DriveHealthService(
            notices,
            statePath: StateFile,
            read: _ =>
            {
                reads++;
                return Inputs(Ssd() with { PredictFailure = true });
            },
            whatToBackUp: (_, _) => new[] { new BackupCandidate("Documents", @"C:\Users\a\Documents", 12 * GB) },
            utcNow: () => now);

        var report = await service.CheckNowAsync();
        report.Disks.Single().State.Should().Be(DriveHealthState.Warning);
        service.Current.Should().BeSameAs(report);
        notices.Sent.Should().ContainSingle().Which.Kind.Should().Be(NoticeKind.DriveFailing);
        File.Exists(StateFile).Should().BeTrue("when the notice went out is remembered");

        now = Now.AddHours(6);
        await service.CheckNowAsync();
        now = Now.AddDays(2.9);
        await service.CheckNowAsync();
        notices.Sent.Should().HaveCount(1, "at most one notice in 3 days per disk");

        // A new run of the app remembers it too.
        using (var again = new DriveHealthService(notices, statePath: StateFile, read: _ => Inputs(Ssd() with { PredictFailure = true }), whatToBackUp: (_, _) => Array.Empty<BackupCandidate>(), utcNow: () => Now.AddDays(1)))
        {
            await again.CheckNowAsync();
        }

        notices.Sent.Should().HaveCount(1);

        now = Now.AddDays(3);
        await service.CheckNowAsync();
        notices.Sent.Should().HaveCount(2, "three days later it says so again");
        reads.Should().Be(4);
    }

    [Fact]
    public async Task A_Healthy_Or_Watched_Disk_Gets_No_Notice()
    {
        var notices = new Notices();
        using var service = new DriveHealthService(
            notices,
            statePath: StateFile,
            read: _ => Inputs(Ssd(), new[] { Event("disk", 153, disk: 0) }),
            whatToBackUp: (_, _) => throw new InvalidOperationException("not asked"),
            utcNow: () => Now);

        (await service.CheckNowAsync()).Disks.Single().State.Should().Be(DriveHealthState.Watch);
        notices.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Each_Check_Reports_Its_Result_On_The_Automatic_Page()
    {
        var features = new Features();
        var changed = 0;
        using var service = new DriveHealthService(null, features: features, statePath: StateFile, read: _ => Inputs(Ssd()), utcNow: () => Now);
        service.Changed += (_, _) => changed++;

        await service.CheckNowAsync();

        features.Reports.Should().Equal((AutomaticFeatureIds.HealthWatch, "1 disk healthy"));
        changed.Should().Be(1);
    }

    [Fact]
    public async Task The_Background_Check_Runs_When_The_Switch_Is_On_And_Not_When_It_Is_Off()
    {
        var timings = new DriveHealthTimings(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(50));

        var off = new Features { On = false };
        var offReads = 0;
        using (var service = new DriveHealthService(null, features: off, timings: timings, statePath: StateFile, read: _ =>
               {
                   Interlocked.Increment(ref offReads);
                   return Inputs(Ssd());
               }))
        {
            await service.StartAsync(CancellationToken.None);
            await Task.Delay(400);
            await service.StopAsync(CancellationToken.None);
        }

        offReads.Should().Be(0, "a feature that is off skips its runs");
        off.Reports.Should().BeEmpty();

        var on = new Features();
        var onReads = 0;
        using (var service = new DriveHealthService(null, features: on, timings: timings, statePath: StateFile, read: _ =>
               {
                   Interlocked.Increment(ref onReads);
                   return Inputs(Ssd());
               }))
        {
            await service.StartAsync(CancellationToken.None);
            var waited = 0;
            while (Volatile.Read(ref onReads) == 0 && waited < 5000)
            {
                await Task.Delay(20);
                waited += 20;
            }

            await service.StopAsync(CancellationToken.None);
        }

        onReads.Should().BeGreaterThan(0);
        on.Reports.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_Failed_Read_Does_Not_Stop_The_Watch()
    {
        var timings = new DriveHealthTimings(TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(30));
        var reads = 0;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var log = new Moq.Mock<ILogService>();
        log.Setup(l => l.Log(Moq.It.IsAny<Winhance.Core.Features.Common.Enums.LogLevel>(), Moq.It.IsAny<string>(), Moq.It.IsAny<Exception?>()))
            .Callback<Winhance.Core.Features.Common.Enums.LogLevel, string, Exception?>((_, message, _) => lines.Enqueue(message));
        using var service = new DriveHealthService(null, log: log.Object, timings: timings, statePath: StateFile, read: _ =>
        {
            if (Interlocked.Increment(ref reads) == 1)
            {
                throw new IOException("boom");
            }

            return Inputs(Ssd());
        });

        await service.StartAsync(CancellationToken.None);
        var waited = 0;
        while (service.Current.Checked == null && waited < 5000)
        {
            await Task.Delay(20);
            waited += 20;
        }

        await service.StopAsync(CancellationToken.None);

        service.Current.Disks.Should().ContainSingle();
        lines.Should().Contain(l => l.Contains("check failed: boom"));
    }

    // ---- This PC, read-only ----

    [Fact]
    public void The_Real_Reader_Reads_This_PC_Without_Changing_Anything()
    {
        if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            // SMART, the reliability counters and the dirty bit need the rights the app runs with.
            return;
        }

        var inputs = DriveHealthReader.Read(CancellationToken.None);
        var report = DriveHealthRules.Build(inputs, DateTime.UtcNow);

        foreach (var d in inputs.Disks)
        {
            _output.WriteLine($"disk {d.Number} '{d.Name}' bus={d.BusType} media={d.MediaType} health={d.HealthStatus} op=[{string.Join(",", d.OperationalStatus)}] predict={d.PredictFailure?.ToString() ?? "n/a"} temp={d.Temperature}/{d.TemperatureMax} wear={d.Wear} rErr={d.ReadErrorsUncorrected} wErr={d.WriteErrorsUncorrected} letters={string.Join(",", d.Letters)}");
        }

        foreach (var v in inputs.Volumes)
        {
            _output.WriteLine($"volume {v.Letter} disk={v.Disk} dirty={v.Dirty?.ToString() ?? "n/a"}");
        }

        foreach (var g in inputs.Events.GroupBy(e => (e.Provider, e.Id, e.Disk, e.Letter)))
        {
            _output.WriteLine($"event {g.Key.Provider} {g.Key.Id} disk={g.Key.Disk} letter={g.Key.Letter}: {g.Count()}");
        }

        foreach (var p in inputs.Problems)
        {
            _output.WriteLine($"could not read: {p}");
        }

        foreach (var d in report.Disks)
        {
            _output.WriteLine($"{d.Label} '{d.Name}': {d.State}; {string.Join("; ", d.Signs)}");
        }

        _output.WriteLine("summary: " + DriveHealthRules.Summary(report));

        inputs.Disks.Should().NotBeEmpty();
        inputs.Events.Count.Should().BeLessThanOrEqualTo(DriveHealthReader.EventCap);
    }

    private sealed class Notices : INoticeService
    {
        public List<Notice> Sent { get; } = new();

        public event EventHandler<Notice>? Posted
        {
            add { }
            remove { }
        }

        public IReadOnlyList<NoticeKind> Kinds => Enum.GetValues<NoticeKind>();

        public bool IsEnabled(NoticeKind kind) => true;

        public void SetEnabled(NoticeKind kind, bool enabled)
        {
        }

        public void Post(Notice notice) => Sent.Add(notice);
    }

    private sealed class Features : IAutomaticFeatures
    {
        private readonly object _gate = new();
        private readonly List<(string Id, string Result)> _reports = new();

        public bool On { get; init; } = true;

        public List<(string Id, string Result)> Reports
        {
            get
            {
                lock (_gate)
                {
                    return _reports.ToList();
                }
            }
        }

        public IReadOnlyList<AutomaticFeatureInfo> All => Array.Empty<AutomaticFeatureInfo>();

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public DateTime? PausedUntil => null;

        public bool IsOn(string id) => On;

        public void SetOn(string id, bool on)
        {
        }

        public void Report(string id, string result)
        {
            lock (_gate)
            {
                _reports.Add((id, result));
            }
        }

        public void PauseFor(TimeSpan duration)
        {
        }

        public void PauseUntilResumed()
        {
        }

        public void ResumeAll()
        {
        }
    }
}
