using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>Self-maintenance (2.3, plan Z15): the app clears its own leftovers, once a day, idle and on mains power.
/// Every test works in its own folder under the temporary folder; the real logs, temp and index folders are never
/// touched.</summary>
public sealed class SelfMaintenanceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-selfmaint-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly Mock<IAutomaticFeatures> _features = new();
    private readonly List<string> _reports = new();
    private DateTime _now = DateTime.UtcNow;
    private TimeSpan _idle = TimeSpan.FromHours(1);
    private bool _onAc = true;
    private bool _switchOn = true;

    public SelfMaintenanceTests()
    {
        Directory.CreateDirectory(Logs);
        Directory.CreateDirectory(Temp);
        Directory.CreateDirectory(Index);
        _features.Setup(f => f.IsOn(It.IsAny<string>())).Returns(() => _switchOn);
        _features.Setup(f => f.Report(AutomaticFeatureIds.SelfMaintenance, It.IsAny<string>()))
            .Callback<string, string>((_, r) =>
            {
                lock (_reports)
                {
                    _reports.Add(r);
                }
            });
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    private string Logs => Path.Combine(_dir, "logs");

    private string Temp => Path.Combine(_dir, "temp");

    private string Index => Path.Combine(_dir, "index");

    private string StateFile => Path.Combine(_dir, "state", "self-maintenance.json");

    private static readonly SelfMaintenanceTimings Short =
        new(TimeSpan.Zero, TimeSpan.FromMilliseconds(50), TimeSpan.FromMinutes(10), TimeSpan.FromHours(24));

    private SelfMaintenanceService Service(IBackgroundWork? work = null, SelfMaintenanceTimings? timings = null) =>
        new(
            log: null,
            features: _features.Object,
            work: work,
            timings: timings ?? Short,
            logsFolder: Logs,
            tempFolder: Temp,
            indexFolder: Index,
            idleTime: () => _idle,
            onAcPower: () => _onAc,
            utcNow: () => _now,
            statePath: StateFile);

    /// <summary>A file of <paramref name="size"/> bytes last written <paramref name="age"/> ago.</summary>
    private string MakeFile(string path, TimeSpan age, int size = 100)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        Age(path, age);
        return path;
    }

    /// <summary>A folder with a few files inside, all of it last written and created <paramref name="age"/> ago.</summary>
    private string MakeFolder(string path, TimeSpan age)
    {
        Directory.CreateDirectory(Path.Combine(path, "sub"));
        File.WriteAllBytes(Path.Combine(path, "a.bin"), new byte[1000]);
        File.WriteAllBytes(Path.Combine(path, "sub", "b.bin"), new byte[500]);
        Age(path, age);
        return path;
    }

    /// <summary>Sets the write and creation times of a file, or of a folder and everything inside it.</summary>
    private void Age(string path, TimeSpan age)
    {
        var when = _now - age;
        if (Directory.Exists(path))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories).Reverse())
            {
                Age(entry, age);
            }

            Directory.SetLastWriteTimeUtc(path, when);
            Directory.SetCreationTimeUtc(path, when);
            return;
        }

        File.SetLastWriteTimeUtc(path, when);
        File.SetCreationTimeUtc(path, when);
    }

    private string Log(string stamp, TimeSpan age, int size = 100) => MakeFile(Path.Combine(Logs, $"winhance_{stamp}.log"), age, size);

    // ---- Logs ----

    [Fact]
    public async Task Logs_Older_Than_30_Days_Are_Deleted_And_Recent_Ones_Kept()
    {
        var old1 = Log("20261001_080000", TimeSpan.FromDays(60));
        var old2 = Log("20261101_080000", TimeSpan.FromDays(31));
        var month = Log("20261120_080000", TimeSpan.FromDays(20));
        var current = Log("20261211_080000", TimeSpan.FromMinutes(5));
        var other = MakeFile(Path.Combine(Logs, "other-program.log"), TimeSpan.FromDays(90));

        var result = await Service().RunNowAsync();

        File.Exists(old1).Should().BeFalse();
        File.Exists(old2).Should().BeFalse();
        File.Exists(month).Should().BeTrue();
        File.Exists(current).Should().BeTrue();
        File.Exists(other).Should().BeTrue("only the app's own logs are cleared");
        result.Logs.Items.Should().Be(2);
        result.Logs.Bytes.Should().Be(200);
        result.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task The_Newest_Log_Is_Kept_However_Old()
    {
        var older = Log("20260101_080000", TimeSpan.FromDays(90));
        var newest = Log("20260102_080000", TimeSpan.FromDays(80));

        await Service().RunNowAsync();

        File.Exists(older).Should().BeFalse();
        File.Exists(newest).Should().BeTrue("it is the one being written");
    }

    [Fact]
    public async Task Logs_Over_The_Size_Cap_Lose_The_Oldest_First_But_Never_The_Newest_Or_A_Recent_One()
    {
        var d5 = Log("5", TimeSpan.FromDays(5), 400);
        var d4 = Log("4", TimeSpan.FromDays(4), 400);
        var d3 = Log("3", TimeSpan.FromDays(3), 400);
        var d2 = Log("2", TimeSpan.FromDays(2), 400);
        var recent = Log("r", TimeSpan.FromMinutes(30), 400);
        var newest = Log("n", TimeSpan.FromMinutes(1), 400);
        var service = Service();
        service.LogCap = 1000;

        var result = await service.RunNowAsync();

        // 2400 bytes: the three oldest go (1200 left), then d2 (800 left); the recent and newest stay.
        new[] { d5, d4, d3, d2 }.Should().OnlyContain(f => !File.Exists(f));
        File.Exists(recent).Should().BeTrue("written in the last hour");
        File.Exists(newest).Should().BeTrue();
        result.Logs.Items.Should().Be(4);
        result.Logs.Bytes.Should().Be(1600);
    }

    [Fact]
    public async Task Logs_Under_The_Size_Cap_Stay()
    {
        var a = Log("a", TimeSpan.FromDays(5), 400);
        var b = Log("b", TimeSpan.FromDays(4), 400);
        var service = Service();
        service.LogCap = 1000;

        var result = await service.RunNowAsync();

        File.Exists(a).Should().BeTrue();
        File.Exists(b).Should().BeTrue();
        result.Items.Should().Be(0);
        result.Summary.Should().Be("Nothing to clear");
    }

    // ---- Temporary folder ----

    [Fact]
    public async Task The_Apps_Old_Temp_Leftovers_Are_Cleared_And_Nothing_Else()
    {
        var old = TimeSpan.FromDays(3);
        var update = MakeFolder(Path.Combine(Temp, "Winhance-FS-Update-0123abcd"), old);
        var download = MakeFolder(Path.Combine(Temp, "Winhance_SomeApp_99ff"), old);
        var drivers = MakeFolder(Path.Combine(Temp, "WinhanceDrivers_1234"), old);
        var winget = MakeFolder(Path.Combine(Temp, "WinhanceTemp"), old);
        var ps1 = MakeFile(Path.Combine(Temp, "winhance_abc.ps1"), old);
        var reg = MakeFile(Path.Combine(Temp, "winhance_def.reg"), old);

        var wim = MakeFolder(Path.Combine(Temp, "WinhanceWIM"), TimeSpan.FromDays(100));
        var otherFolder = MakeFolder(Path.Combine(Temp, "SomeOtherProgram"), TimeSpan.FromDays(100));
        var nearMiss = MakeFolder(Path.Combine(Temp, "WinhanceTempX"), TimeSpan.FromDays(100));
        var otherScript = MakeFile(Path.Combine(Temp, "setup_abc.ps1"), TimeSpan.FromDays(100));
        var otherExt = MakeFile(Path.Combine(Temp, "winhance_abc.txt"), TimeSpan.FromDays(100));
        var fileNamedLikeFolder = MakeFile(Path.Combine(Temp, "Winhance_Windows.iso"), TimeSpan.FromDays(100));

        var result = await Service().RunNowAsync();

        new[] { update, download, drivers, winget }.Should().OnlyContain(d => !Directory.Exists(d));
        new[] { ps1, reg }.Should().OnlyContain(f => !File.Exists(f));
        Directory.Exists(wim).Should().BeTrue("the WIM Utility folder is the user's");
        File.Exists(Path.Combine(wim, "a.bin")).Should().BeTrue();
        Directory.Exists(otherFolder).Should().BeTrue();
        Directory.Exists(nearMiss).Should().BeTrue();
        File.Exists(otherScript).Should().BeTrue();
        File.Exists(otherExt).Should().BeTrue();
        File.Exists(fileNamedLikeFolder).Should().BeTrue("Winhance_* is a folder pattern");
        result.Temp.Items.Should().Be(6);
        result.Temp.Bytes.Should().Be((4 * 1500) + 200);
    }

    [Fact]
    public async Task Fresh_Temp_Leftovers_And_Folders_With_Something_New_Inside_Stay()
    {
        var fresh = MakeFolder(Path.Combine(Temp, "Winhance-FS-Update-fresh"), TimeSpan.FromHours(30));
        var freshScript = MakeFile(Path.Combine(Temp, "winhance_new.ps1"), TimeSpan.FromHours(1));
        var busy = MakeFolder(Path.Combine(Temp, "Winhance_busy"), TimeSpan.FromDays(5));
        File.SetLastWriteTimeUtc(Path.Combine(busy, "sub", "b.bin"), _now - TimeSpan.FromMinutes(10));

        // An extracted file keeps an old write time but is new.
        var extracted = MakeFolder(Path.Combine(Temp, "WinhanceDrivers_extracted"), TimeSpan.FromDays(400));
        File.SetCreationTimeUtc(Path.Combine(extracted, "a.bin"), _now - TimeSpan.FromMinutes(1));

        var result = await Service().RunNowAsync();

        Directory.Exists(fresh).Should().BeTrue();
        File.Exists(freshScript).Should().BeTrue();
        File.Exists(Path.Combine(busy, "a.bin")).Should().BeTrue("a file inside was written 10 minutes ago");
        File.Exists(Path.Combine(extracted, "sub", "b.bin")).Should().BeTrue();
        result.Temp.Items.Should().Be(0);
    }

    [Fact]
    public async Task A_Link_Inside_A_Temp_Leftover_Is_Removed_Without_Touching_What_It_Points_To()
    {
        var outside = Path.Combine(_dir, "user-files");
        var precious = MakeFile(Path.Combine(outside, "precious.txt"), TimeSpan.FromDays(10));
        var folder = MakeFolder(Path.Combine(Temp, "Winhance_withlink"), TimeSpan.FromDays(5));
        var link = Path.Combine(folder, "link");
        using (var mklink = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
               {
                   CreateNoWindow = true,
                   UseShellExecute = false,
                   RedirectStandardOutput = true,
               })!)
        {
            await mklink.WaitForExitAsync();
            mklink.ExitCode.Should().Be(0, "a junction needs no admin rights");
        }

        Age(precious, TimeSpan.FromDays(10));
        Directory.SetLastWriteTimeUtc(folder, _now - TimeSpan.FromDays(5));
        Directory.SetCreationTimeUtc(folder, _now - TimeSpan.FromDays(5));

        var result = await Service().RunNowAsync();

        File.Exists(precious).Should().BeTrue("a link is never followed");
        Directory.Exists(folder).Should().BeFalse();
        result.Temp.Items.Should().Be(1);
        result.Temp.Bytes.Should().Be(1500, "only the folder's own files count");
    }

    // ---- Index leftovers ----

    [Fact]
    public async Task Set_Aside_Index_Files_Go_After_Their_Age_And_The_Indexes_Stay()
    {
        var damagedOld = MakeFile(Path.Combine(Index, "search-index.bin.damaged"), TimeSpan.FromDays(15));
        var damagedNew = MakeFile(Path.Combine(Index, "content-index.bin.damaged"), TimeSpan.FromDays(10));
        var tmpOld = MakeFile(Path.Combine(Index, "search-index.bin.tmp"), TimeSpan.FromDays(2));
        var tmpNew = MakeFile(Path.Combine(Index, "content-index.bin.tmp"), TimeSpan.FromHours(2));
        var catalogDamaged = MakeFile(Path.Combine(Index, "catalogs", "BEEF-0001.wfscat.damaged"), TimeSpan.FromDays(20));
        var catalogTmp = MakeFile(Path.Combine(Index, "catalogs", "BEEF-0001.wfscat.123.tmp"), TimeSpan.FromDays(3));
        var indexFile = MakeFile(Path.Combine(Index, "search-index.bin"), TimeSpan.FromDays(100));
        var catalog = MakeFile(Path.Combine(Index, "catalogs", "BEEF-0001.wfscat"), TimeSpan.FromDays(100));
        var deeper = MakeFile(Path.Combine(Index, "memory-history", "old.tmp"), TimeSpan.FromDays(100));

        var result = await Service().RunNowAsync();

        new[] { damagedOld, tmpOld, catalogDamaged, catalogTmp }.Should().OnlyContain(f => !File.Exists(f));
        new[] { damagedNew, tmpNew, indexFile, catalog, deeper }.Should().OnlyContain(f => File.Exists(f));
        result.Index.Items.Should().Be(4);
        result.Index.Bytes.Should().Be(400);
    }

    // ---- Files in use, summary, report ----

    [Fact]
    public async Task A_File_In_Use_Is_Skipped_And_The_Run_Goes_On()
    {
        var lockedLog = Log("1", TimeSpan.FromDays(40));
        var oldLog = Log("2", TimeSpan.FromDays(39));
        Log("3", TimeSpan.FromMinutes(1));
        var folder = MakeFolder(Path.Combine(Temp, "Winhance_locked"), TimeSpan.FromDays(5));
        var lockedInFolder = Path.Combine(folder, "a.bin");
        var damaged = MakeFile(Path.Combine(Index, "x.damaged"), TimeSpan.FromDays(30));

        SelfMaintenanceResult result;
        using (new FileStream(lockedLog, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (new FileStream(lockedInFolder, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            result = await Service().RunNowAsync();
        }

        File.Exists(lockedLog).Should().BeTrue();
        File.Exists(oldLog).Should().BeFalse();
        File.Exists(lockedInFolder).Should().BeTrue();
        File.Exists(Path.Combine(folder, "sub", "b.bin")).Should().BeFalse("the rest of the folder is cleared");
        File.Exists(damaged).Should().BeFalse("a step after a skipped file still runs");
        result.Logs.Should().Be(new SelfMaintenanceStep(1, 100, 1, null));
        result.Temp.Items.Should().Be(0);
        result.Temp.Skipped.Should().Be(1);
        result.Temp.Bytes.Should().Be(500);
        result.Index.Items.Should().Be(1);
        result.Complete.Should().BeTrue();
        result.Summary.Should().Contain("2 in use, left for next time");
    }

    [Fact]
    public async Task The_Result_Goes_To_The_Automatic_Page_And_Is_Remembered()
    {
        Log("1", TimeSpan.FromDays(40), 2048);
        Log("2", TimeSpan.FromMinutes(1));
        MakeFolder(Path.Combine(Temp, "Winhance_x"), TimeSpan.FromDays(3));
        var service = Service();
        var changed = 0;
        service.Changed += (_, _) => Interlocked.Increment(ref changed);

        var result = await service.RunNowAsync();

        result.Summary.Should().Be("Cleared 1 old log (2 KB), 1 leftover temp item (1.5 KB)");
        result.Items.Should().Be(2);
        result.Bytes.Should().Be(2048 + 1500);
        _reports.Should().Equal(result.Summary);
        changed.Should().Be(1);
        service.Last.Should().Be(result);

        var restarted = Service();
        restarted.Last.Should().Be(result, "the last run is remembered across starts");
        restarted.LastRun.Should().Be(result.Ran);
    }

    [Fact]
    public async Task Nothing_To_Clear_Says_So()
    {
        var result = await Service().RunNowAsync();

        result.Summary.Should().Be("Nothing to clear");
        _reports.Should().Equal("Nothing to clear");
    }

    [Fact]
    public async Task Missing_Folders_Are_Not_A_Problem()
    {
        Directory.Delete(Logs);
        Directory.Delete(Temp);
        Directory.Delete(Index);

        var result = await Service().RunNowAsync();

        result.Summary.Should().Be("Nothing to clear");
        result.Complete.Should().BeTrue();
    }

    [Fact]
    public async Task Run_Now_Runs_Even_When_Off_On_Battery_And_In_Use()
    {
        _switchOn = false;
        _onAc = false;
        _idle = TimeSpan.Zero;
        var old = Log("1", TimeSpan.FromDays(40));
        Log("2", TimeSpan.FromMinutes(1));

        await Service().RunNowAsync();

        File.Exists(old).Should().BeFalse();
    }

    // ---- When it runs ----

    [Fact]
    public async Task It_Runs_Only_When_Switched_On_On_Mains_Power_And_Idle()
    {
        var service = Service();

        _switchOn = false;
        (await service.TickAsync(CancellationToken.None)).Should().BeFalse("switched off");
        _switchOn = true;
        _onAc = false;
        (await service.TickAsync(CancellationToken.None)).Should().BeFalse("on battery");
        _onAc = true;
        _idle = TimeSpan.FromMinutes(9);
        (await service.TickAsync(CancellationToken.None)).Should().BeFalse("the PC is in use");
        File.Exists(StateFile).Should().BeFalse("nothing touches the disk before the checks pass");

        _idle = TimeSpan.FromMinutes(10);
        (await service.TickAsync(CancellationToken.None)).Should().BeTrue();
        _reports.Should().HaveCount(1);
    }

    [Fact]
    public async Task It_Runs_Once_A_Day_Across_Restarts()
    {
        var service = Service();
        (await service.TickAsync(CancellationToken.None)).Should().BeTrue();
        (await service.TickAsync(CancellationToken.None)).Should().BeFalse("it ran a moment ago");

        _now += TimeSpan.FromHours(23);
        (await Service().TickAsync(CancellationToken.None)).Should().BeFalse("a restart does not make it run again the same day");

        _now += TimeSpan.FromHours(2);
        (await service.TickAsync(CancellationToken.None)).Should().BeTrue("a day has passed");
        _reports.Should().HaveCount(2);
    }

    [Fact]
    public async Task Pausing_Background_Work_Stops_It_Between_Files_And_The_Day_Is_Not_Counted()
    {
        var old = Log("1", TimeSpan.FromDays(40));
        Log("2", TimeSpan.FromMinutes(1));
        using var paused = new CancellationTokenSource();
        paused.Cancel();
        var job = new Mock<IBackgroundJobHandle>();
        job.SetupGet(j => j.Paused).Returns(paused.Token);
        var work = new Mock<IBackgroundWork>();
        work.Setup(w => w.Begin("Self-maintenance")).Returns(job.Object);
        var service = Service(work.Object);

        (await service.TickAsync(CancellationToken.None)).Should().BeTrue();

        File.Exists(old).Should().BeTrue();
        service.Last!.Complete.Should().BeFalse();
        service.Last.Summary.Should().Contain("stopped early");
        service.LastRun.Should().BeNull("a run that stopped early is finished at the next check");
        job.Verify(j => j.Dispose(), Times.Once);
    }

    [Fact]
    public async Task Going_On_Battery_Stops_A_Run()
    {
        var old = Log("1", TimeSpan.FromDays(40));
        Log("2", TimeSpan.FromMinutes(1));
        var calls = 0;
        var service = new SelfMaintenanceService(
            features: _features.Object,
            timings: Short,
            logsFolder: Logs,
            tempFolder: Temp,
            indexFolder: Index,
            idleTime: () => _idle,
            onAcPower: () => Interlocked.Increment(ref calls) == 1, // on mains for the check, then on battery
            utcNow: () => _now,
            statePath: StateFile);

        (await service.TickAsync(CancellationToken.None)).Should().BeTrue();

        File.Exists(old).Should().BeTrue();
        service.Last!.Complete.Should().BeFalse();
    }

    [Fact]
    public async Task The_Background_Loop_Runs_It_By_Itself()
    {
        var old = Log("1", TimeSpan.FromDays(40));
        Log("2", TimeSpan.FromMinutes(1));
        using var service = Service();
        var ran = new TaskCompletionSource();
        service.Changed += (_, _) => ran.TrySetResult();

        await service.StartAsync(CancellationToken.None);
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await service.StopAsync(CancellationToken.None);

        File.Exists(old).Should().BeFalse();
        _reports.Should().HaveCount(1, "once a day, however often it checks");
    }

    [Theory]
    [InlineData("Winhance-FS-Update-abc", true, true)]
    [InlineData("winhance_app_1", true, true)]
    [InlineData("WinhanceDrivers_x", true, true)]
    [InlineData("WinhanceTemp", true, true)]
    [InlineData("WinhanceWIM", true, false)]
    [InlineData("WinhanceTemp2", true, false)]
    [InlineData("Winhance", true, false)]
    [InlineData("winhance_x.ps1", false, true)]
    [InlineData("Winhance_x.REG", false, true)]
    [InlineData("winhance_x.ps1.bak", false, false)]
    [InlineData("winhance_x.log", false, false)]
    [InlineData("Winhance_x", false, false)]
    public void Temp_Names_Are_Matched_Exactly(string name, bool isFolder, bool expected) =>
        SelfMaintenanceService.IsAppTempEntry(name, isFolder).Should().Be(expected);
}
