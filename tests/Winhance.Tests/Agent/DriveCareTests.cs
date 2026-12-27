using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Agent.DriveCare;

/// <summary>
/// Drive care (agent contract WF-09, WF-25 to WF-27, WF-33, WF-34, WF-38 and the waking-up part of WF-02), on a made-up PC
/// (<see cref="FakePc"/>). The last test only reads the real one.
/// </summary>
public sealed class DriveCareTests : IDisposable
{
    private readonly FakePc _pc = new();

    public void Dispose() => _pc.Dispose();

    private static async Task Eventually(Func<bool> so, string because)
    {
        for (var i = 0; i < 400 && !so(); i++)
        {
            await Task.Delay(10);
        }

        so().Should().BeTrue(because);
    }

    // ---- WF-02: sleep and resume ----

    [Fact]
    public async Task A_Drive_Swapped_While_The_Pc_Slept_Is_Seen_Within_Five_Seconds_Of_Waking_Up()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        using var watch = new VolumeWatchService(_pc.Volumes);
        await watch.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        var seen = new TaskCompletionSource<DateTime>();
        _pc.Volumes.Changed += (_, _) => seen.TrySetResult(DateTime.UtcNow);

        // The lid closes, B replaces A under the same letter, the lid opens. Messages keep coming while disks spin up.
        _pc.SwapQuietly(@"Q:\", "Media B", 1);
        var woke = DateTime.UtcNow;
        watch.Power(0x12);
        using var storm = new Timer(_ => watch.Ring(), null, 0, 200);

        (await seen.Task.WaitAsync(TimeSpan.FromSeconds(10)) - woke).Should().BeLessThan(TimeSpan.FromSeconds(5));
        await watch.StopAsync(CancellationToken.None);
        var now = _pc.Volumes.Current();
        now.Volumes.Single(v => v.Id == a).IsOnline.Should().BeFalse("its old paths are no longer its own");
        now.Volumes.Single(v => v.IsOnline).DisplayName.Should().Be("Media B");
    }

    // ---- WF-09: storage health stop ----

    [Fact]
    public void An_Error_Pauses_Its_Own_Drive_Only_And_One_Error_Is_Not_A_Failing_Disk()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var b = _pc.Connect(@"R:\", "Media B", 2);
        _pc.Health.Of(a).State.Should().Be(VolumeIoState.Healthy);

        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Error, 1);

        var health = _pc.Health.Of(a);
        health.State.Should().Be(VolumeIoState.Stop);
        health.ErrorEvents.Should().Be(1);
        health.PausedUntilUtc.Should().Be(_pc.Now + VolumeHealthService.Pause);
        health.Reason.Should().Contain("does not mean");
        _pc.Health.Of(b).State.Should().Be(VolumeIoState.Healthy, "an unrelated disk's error does not poison it");
        DriveRules.Io(online: true, errorOnSameGeneration: true).Should().Be("pause_io"); // CASE-09
        DriveRules.Io(online: false, errorOnSameGeneration: false).Should().Be("offline_only"); // CASE-04

        _pc.Now += VolumeHealthService.Pause;
        _pc.Health.Of(a).State.Should().Be(VolumeIoState.Watch, "the pause ends by itself");
    }

    [Fact]
    public void What_Was_Logged_Before_This_Connection_Is_Not_The_Drives_Own()
    {
        var gone = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Error, 1, times: 6);
        _pc.Log.Insert(0, new StorageEvent(_pc.Now, StorageSignal.Error, null, "Q:"));
        _pc.Health.Of(gone).State.Should().Be(VolumeIoState.Stop);
        _pc.Say(StorageSignal.Removed, 1);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Disconnect(@"Q:\");
        var away = _pc.Health.Of(gone);
        away.State.Should().Be(VolumeIoState.Unknown);
        away.Reason.Should().Contain("without being ejected");

        // Another disk gets the same letter and the same disk number.
        var next = _pc.Connect(@"Q:\", "Media B", 1);

        _pc.Health.Of(next).State.Should().Be(VolumeIoState.Healthy);
        _pc.Health.Of(next).ErrorEvents.Should().Be(0);
    }

    [Fact]
    public async Task A_Drive_That_Kept_Having_Errors_Stays_Stopped_When_It_Drops_Off_And_Comes_Back()
    {
        var a = _pc.Connect(_pc.Home, "Media A", 1);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Error, 1, times: 6);
        _pc.Health.Of(a).State.Should().Be(VolumeIoState.Stop);
        _pc.Say(StorageSignal.Removed, 1);
        _pc.Disconnect(_pc.Home);
        _pc.Volumes.Current();
        _pc.Now += TimeSpan.FromSeconds(6);
        _pc.Connect(_pc.Home, "Media A", 1).Should().Be(a);

        _pc.Health.Of(a).Should().Match<VolumeHealth>(h => h.State == VolumeIoState.Stop && h.ErrorEvents == 6 && h.PausedUntilUtc == null && h.Reason.Contains("before it was last plugged in"));
        await _pc.Speeds.Invoking(s => s.MeasureAsync(a, SpeedTest.SmallestBudget, null, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>();
        _pc.Samples.Should().Be(0);
        _pc.Invoking(p => p.Leases.Take(a, VolumeLeaseKind.Read, "scan")).Should().Throw<IOException>();
        _pc.NewHealth().Of(a).State.Should().Be(VolumeIoState.Stop, "the check before a backup is another program");

        // Another drive in the same place, then this one again.
        var b = _pc.Connect(_pc.Home, "Media B", 1);
        _pc.Health.Of(b).State.Should().Be(VolumeIoState.Healthy);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Connect(_pc.Home, "Media A", 1);
        _pc.Health.Of(a).State.Should().Be(VolumeIoState.Stop);
        _pc.Health.CheckAgain(a).State.Should().Be(VolumeIoState.Healthy, "a fresh check is what clears it");
        _pc.NewHealth().Of(a).State.Should().Be(VolumeIoState.Healthy);
    }

    [Fact]
    public void Errors_Nobody_Looked_At_Count_After_A_Reconnect_And_Being_Pulled_Out_Is_No_Error_Of_The_Disk()
    {
        // One error each time it is connected, seen by nobody before it drops off again.
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        for (var n = 0; n < 2; n++)
        {
            _pc.Health.Of(a);
            _pc.Now += TimeSpan.FromMinutes(20);
            _pc.Say(StorageSignal.Error, 1);
            _pc.Now += TimeSpan.FromSeconds(1);
            _pc.Say(StorageSignal.Removed, 1);
            _pc.Disconnect(@"Q:\");
            _pc.Volumes.Current();
            _pc.Now += TimeSpan.FromMinutes(20);
            _pc.Connect(@"Q:\", "Media A", 1);
            _pc.Health.Of(a).State.Should().Be(n == 0 ? VolumeIoState.Watch : VolumeIoState.Stop, "one error is not a failing disk, one each time is");
        }

        // A healthy drive pulled out while something was written: Windows logs what it could not write any more.
        var b = _pc.Connect(@"R:\", "Media B", 2);
        _pc.Health.Of(b);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Removed, 2);
        _pc.Say(StorageSignal.Error, 2, times: 3);
        _pc.Disconnect(@"R:\");
        _pc.Volumes.Current();
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Connect(@"R:\", "Media B", 2);
        _pc.Health.Of(b).State.Should().Be(VolumeIoState.Healthy);

        _pc.Now += VolumeHealthService.Window;
        _pc.Health.Of(a).State.Should().Be(VolumeIoState.Healthy, "a day later it no longer counts");
    }

    [Fact]
    public void A_Reset_Counts_Only_For_A_Disk_That_Is_Alone_On_Its_Port()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Log.Add(new StorageEvent(_pc.Now, StorageSignal.Reset, @"\Device\RaidPort1", null));
        _pc.Health.Of(a).RetryEvents.Should().Be(1);

        _pc.Connect(@"R:\", "Media B", 2);
        _pc.Attached[2] = _pc.Attached[2] with { Port = @"\Device\RaidPort1" };
        _pc.Now += TimeSpan.FromMinutes(1);

        _pc.Health.Of(a).State.Should().Be(VolumeIoState.Healthy, "Windows does not say which of the two disks it was");
    }

    [Fact]
    public void Repeated_Retries_Stop_A_Drive_Until_It_Answers_A_Fresh_Check()
    {
        var id = _pc.Connect(_pc.Home, "System", 0, external: false);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Retry, 0);
        _pc.Health.Of(id).Should().Match<VolumeHealth>(h => h.State == VolumeIoState.Watch && h.RetryEvents == 1);
        _pc.Say(StorageSignal.Retry, 0, VolumeHealthService.ManyRetries - 1);
        _pc.Now += TimeSpan.FromHours(2);
        _pc.Health.Of(id).State.Should().Be(VolumeIoState.Stop, "time alone does not clear a drive that keeps having trouble");
        _pc.Invoking(p => p.Leases.Take(id, VolumeLeaseKind.Read, "scan")).Should().Throw<IOException>();

        _pc.Health.CheckAgain(id).State.Should().Be(VolumeIoState.Healthy);
        _pc.NewHealth().Of(id).State.Should().Be(VolumeIoState.Healthy, "the MCP server sees the user's check too");
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Retry, 0);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Health.Of(id).State.Should().Be(VolumeIoState.Watch, "new signs count again");
    }

    [Fact]
    public void What_Cannot_Be_Told_Is_Unknown_And_Never_Healthy()
    {
        var id = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.LogReadable = false;
        _pc.Health.Of(id).State.Should().Be(VolumeIoState.Unknown);
        _pc.LogReadable = true;
        _pc.Attached.Clear();
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Health.Of(id).State.Should().Be(VolumeIoState.Unknown);
        _pc.Health.Of("vol-none").State.Should().Be(VolumeIoState.Unknown);
    }

    [Fact]
    public void The_Apps_Own_Drive_Check_Is_Worth_Watching()
    {
        var id = _pc.Connect(@"Q:\", "Media A", 1);
        var verdict = new Moq.Mock<IDiskVerdict>();
        verdict.Setup(v => v.Concern(1, _pc.Attached[1].ArrivedUtc)).Returns("The drive health check noticed: hot.");

        _pc.NewHealth(verdict.Object).Of(id).Should().Match<VolumeHealth>(h => h.State == VolumeIoState.Watch && h.Reason.Contains("hot"));
    }

    // Entries as Windows 11 writes them.
    [Theory]
    [InlineData(51, StorageSignal.Retry, @"\Device\Harddisk1\DR2", null, @"\Device\Harddisk1\DR2")]
    [InlineData(153, StorageSignal.Retry, @"\Device\Harddisk1\DR54", null, @"\Device\Harddisk1\DR54", "0x0", @"\Device\0000026d")]
    [InlineData(129, StorageSignal.Reset, @"\Device\RaidPort3", null, @"\Device\RaidPort3")]
    [InlineData(140, StorageSignal.Error, null, @"\Device\HarddiskVolume7", "D:", @"\Device\HarddiskVolume7")]
    [InlineData(55, StorageSignal.Error, null, "D:", "d:", "Backup")]
    [InlineData(158, null, @"\Device\Harddisk3\DR3", null, @"\Device\Harddisk3\DR3")]
    public void An_Event_Names_Its_Disk_Or_Volume(int id, StorageSignal? signal, string? device, string? volume, params string[] values)
    {
        SystemStorageSignals.SignalOf(id).Should().Be(signal);
        SystemStorageSignals.Place(values).Should().Be((device, volume));
    }

    [Fact]
    public async Task Removal_Cancels_Its_Readers_And_What_They_Read_No_Longer_Counts()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var b = _pc.Connect(@"R:\", "Media B", 2);
        using var reader = _pc.Leases.Take(a, VolumeLeaseKind.Read, "Inventory");
        using var other = _pc.Leases.Take(b, VolumeLeaseKind.Read, "Hash");
        _pc.Leases.Of(a).Should().ContainSingle(l => l.Holder == "Inventory" && l.Generation == 1);
        var plan = _pc.Eject.Plan(b).Plan;
        plan.Should().BeNull("it is being read");

        // A is pulled out; another disk takes its letter at once.
        _pc.Connect(@"Q:\", "Media C", 1);

        await Eventually(() => reader.Lost.IsCancellationRequested, "the reader is told without asking");
        reader.Verdict().Should().Be("invalidate"); // CASE-14
        reader.Invoking(r => r.ThrowIfLost()).Should().Throw<DriveNotFoundException>();
        other.Verdict().Should().Be("ok");
        _pc.Invoking(p => p.Leases.Take(a, VolumeLeaseKind.Write, "copy")).Should().Throw<DriveNotFoundException>();

        // A comes back: the old reader stays invalid, and a new one can start.
        _pc.Connect(@"S:\", "Media A", 3);
        reader.Verdict().Should().Be("invalidate");
        using var again = _pc.Leases.Take(a, VolumeLeaseKind.Read, "Inventory");
        again.Lease.Generation.Should().Be(2);

        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Error, 3);
        await Eventually(() => again.Lost.IsCancellationRequested, "an error stops its readers too");
        again.Verdict().Should().Be("pause_io");
        other.Verdict().Should().Be("ok");
    }

    [Fact]
    public async Task A_Change_Prepared_For_A_Drive_Does_Not_Run_After_It_Was_Unplugged()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var plan = _pc.Eject.Plan(a).Plan!;
        _pc.Eject.Check(plan, plan.Steps[0]).Should().BeNull();

        _pc.Disconnect(@"Q:\");
        _pc.Volumes.Current();
        _pc.Eject.Check(plan, plan.Steps[0]).Should().Contain("not connected");
        _pc.Connect(@"Q:\", "Media A", 1);

        (await _pc.Eject.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("since the plan was made");
        _pc.Changes.Should().BeEmpty();
    }

    [Fact]
    public void A_Lease_Of_A_Program_That_Ended_Is_Dropped()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        var file = Path.Combine(_pc.Root, "leases", "lease-old.json");
        AgentFiles.Write(file, new VolumeLease("lease-old", a, 1, VolumeLeaseKind.Write, "Crashed copy", _pc.Now, int.MaxValue - 1, _pc.Now));

        _pc.Leases.Of(a).Should().BeEmpty();
        File.Exists(file).Should().BeFalse();
    }

    // ---- WF-25: port guide ----

    [Fact]
    public async Task A_Socket_Gets_A_Name_Only_From_The_User_Plugging_In()
    {
        _pc.Connect(@"Q:\", "Media A", 1);
        _pc.OnUsb(1, port: 3);
        var port = _pc.Ports.Read().Ports.Single();
        port.Name.Should().BeEmpty("Windows does not know where a socket is");
        new UsbPortRow(port).Name.Should().Contain("not named").And.Contain("Port 3");

        var learning = _pc.Ports.LearnAsync("Front left", TimeSpan.FromSeconds(20), CancellationToken.None);
        await Task.Delay(60);
        _pc.OnUsb(2, port: 5);
        _pc.Connect(@"R:\", "Media B", 2);

        (await learning).Should().Match<UsbPort>(p => p.Name == "Front left" && p.Number == 5 && p.OnThePc);
        _pc.Ports.Read().Ports.Single(p => p.Number == 3).Name.Should().BeEmpty("only the socket that changed is named");
        await _pc.Ports.Invoking(p => p.LearnAsync("Rear", TimeSpan.FromMilliseconds(60), CancellationToken.None)).Should().ThrowAsync<TimeoutException>();
        _pc.Ports.Read().Ports.Should().NotContain(p => p.Name == "Rear");
    }

    [Fact]
    public void Two_Drives_On_One_Hub_Share_Its_Link_And_Free_Fast_Ports_On_The_Pc_Come_First()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.OnUsb(1, port: 7, flags: 15);
        _pc.Ports.Read();
        _pc.OnUsb(1, port: 1, hub: true, speed: 2, flags: 10);
        _pc.Connect(@"R:\", "Media B", 2);
        _pc.OnUsb(2, port: 2, hub: true);

        var guide = _pc.Ports.Read();

        guide.Shared.Should().ContainSingle().Which.Note.Should().Contain("Media A and Media B").And.Contain("Desk hub").And.Contain("share");
        guide.Ports.Should().HaveCount(3);
        guide.Ports[0].Should().Match<UsbPort>(p => p.OnThePc && p.Number == 7 && p.Fastest == UsbSpeedClass.SuperSpeedPlus && p.Drives.Count == 0 && p.Load == 2);
        guide.Ports.Single(p => p.VolumeIds.Contains(a)).Should().Match<UsbPort>(p => !p.OnThePc && p.Fastest == UsbSpeedClass.HighSpeed && p.Load == 1);
        new PortGuide(_pc.Volumes, _pc, _pc, remember: false, Path.Combine(_pc.Root, "server")).Read().Ports.Should().HaveCount(2);
        Directory.Exists(Path.Combine(_pc.Root, "server")).Should().BeFalse("the MCP server remembers nothing");
    }

    // ---- WF-26: speed ----

    [Fact]
    public async Task A_Speed_Test_Refuses_A_Drive_With_Any_Sign_Of_Trouble()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Retry, 1);

        await _pc.Speeds.Invoking(s => s.MeasureAsync(a, SpeedTest.SmallestBudget, null, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>().WithMessage("*not tested*");

        _pc.LogReadable = false;
        _pc.Now += TimeSpan.FromMinutes(1);
        await _pc.Speeds.Invoking(s => s.MeasureAsync(a, SpeedTest.SmallestBudget, null, CancellationToken.None)).Should().ThrowAsync<InvalidOperationException>("not known is not healthy");
        _pc.Samples.Should().Be(0, "nothing was read from it");
    }

    [Fact]
    public async Task Measured_Speed_Is_Apart_From_The_Links_Signalling_Rate_And_Names_What_Else_Used_The_Disk()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.OnUsb(1, port: 3);
        _pc.Counters = new DiskCounters(0, 0, 0, 0);
        _pc.Sample = (_, _) =>
        {
            _pc.Counters = new DiskCounters(300_000_000, 0, 0, 10_000_000); // one second; 100 MB of it are ours
            return new ReadSample(100_000_000, 0.5, true);
        };

        var result = await _pc.Speeds.MeasureAsync(a, long.MaxValue, null, CancellationToken.None);

        result.ReadMBps.Should().Be(200, "it is what was read by the time it took");
        result.Link.Should().Be(UsbSpeedClass.SuperSpeed);
        result.OtherMBps.Should().Be(200);
        result.Notes.Should().Contain(n => n.Contains("cache")).And.Contain(n => n.Contains("Other programs"));
        _pc.Speeds.Last(a)!.ReadMBps.Should().Be(200);
        var server = new VolumeIdentityService(_pc, new VolumeIdentityStore(Path.Combine(_pc.Root, "library")), remember: false);
        _pc.NewSpeeds(server).Last(a)!.ReadMBps.Should().Be(200, "the MCP server gives it too");

        _pc.Disconnect(@"Q:\");
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Volumes.Current();
        _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Speeds.Last(a).Should().BeNull("it may be on another port now");
    }

    [Fact]
    public async Task A_Speed_Test_Ends_With_The_Drive_And_Keeps_Nothing()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Sample = (_, ct) =>
        {
            _pc.Disconnect(@"Q:\");
            ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10)).Should().BeTrue();
            throw new IOException("the device is not ready");
        };

        await _pc.Speeds.Invoking(s => s.MeasureAsync(a, SpeedTest.SmallestBudget, null, CancellationToken.None)).Should().ThrowAsync<DriveNotFoundException>();

        File.Exists(Path.Combine(_pc.Data, "speeds.json")).Should().BeFalse();
        _pc.Leases.Of(a).Should().BeEmpty();
    }

    [Fact]
    public void The_Sampler_Stays_In_Its_Budget_And_Writes_Nothing()
    {
        var folder = Path.Combine(_pc.Root, "sample");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "small.bin"), new byte[1000]);
        new SystemReadSampler().Read(folder, SpeedTest.SmallestBudget, null, CancellationToken.None).Should().BeNull("no file is large enough");
        var data = new byte[12 << 20];
        new Random(5).NextBytes(data);
        File.WriteAllBytes(Path.Combine(folder, "a.bin"), data);
        File.WriteAllBytes(Path.Combine(folder, "b.bin"), data);

        var sample = new SystemReadSampler().Read(folder, 16 << 20, null, CancellationToken.None)!;

        sample.Bytes.Should().Be(16 << 20);
        sample.Seconds.Should().BePositive();
        Directory.GetFiles(folder).Should().HaveCount(3);
        var stop = new CancellationToken(canceled: true);
        FluentActions.Invoking(() => new SystemReadSampler().Read(folder, 16 << 20, null, stop)).Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task Windows_Counters_Tell_What_A_Disk_Does_Without_Reading_It()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        (await _pc.Speeds.WatchAsync(a, TimeSpan.Zero, CancellationToken.None)).Should().BeNull("Windows does not count for it");
        _pc.Counters = new DiskCounters(0, 0, 0, 0);
        var watch = _pc.Speeds.WatchAsync(a, TimeSpan.FromMilliseconds(100), CancellationToken.None);
        _pc.Counters = new DiskCounters(50_000_000, 10_000_000, 5_000_000, 20_000_000);

        (await watch).Should().Be(new DiskLoad(25, 5, 75, 2));
        _pc.Samples.Should().Be(0);
    }

    // ---- WF-27: eject ----

    [Fact]
    public async Task A_Write_Lease_Blocks_Eject_And_A_Veto_Leaves_The_Drive_Connected()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Folders[@"C:\Drives\Media A\"] = @"\\?\Volume{media ax}\";
        _pc.Programs.Add(new DriveUser(DriveUserKind.ScheduledTask, "Nightly", false, true));
        using (_pc.Leases.Take(a, VolumeLeaseKind.Write, "Verified copy"))
        {
            var blocked = _pc.Eject.Plan(a);
            blocked.Code.Should().Be("block_writing");
            blocked.Reason.Should().Contain("Verified copy (writing)");
            blocked.Plan.Should().BeNull();
        }

        var plan = _pc.Eject.Plan(a).Plan!;
        plan.Reversible.Should().BeFalse();
        plan.Notes.Should().Contain(n => n.Contains("Nightly"));
        using (_pc.Leases.Take(a, VolumeLeaseKind.Write, "Late copy"))
        {
            (await _pc.Eject.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("Late copy", "it is looked at again right before");
        }

        _pc.Changes.Should().BeEmpty();
        _pc.Veto = "It is still in use by editor.exe.";
        var kept = await _pc.Eject.RunAsync(plan, plan.Steps[0], CancellationToken.None);
        kept.Ok.Should().BeFalse();
        kept.Problem.Should().Contain("editor.exe").And.Contain("still connected");
        _pc.Volumes.Current().Volumes.Single(v => v.Id == a).IsOnline.Should().BeTrue();

        _pc.Veto = null;
        (await _pc.Eject.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Ok.Should().BeTrue();
        _pc.Volumes.Current().Volumes.Single(v => v.Id == a).IsOnline.Should().BeFalse();
    }

    [Fact]
    public void Readers_Builds_Services_And_Page_Files_Are_Listed_And_The_Windows_Drive_Never_Leaves()
    {
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Connect(@"R:\", "Media A2", 1); // a second partition of the same disk
        _pc.Programs.Add(new DriveUser(DriveUserKind.Building, "msbuild", true, true));
        _pc.Programs.Add(new DriveUser(DriveUserKind.Service, "Indexer", true, true));
        _pc.Programs.Add(new DriveUser(DriveUserKind.PageFile, @"Q:\pagefile.sys", true, true));
        _pc.OtherLetters.Add(new LetterUse('X', LetterUseKind.Subst, @"Q:\Work"));
        using var reader = _pc.Leases.Take(a, VolumeLeaseKind.Read, "Inventory");

        _pc.Users.Of(a).Select(u => u.Name).Should().BeEquivalentTo("Inventory", "msbuild", "Indexer", @"Q:\pagefile.sys", @"X: (SUBST for Q:\Work)");
        _pc.Eject.Plan(a).Reason.Should().ContainAll("Inventory (reading)", "msbuild (building)", "Indexer (a service)");
        _pc.Programs.Clear();
        reader.Dispose();
        _pc.Protected = @"R:\";
        _pc.Eject.Plan(a).Reason.Should().Contain("would leave with it");
        var inside = _pc.Connect(@"T:\", "Inside", 5, external: false);
        _pc.Eject.Plan(inside).Code.Should().Be("refused");
    }

    [Fact]
    public void A_Veto_Names_A_Program_Or_Service_But_Never_A_Device_With_Its_Serial_Number()
    {
        SystemDeviceEjector.VetoText(3, "app.exe", 23).Should().Contain("app.exe");
        SystemDeviceEjector.VetoText(4, "Indexer", 23).Should().Contain("Indexer");
        foreach (var veto in Enumerable.Range(0, 14).Except(new[] { 3, 4 }))
        {
            SystemDeviceEjector.VetoText(veto, @"USBSTOR\DISK&VEN_ACME&PROD_STICK&REV_1.00\0123456789AB&0", 23).Should().NotContain("USBSTOR").And.NotContain("0123456789AB");
        }

        SystemDeviceEjector.VetoText(5, @"USBSTOR\DISK&VEN_ACME\0123456789AB&0", 23).Should().Be("A program still has a file on it open.");
    }

    // ---- WF-33: preferred letter ----

    // The kit's letter cases (SCENARIOS.json CASE-23 to CASE-26), then the ones between them.
    [Theory]
    [InlineData(false, true, true, true, true, true, "preview_only")]
    [InlineData(true, true, true, true, false, true, "block_occupied")]
    [InlineData(true, true, true, true, true, false, "block_in_use")]
    [InlineData(true, true, true, true, true, true, "eligible_for_local_policy")]
    [InlineData(true, false, true, true, true, true, "refused")]
    [InlineData(true, true, false, true, true, true, "refused")]
    [InlineData(true, true, true, false, true, true, "refused")]
    public void A_Letter_Is_Given_Back_Only_When_Everything_Holds(bool enabled, bool unique, bool healthy, bool eligible, bool free, bool idle, string expected) =>
        DriveRules.Letter(enabled, unique, healthy, eligible, free, idle).Should().Be(expected);

    [Fact]
    public async Task An_Enrolled_Drive_Gets_Its_Free_Letter_And_Undo_Gives_The_Old_One_Back()
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        _pc.Letter.Plan(a, 'M').Should().Match<DriveProposal>(p => p.Code == "preview_only" && p.Plan == null);
        _pc.Settings.Enrol(_pc.Volumes.Current().Volumes.Single(), 'M');
        _pc.OtherLetters.Add(new LetterUse('M', LetterUseKind.Reserved, "gpt:media ax")); // Windows keeps M: for this very drive

        var plan = _pc.Letter.Plan(a).Plan!;
        plan.Notes.Should().NotBeEmpty();
        var step = plan.Steps.Single();
        _pc.OtherLetters.Clear();
        var done = await _pc.Letter.RunAsync(plan, step, CancellationToken.None);

        done.Ok.Should().BeTrue(done.Problem);
        _pc.Changes.Should().Equal(@"unmount E:\", @"mount M:\");
        _pc.Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"M:\");
        _pc.Letter.Check(plan, step).Should().NotBeNull("a plan runs once");

        var b = _pc.Connect(@"E:\", "Media B", 2);
        (await _pc.Letter.UndoAsync(plan, step, done, CancellationToken.None)).Problem.Should().Contain("another drive");
        _pc.Volumes.Current().Volumes.Single(v => v.Id == b).Root.Should().Be(@"E:\", "nobody is moved to make room");
        _pc.Disconnect(@"E:\");
        (await _pc.Letter.UndoAsync(plan, step, done, CancellationToken.None)).Ok.Should().BeTrue();
        _pc.Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"E:\");
    }

    [Fact]
    public async Task An_Occupied_Letter_An_Uncertain_Drive_An_Open_Use_Or_Windows_Own_Drive_Blocks_It()
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        _pc.Settings.Enrol(_pc.Volumes.Current().Volumes.Single(), 'M');
        var plan = _pc.Letter.Plan(a).Plan!;

        foreach (var use in new[] { new LetterUse('M', LetterUseKind.Network, null), new LetterUse('M', LetterUseKind.Subst, @"C:\Work"), new LetterUse('M', LetterUseKind.Reserved, "gpt:another") })
        {
            _pc.OtherLetters.Add(use);
            _pc.Letter.Plan(a).Code.Should().Be("block_occupied", use.Kind.ToString());
            _pc.OtherLetters.Clear();
        }

        _pc.Connect(@"M:\", "Media B", 2);
        (await _pc.Letter.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("another drive", "the letter was taken after the plan was made");
        _pc.Disconnect(@"M:\");

        _pc.Programs.Add(new DriveUser(DriveUserKind.InstalledProgram, "Render tools", false, true));
        _pc.Letter.Plan(a).Should().Match<DriveProposal>(p => p.Code == "block_in_use" && p.Reason.Contains("Render tools"));
        _pc.Programs.Clear();
        _pc.Protected = @"E:\";
        _pc.Letter.Plan(a).Should().Match<DriveProposal>(p => p.Code == "refused" && p.Reason.Contains("Windows runs from it"));
        _pc.Protected = null;
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Retry, 1);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Letter.Plan(a).Reason.Should().Contain("sign of trouble");
        _pc.Log.Clear();
        _pc.Connect(@"T:\", "Media A", 3, volumeName: @"\\?\Volume{clone}\");
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Letter.Plan(a).Should().Match<DriveProposal>(p => p.Code == "refused" && p.Reason.Contains("clone"));
        _pc.Changes.Should().BeEmpty();
    }

    [Fact]
    public async Task An_Open_File_On_The_Drive_Keeps_Its_Letter()
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        _pc.Settings.Enrol(_pc.Volumes.Current().Volumes.Single(), 'M');
        var proposal = _pc.Letter.Plan(a);
        var plan = proposal.Plan!;
        proposal.Reason.Should().Contain("nothing known uses").And.Contain("right before", "it does not claim more than was looked at");

        // A program nobody knows of has a file open: only Windows can tell.
        _pc.OpenFile = () => "A program still has a file open.";
        _pc.Letter.Check(plan, plan.Steps[0]).Should().Contain("file open");
        (await _pc.Letter.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("file open");

        // It is opened after the check and right before the letter goes.
        var asked = 0;
        _pc.OpenFile = () => ++asked == 1 ? null : "A program still has a file open.";
        (await _pc.Letter.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("file open").And.Contain("Nothing was changed");
        asked.Should().Be(2);
        _pc.Changes.Should().BeEmpty();

        _pc.OpenFile = () => null;
        var done = await _pc.Letter.RunAsync(plan, plan.Steps[0], CancellationToken.None);
        done.Ok.Should().BeTrue(done.Problem);
        _pc.OpenFile = () => "A program still has a file open.";
        (await _pc.Letter.UndoAsync(plan, plan.Steps[0], done, CancellationToken.None)).Ok.Should().BeFalse("undo takes a letter away too");
        _pc.Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"M:\");
    }

    [Fact]
    public async Task A_Letter_That_Cannot_Be_Given_Leaves_The_Old_One()
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        _pc.Settings.Enrol(_pc.Volumes.Current().Volumes.Single(), 'M');
        var plan = _pc.Letter.Plan(a).Plan!;
        _pc.MountFailure = "Access is denied.";

        (await _pc.Letter.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("Access is denied").And.Contain(@"has E:\ again");

        _pc.Volumes.Current().Volumes.Single(v => v.Id == a).Root.Should().Be(@"E:\");
    }

    [Fact]
    public void An_Enrolment_Is_For_One_Drive_And_Runs_Out()
    {
        var a = _pc.Connect(@"E:\", "Media A", 1);
        var b = _pc.Connect(@"F:\", "Media B", 2);
        KnownVolume Volume(string id) => _pc.Volumes.Current().Volumes.Single(v => v.Id == id);
        _pc.Settings.Enrol(Volume(a), 'm').Letter.Should().Be('M');
        _pc.Settings.Invoking(s => s.Enrol(Volume(b), 'M')).Should().Throw<InvalidOperationException>().WithMessage("*M:*");
        _pc.Settings.Invoking(s => s.Enrol(Volume(b), 'C')).Should().Throw<InvalidOperationException>();

        _pc.Now += DriveCareSettings.EnrolmentTime;
        _pc.Settings.Enrolment(a).Should().BeNull();
        _pc.Settings.Enrol(Volume(b), 'M');
        _pc.Settings.Withdraw(b);
        _pc.Settings.Enrolment(b).Should().BeNull();
    }

    // ---- WF-34: folder mounts and short names ----

    [Fact]
    public void A_Short_Name_Follows_Its_Drive_To_Another_Letter_Without_Any_Text_Being_Changed()
    {
        var folder = Path.Combine(_pc.Root, "Games");
        Directory.CreateDirectory(folder);
        _pc.Connect(_pc.Home, "Media A", 1);
        _pc.Aliases.Set("@games", folder);
        var saved = File.ReadAllText(Path.Combine(_pc.Data, "aliases.json"));
        _pc.Aliases.Resolve(@"@games\Harbor/scene.unity").Path.Should().Be(Path.Combine(folder, "Harbor", "scene.unity"));

        // Another disk takes the letter; the drive comes back as Q:.
        _pc.Connect(_pc.Home, "Media B", 2);
        _pc.Aliases.Resolve(@"@games").Should().Match<AliasTarget>(t => t.Path == null && t.Problem!.Contains("Media A"));
        _pc.Connect(@"Q:\", "Media A", 1);

        _pc.Aliases.Resolve(@"@games\Harbor").Path.Should().Be(@"Q:\" + Path.Combine(folder, "Harbor")[_pc.Home.Length..]);
        File.ReadAllText(Path.Combine(_pc.Data, "aliases.json")).Should().Be(saved);
        _pc.Aliases.Resolve(@"@games\..\secret").Path.Should().BeNull();
        _pc.Aliases.Resolve(@"@games\file:stream").Path.Should().BeNull();
        _pc.Aliases.Resolve(@"@none").Path.Should().BeNull();
        _pc.Aliases.Invoking(x => x.Set("two words", folder)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public async Task A_Drive_Gets_One_Folder_In_The_Library_And_Undo_Takes_It_Away()
    {
        _pc.Connect(_pc.Home, "System", 0, external: false);
        var a = _pc.Connect(@"Q:\", "Media: A", 1);
        var library = Path.Combine(_pc.Root, "Drives");
        _pc.Settings.SetLibraryFolder(library);
        Directory.CreateDirectory(Path.Combine(library, "Media- A"));
        File.WriteAllText(Path.Combine(library, "Media- A", "mine.txt"), "keep");

        var plan = _pc.Mount.Plan(a).Plan!;
        var folder = Path.Combine(library, "Media- A 2");
        plan.Steps.Single().Target.Should().Be(folder, "a folder with files is never used");
        Directory.Exists(folder).Should().BeFalse("nothing happens before it is approved");
        var done = await _pc.Mount.RunAsync(plan, plan.Steps[0], CancellationToken.None);
        done.Ok.Should().BeTrue(done.Problem);
        _pc.Mount.MountOf(a).Should().Be(folder);
        _pc.Mount.Plan(a).Code.Should().Be("nothing_to_do", "one folder per drive");

        // It is the drive's own folder, so another letter changes nothing about it.
        _pc.Disconnect(@"Q:\");
        _pc.Volumes.Current();
        _pc.Connect(@"R:\", "Media: A", 1);
        _pc.Mount.MountOf(a).Should().Be(folder);

        (await _pc.Mount.UndoAsync(plan, plan.Steps[0], done, CancellationToken.None)).Ok.Should().BeTrue();
        Directory.Exists(folder).Should().BeFalse();
        File.ReadAllText(Path.Combine(library, "Media- A", "mine.txt")).Should().Be("keep");
        (await _pc.Mount.UndoAsync(plan, plan.Steps[0], done, CancellationToken.None)).Ok.Should().BeFalse("it is not there any more");
    }

    [Fact]
    public async Task A_Failed_Mount_Leaves_No_Folder_And_The_Library_Must_Stay_In_The_Pc()
    {
        _pc.Connect(_pc.Home, "System", 0, external: false);
        var a = _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Settings.SetLibraryFolder(Path.Combine(_pc.Root, "Drives"));
        var plan = _pc.Mount.Plan(a).Plan!;
        _pc.MountFailure = "Access is denied.";
        (await _pc.Mount.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Problem.Should().Contain("Access is denied");
        Directory.Exists(plan.Steps[0].Target).Should().BeFalse();

        _pc.Settings.SetLibraryFolder(@"Q:\Drives");
        _pc.Mount.Plan(a).Code.Should().Be("refused");
        _pc.Mount.Check(plan, plan.Steps[0]).Should().Contain("does not fit");
    }

    // ---- WF-38: backup target guard ----

    [Fact]
    public async Task A_New_Disk_With_Yesterdays_Letter_Gets_No_Backup_And_The_Reason_Is_Logged()
    {
        _pc.Connect(_pc.Home, "Work", 0, external: false);
        var source = Path.Combine(_pc.Root, "Projects");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        _pc.Connect(@"Q:\", "Backup", 1);
        var checker = Path.Combine(_pc.Root, "100% tools", GuardBackupOperation.CheckerName);
        _pc.Guard.OnByDefault.Should().BeTrue("it only makes two files of its own, and undo removes both");

        var plan = _pc.Guard.Plan("Nightly", new[] { source }, new[] { @"Q:\Nightly" }, checker).Plan!;
        _pc.Guards.All().Should().BeEmpty("nothing is made before it is approved");
        plan.Notes.Should().Contain(n => n.Contains("scheduled task is not changed"));
        var done = await _pc.Guard.RunAsync(plan, plan.Steps[0], CancellationToken.None);
        done.Ok.Should().BeTrue(done.Problem);
        var guard = _pc.Guards.All().Single();
        var command = File.ReadAllText(_pc.Guard.CommandFile(guard.Id));
        command.Should().Contain($"--check-backup {guard.Id}").And.Contain("100%% tools").And.Contain("WINHANCE_FS_AGENT_DATA=" + _pc.Root);
        _pc.Guards.Check(guard.Id).Ok.Should().BeTrue();
        (await RunAfterGuardAsync(guard.Id)).Should().BeFalse("the checker is not there, and then no backup runs either");
        _pc.Guards.Log(1).Single().Should().Contain("STOPPED " + guard.Id).And.Contain("did not answer");

        // Next evening another disk is at Q:, and the backup disk is at R:.
        _pc.Connect(@"Q:\", "New disk", 2);
        _pc.Connect(@"R:\", "Backup", 1);
        var verdict = _pc.Guards.Check(guard.Id);

        verdict.Ok.Should().BeFalse();
        verdict.Problems.Single().Should().Contain("Q: is New disk now").And.Contain("Backup").And.Contain(@"at R:\");
        _pc.Guards.Log(1).Single().Should().Contain("STOPPED Nightly").And.Contain("No files were written");

        (await _pc.Guard.UndoAsync(plan, plan.Steps[0], done, CancellationToken.None)).Ok.Should().BeTrue();
        File.Exists(_pc.Guard.CommandFile(guard.Id)).Should().BeFalse();
        _pc.Guards.Check(guard.Id).Ok.Should().BeFalse("an unknown guard never passes");
        _pc.Guards.Check(@"..\grd-x").Ok.Should().BeFalse();
    }

    /// <summary>Runs a guard's command file with something after it, as a scheduled backup does.</summary>
    private async Task<bool> RunAfterGuardAsync(string guardId) =>
        (await StartAsync("cmd.exe", $"/d /c \"\"{_pc.Guard.CommandFile(guardId)}\" && echo BACKUP RAN\"")).Said.Contains("BACKUP RAN", StringComparison.Ordinal);

    private static async Task<(int ExitCode, string Said)> StartAsync(string program, string arguments)
    {
        using var run = Process.Start(new ProcessStartInfo(program, arguments) { CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        run.StandardInput.Close();
        var errors = run.StandardError.ReadToEndAsync();
        var said = await run.StandardOutput.ReadToEndAsync();
        await errors;
        await run.WaitForExitAsync();
        return (run.ExitCode, said);
    }

    /// <summary>Makes a program with the server's name that ignores its arguments, as a server from before the option does,
    /// and ends with the number in the file beside it. The compiler is the one every Windows has.</summary>
    private async Task<string> MakeCheckerAsync(string folder, string mark)
    {
        var file = Path.Combine(_pc.Root, folder, GuardBackupOperation.CheckerName);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var source = Path.Combine(_pc.Root, "checker.cs");
        await File.WriteAllTextAsync(source, $$"""
            [assembly: System.Reflection.AssemblyProduct("Winhance-FS MCP Server")]
            [assembly: System.Reflection.AssemblyDescription("{{mark}}")]
            static class Checker
            {
                static int Main() { return int.Parse(System.IO.File.ReadAllText(System.Reflection.Assembly.GetExecutingAssembly().Location + ".answer")); }
            }
            """);
        var compiler = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), @"Microsoft.NET\Framework\v4.0.30319\csc.exe");
        (await StartAsync(compiler, $"/nologo /out:\"{file}\" \"{source}\"")).ExitCode.Should().Be(0);
        await File.WriteAllTextAsync(file + ".answer", "0");
        return file;
    }

    private string SourceWithAFile()
    {
        var source = Path.Combine(_pc.Root, "Projects");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        return source;
    }

    [Fact]
    public async Task A_Server_That_Does_Not_Know_The_Check_Is_Refused_And_Never_Lets_A_Backup_Run()
    {
        _pc.Connect(_pc.Home, "Work", 0, external: false);
        _pc.Connect(@"Q:\", "Backup", 1);
        var (sources, targets) = (new[] { SourceWithAFile() }, new[] { @"Q:\Nightly" });
        var guards = new GuardBackupOperation(_pc.Guards, _pc.Plans); // looks at real programs

        var old = guards.Plan("Nightly", sources, targets, await MakeCheckerAsync("old", string.Empty));
        old.Code.Should().Be("no_checker");
        old.Reason.Should().Contain("another version");

        var checker = await MakeCheckerAsync("new", BackupGuards.CheckerMark);
        var plan = guards.Plan("Nightly", sources, targets, checker).Plan!;
        (await guards.RunAsync(plan, plan.Steps[0], CancellationToken.None)).Ok.Should().BeTrue();
        var id = _pc.Guards.All().Single().Id;
        guards.Try(id).Ok.Should().BeTrue();

        // Only the checker's own answer lets it run. It ends with 0 now, as an older server put in its place would.
        (await RunAfterGuardAsync(id)).Should().BeFalse();
        _pc.Guards.Log(1).Single().Should().Contain("did not answer").And.Contain("No files were written");
        foreach (var (answer, runs) in new[] { (BackupGuards.MayRun, true), (1, false), (BackupGuards.MayRun + 1, false), (-1073741819, false) })
        {
            await File.WriteAllTextAsync(checker + ".answer", answer.ToString(System.Globalization.CultureInfo.InvariantCulture));
            (await RunAfterGuardAsync(id)).Should().Be(runs, answer.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        File.Copy(Path.Combine(_pc.Root, "old", GuardBackupOperation.CheckerName), checker, overwrite: true);
        guards.Check(plan, plan.Steps[0]).Should().Contain("another version");
        guards.Try(id).Problems.Single().Should().Contain("another version", "\"Check now\" tells what the backup would meet");
    }

    [Fact]
    public async Task A_Guard_Leaves_The_Code_Page_Of_The_Backups_Own_Batch_File_Alone()
    {
        _pc.Connect(_pc.Home, "Work", 0, external: false);
        _pc.Connect(@"Q:\", "Backup", 1);
        var checker = await MakeCheckerAsync("Prüfer 検査", BackupGuards.CheckerMark);
        await File.WriteAllTextAsync(checker + ".answer", BackupGuards.MayRun.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var source = SourceWithAFile();
        var plan = _pc.Guard.Plan("Nightly", new[] { source }, new[] { @"Q:\Nightly" }, checker).Plan!;
        await _pc.Guard.RunAsync(plan, plan.Steps[0], CancellationToken.None);

        // The user's batch file, written in the old DOS code page 437, where the letter ü is 0x81.
        var backup = Path.Combine(_pc.Root, "backup.cmd");
        Directory.CreateDirectory(Path.Combine(_pc.Root, "Bücher"));
        await File.WriteAllTextAsync(backup, $"@echo off\r\nchcp 437 >nul\r\ncall \"%~dp0guards\\{_pc.Guards.All().Single().Id}.cmd\" || exit /b 7\r\ncopy \"%~dp0Projects\\a.txt\" \"%~dp0B\u0081cher\\copy.txt\" >nul\r\n", System.Text.Encoding.Latin1);
        (await StartAsync("cmd.exe", $"/d /c \"\"{backup}\"\"")).ExitCode.Should().Be(0);

        File.Exists(Path.Combine(_pc.Root, "Bücher", "copy.txt")).Should().BeTrue();
    }

    [Fact]
    public async Task A_Guard_Stops_For_An_Empty_Source_A_Missing_Drive_A_Clone_Or_Errors()
    {
        _pc.Connect(_pc.Home, "Work", 0, external: false);
        var source = Path.Combine(_pc.Root, "Projects");
        Directory.CreateDirectory(source);
        var file = Path.Combine(source, "a.txt");
        File.WriteAllText(file, "a");
        _pc.Connect(@"Q:\", "Backup", 1);
        var checker = Path.Combine(_pc.Root, GuardBackupOperation.CheckerName);
        _pc.Guard.Plan("Loop", new[] { source }, new[] { Path.Combine(source, "copy") }, checker).Code.Should().Be("refused", "it would copy into itself");
        _pc.Guard.Plan("Tool", new[] { source }, new[] { @"Q:\Nightly" }, @"C:\Tools\other.exe").Code.Should().Be("no_checker");
        var plan = _pc.Guard.Plan("Nightly", new[] { source }, new[] { @"Q:\Nightly" }, checker).Plan!;
        await _pc.Guard.RunAsync(plan, plan.Steps[0], CancellationToken.None);
        var id = _pc.Guards.All().Single().Id;

        File.Delete(file);
        _pc.Guards.Check(id).Problems.Single().Should().Contain("is empty");
        File.WriteAllText(file, "a");
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Error, 1, 2);
        _pc.Guards.Check(id).Problems.Single().Should().Contain("left alone");
        _pc.Log.Clear();
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Guards.Check(id).Ok.Should().BeTrue();
        _pc.Connect(@"T:\", "Backup", 3, volumeName: @"\\?\Volume{clone}\");
        _pc.Guards.Check(id).Problems.Single().Should().Contain("cannot be told");
        _pc.Disconnect(@"T:\");
        _pc.Disconnect(@"Q:\");
        _pc.Guards.Check(id).Problems.Single().Should().Contain("not connected");
        _pc.Guards.Log(10).Should().HaveCount(5);
    }

    // ---- the page and the wiring ----

    private DriveCareViewModel Page(Func<RepairPlan, string?>? propose = null) => new(
        _pc.Volumes, _pc.Health, _pc.Ports, _pc.Speeds, _pc.Users, _pc, _pc.Aliases, _pc.Guards, _pc.Settings, _pc.Eject, _pc.Letter, _pc.Mount, _pc.Guard) { Propose = propose };

    [Fact]
    public async Task The_Page_Shows_Drives_In_Words_And_Only_Prepares_Changes()
    {
        _pc.Connect(_pc.Home, "Work", 0, external: false);
        _pc.Connect(@"Q:\", "Media A", 1);
        _pc.Protected = _pc.Home;
        _pc.OnUsb(1, port: 3);
        _pc.Now += TimeSpan.FromMinutes(1);
        _pc.Say(StorageSignal.Retry, 1);
        var proposed = new List<RepairPlan>();
        var page = Page(p =>
        {
            proposed.Add(p);
            return null;
        });

        await page.RefreshCommand.ExecuteAsync(null);
        var row = page.Drives.Single(d => d.Volume.DisplayName == "Media A");
        row.StateText.Should().Be("Worth watching");
        row.ToString().Should().Contain("try again");
        page.Drives.Single(d => !d.IsExternal).Should().Match<DriveCareRow>(d => d.StateText == "No trouble seen" && !d.IsDataDrive && d.EnrolmentText.Contains("Windows runs from it"));
        page.Ports.Single().Detail.Should().Contain("USB 3").And.Contain("Media A");

        await page.MeasureCommand.ExecuteAsync(row);
        row.Speed.Should().Contain("not tested");
        _pc.Now += TimeSpan.FromHours(25);
        await page.RefreshCommand.ExecuteAsync(null);
        row = page.Drives.Single(d => d.Volume.DisplayName == "Media A");
        await page.MeasureCommand.ExecuteAsync(row);
        row.Speed.Should().Contain("MB/s read").And.Contain("signals at USB 3 (5 Gbps)").And.Contain("cache");

        await page.ShowUsersCommand.ExecuteAsync(row);
        row.Users.Should().Contain("Nothing known uses it");
        row.Letter = "M:";
        await page.RestoreLetterCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("would become M:");
        page.EnrolCommand.Execute(row);
        row.IsEnrolled.Should().BeTrue();
        await page.RestoreLetterCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("Prepared").And.Contain("approval");
        await page.EjectCommand.ExecuteAsync(row);
        proposed.Select(p => p.Operation).Should().Equal("restore_letter", "eject");
        proposed.Should().OnlyContain(p => _pc.Plans.Load(p.Id) != null);
        _pc.Changes.Should().BeEmpty("the page itself changes nothing");
        page.WithdrawCommand.Execute(row);
        row.EnrolmentText.Should().Contain("never changed");
    }

    [Fact]
    public async Task The_Page_Names_Folders_And_Prepares_And_Tries_Backup_Guards()
    {
        _pc.Connect(_pc.Home, "Work", 0, external: false);
        _pc.Connect(@"Q:\", "Backup", 1);
        var source = Path.Combine(_pc.Root, "Projects");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var page = Page();
        page.PickFolder = _ => source;
        page.AliasName = "bad name";
        await page.AddAliasCommand.ExecuteAsync(null);
        page.Status.Should().Contain("letters, digits");
        page.AliasName = "projects";
        await page.AddAliasCommand.ExecuteAsync(null);
        page.Aliases.Single().ToString().Should().Be($"@projects: {source}");

        page.GuardName = "Nightly";
        page.AddSourceCommand.Execute(null);
        page.PickFolder = _ => @"Q:\Nightly";
        page.AddDestinationCommand.Execute(null);
        await page.PrepareGuardCommand.ExecuteAsync(null);
        page.Status.Should().Contain("Choose where");
        page.PickChecker = () => Path.Combine(_pc.Root, GuardBackupOperation.CheckerName);
        page.ChooseCheckerCommand.Execute(null);
        await page.PrepareGuardCommand.ExecuteAsync(null);
        page.Status.Should().Contain("Prepared");
        page.GuardSources.Should().BeEmpty();
        var plan = _pc.Plans.Load(Path.GetFileNameWithoutExtension(Directory.GetFiles(Path.Combine(_pc.Root, "plans")).Single()))!;
        await _pc.Guard.RunAsync(plan, plan.Steps[0], CancellationToken.None);

        await page.RefreshCommand.ExecuteAsync(null);
        var row = page.Guards.Single();
        row.Command.Should().StartWith("call \"").And.EndWith("&& ");
        await page.TryGuardCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("may run");
        _pc.Disconnect(@"Q:\");
        await page.TryGuardCommand.ExecuteAsync(row);
        row.Answer.Should().Contain("would be stopped");
        page.GuardLog.Should().HaveCount(2).And.Contain(l => l.Contains("STOPPED"));
    }

    [Fact]
    public void The_App_Has_The_Four_Operations_And_The_Assistant_Server_Has_None()
    {
        static List<IRepairOperation> Operations(bool inApp)
        {
            var services = new ServiceCollection();
            services.AddAgentContract(inApp);
            services.AddSingleton(Mock.Of<IFileTransferService>());
            services.AddSingleton(Mock.Of<IChangeProposalQueue>());
            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<IVolumeHealth>().Should().NotBeNull();
            provider.GetRequiredService<IPortGuide>().Should().NotBeNull();
            return provider.GetServices<IRepairOperation>().Where(o => o.GetType().Namespace == typeof(EjectOperation).Namespace).ToList();
        }

        var operations = Operations(inApp: true);
        operations.Select(o => o.Name).Should().BeEquivalentTo("restore_letter", "folder_mount", "eject", "guard_backup");
        operations.Where(o => o.OnByDefault).Select(o => o.Name).Should().Equal("guard_backup");
        Operations(inApp: false).Should().BeEmpty();
    }

    [Fact]
    public void This_Pc_Is_Only_Read()
    {
        var home = Path.GetPathRoot(Environment.SystemDirectory)!;
        var number = new SystemVolumeObservationSource().Observe().Single(v => v.Root == home).DiskNumber;
        var signals = new SystemStorageSignals();
        signals.DeviceOf(home).Should().StartWith(@"\Device\");
        signals.Invoking(s => s.Events(DateTime.UtcNow.AddDays(-1))).Should().NotThrow();
        var facts = new SystemVolumeFacts();
        facts.WhyProtected(home).Should().NotBeNull();
        facts.Letters().Should().Contain(l => l.Letter == home[0] && l.Kind == LetterUseKind.Drive);
        facts.UsersOf(home).Should().Contain(u => u.Kind == DriveUserKind.Service);
        facts.UsersOf(Path.GetPathRoot(Environment.ProcessPath)!).Any(u => u.InUseNow && u.Name == Process.GetCurrentProcess().ProcessName).Should().BeTrue("a drive this program runs from is in use by it");
        new SystemVolumeMounter().VolumeAt(home).Should().StartWith(@"\\?\Volume{");
        var free = Enumerable.Range('A', 26).Select(c => (char)c).Last(c => facts.Letters().All(l => l.Letter != c));
        new SystemVolumeMounter().WhyOpen($@"{free}:\").Should().Contain("could not be asked", "what Windows cannot tell is never taken for not in use");
        SystemVolumeFacts.PartitionOf(new byte[] { 1, 0, 0, 0, 0, 0, 16, 0, 0, 0, 0, 0 }).Should().Be("mbr:00000001:100000");
        if (number is { } disk)
        {
            signals.Disks().Should().Contain(d => d.Number == disk && d.Device.Contains("Harddisk") && d.ArrivedUtc < DateTime.UtcNow);
            new SystemDiskCounters().Invoking(c => c.Read(disk)).Should().NotThrow();
            new SystemDeviceEjector().Invoking(e => e.TargetOf(disk)).Should().NotThrow("some PCs call even Windows' own disk removable; WhyProtected keeps it, and is asked first");
        }
    }
}
