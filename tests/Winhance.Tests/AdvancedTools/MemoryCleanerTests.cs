using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Xunit;
using Xunit.Abstractions;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// 2.0.0 Memory Cleaner. The engine is tested against this PC: it reads the real memory map and process list, and
/// trims, suspends-detects and ends processes the test starts itself. Purging page lists, hung windows and a stuck
/// service run when WINHANCE_REAL_SYSTEM_TESTS=1 and the tests run as Administrator.
/// </summary>
[Collection("MemoryCleaner")]
public sealed class MemoryCleanerTests
{
    private const ulong MB = 1024 * 1024;
    private readonly MemoryCleanerService _service = new();
    private readonly ITestOutputHelper _output;

    public MemoryCleanerTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void A_Shell_Whose_Process_Id_Was_Reused_Counts_As_Exited_For_A_Restart()
    {
        // The shell ended and Windows gave its ID to another program before it could be ended: that program is left
        // alone, and the restart goes on to wait for the new shell instead of failing.
        MemoryCleanerService.ShellEnded(false, MemoryCleanerService.Replaced).Should().BeTrue();
        MemoryCleanerService.ShellEnded(true, "ended").Should().BeTrue();
        MemoryCleanerService.ShellEnded(false, "Access is denied.").Should().BeFalse("other refusals still stop the restart");
    }

    private static bool RealSystemTests =>
        Environment.GetEnvironmentVariable("WINHANCE_REAL_SYSTEM_TESTS") == "1"
        && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static Process Start(string file, string arguments, bool window = false)
    {
        var info = new ProcessStartInfo(file, arguments) { UseShellExecute = false, CreateNoWindow = !window };
        return Process.Start(info)!;
    }

    private static Process PowerShell(string command, bool window = false) =>
        Start(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"),
            $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"", window);

    private static void Kill(Process? p)
    {
        try
        {
            if (p != null && !p.HasExited)
            {
                p.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
    }

    private async Task<ProcessEntry?> Find(int pid) =>
        (await _service.GetProcessesAsync(TimeSpan.Zero)).FirstOrDefault(p => p.Id == pid);

    private static async Task<bool> Until(Func<Task<bool>> condition, int seconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            if (await condition())
            {
                return true;
            }

            await Task.Delay(250);
        }

        return await condition();
    }

    [Fact]
    public void The_Memory_Map_Of_This_PC_Adds_Up()
    {
        var s = _service.GetSnapshot();
        s.TotalPhysical.Should().BeGreaterThan(512 * MB);
        s.AvailablePhysical.Should().BeLessThanOrEqualTo(s.TotalPhysical);
        s.CommitTotal.Should().BeGreaterThan(0);
        s.CommitLimit.Should().BeGreaterThanOrEqualTo(s.CommitTotal);
        s.ProcessCount.Should().BeGreaterThan(10);
        s.LoadPercent.Should().BeInRange(0, 100);
        if (_service.IsElevated)
        {
            var lists = s.Lists!;
            lists.StandbyByPriority.Should().HaveCount(8);
            // Available memory is the standby cache plus free and zeroed pages (within what changed between the calls).
            var available = (double)(lists.Standby + lists.Free + lists.Zero);
            available.Should().BeApproximately(s.AvailablePhysical, s.TotalPhysical * 0.05);
            lists.StandbyLowPriority.Should().BeLessThanOrEqualTo(lists.Standby);
        }
    }

    [Fact]
    public async Task The_Process_List_Matches_Windows()
    {
        var list = await _service.GetProcessesAsync(TimeSpan.FromMilliseconds(300));
        list.Count.Should().BeGreaterThan(10);
        list.Select(p => p.Id).Should().OnlyHaveUniqueItems();

        using var self = Process.GetCurrentProcess();
        var me = list.Single(p => p.Id == self.Id);
        me.Name.Should().BeEquivalentTo(self.ProcessName + ".exe");
        me.Path.Should().Be(self.MainModule!.FileName);
        me.PrivateBytes.Should().BeGreaterThan(10 * MB);
        me.Threads.Should().BeGreaterThan(1);
        me.Started.Should().BeCloseTo(self.StartTime, TimeSpan.FromSeconds(2));
        me.CanEnd.Should().BeFalse(); // never this app

        var system = list.Single(p => p.Id == 4);
        system.Critical.Should().BeTrue();
        system.CanEnd.Should().BeFalse();
        list.Where(p => p.Name is "dwm.exe" or "csrss.exe").Should().OnlyContain(p => !p.NotResponding, "internal windows of Windows never count as hung");
        foreach (var core in list.Where(p => p.Name is "csrss.exe" or "wininit.exe" or "services.exe" or "lsass.exe" or "smss.exe" or "dwm.exe"))
        {
            core.Critical.Should().BeTrue(core.Name);
            core.CanEnd.Should().BeFalse(core.Name);
        }

        list.Where(p => p.Services.Count > 0).Should().NotBeEmpty("service hosts list their services");
    }

    [Fact]
    public async Task A_Process_Holding_Memory_Is_Trimmed_And_Ended()
    {
        var hog = PowerShell("$a = New-Object byte[] (300MB); for ($i = 0; $i -lt $a.Length; $i += 4096) { $a[$i] = 1 }; Start-Sleep -Seconds 120");
        try
        {
            (await Until(async () => (await Find(hog.Id))?.WorkingSet >= 250 * MB, 30)).Should().BeTrue("the test process fills 300 MB");
            var entry = (await Find(hog.Id))!;
            entry.PrivateBytes.Should().BeGreaterThan(250 * MB);
            entry.CanEnd.Should().BeTrue();

            var trim = _service.TrimProcess(hog.Id);
            trim.Succeeded.Should().BeTrue(trim.Message);
            trim.FreedBytes.Should().BeGreaterThan(200 * MB, trim.Message);
            (await Find(hog.Id))!.WorkingSet.Should().BeLessThan(100 * MB);

            var on = _service.SetEfficiencyMode(hog.Id, true);
            on.Succeeded.Should().BeTrue(on.Message);
            (await Find(hog.Id))!.EfficiencyMode.Should().BeTrue();
            _service.SetEfficiencyMode(hog.Id, false).Succeeded.Should().BeTrue();
            (await Find(hog.Id))!.EfficiencyMode.Should().BeFalse();

            var end = await _service.EndProcessAsync(hog.Id);
            end.Succeeded.Should().BeTrue(end.Message);
            end.FreedBytes.Should().BeGreaterThan(250 * MB);
            hog.WaitForExit(30_000).Should().BeTrue();
            (await _service.EndProcessAsync(hog.Id)).Message.Should().Contain("already ended");
        }
        finally
        {
            Kill(hog);
        }
    }

    [Fact]
    public async Task A_Process_ID_Reused_By_Another_Program_Is_Left_Alone()
    {
        var p = Start(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\PING.EXE"), "-n 120 127.0.0.1");
        try
        {
            await Task.Delay(300);
            var entry = (await Find(p.Id))!;
            entry.CreateTime.Should().BeGreaterThan(0);
            var other = entry.CreateTime - 10_000_000; // as if the ID had belonged to a process started a second earlier

            _service.TrimProcess(p.Id, other).Message.Should().Contain("another program");
            (await _service.EndProcessAsync(p.Id, createTime: other)).Message.Should().Contain("left alone");
            _service.SetEfficiencyMode(p.Id, true, other).Succeeded.Should().BeFalse();
            p.HasExited.Should().BeFalse("nothing was done to it");

            (await _service.EndProcessAsync(p.Id, createTime: entry.CreateTime)).Succeeded.Should().BeTrue();
            p.WaitForExit(30_000).Should().BeTrue();
        }
        finally
        {
            Kill(p);
        }
    }

    [Fact]
    public async Task Efficiency_Mode_Off_Restores_The_Priority_It_Had()
    {
        var p = Start(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\PING.EXE"), "-n 120 127.0.0.1");
        try
        {
            await Task.Delay(300);
            p.PriorityClass = ProcessPriorityClass.BelowNormal;
            var entry = (await Find(p.Id))!;
            _service.SetEfficiencyMode(p.Id, true, entry.CreateTime).Succeeded.Should().BeTrue();
            p.Refresh();
            p.PriorityClass.Should().Be(ProcessPriorityClass.Idle);
            _service.SetEfficiencyMode(p.Id, true, entry.CreateTime).Succeeded.Should().BeTrue(); // twice: the original is kept
            _service.SetEfficiencyMode(p.Id, false, entry.CreateTime).Succeeded.Should().BeTrue();
            p.Refresh();
            p.PriorityClass.Should().Be(ProcessPriorityClass.BelowNormal);

            // A process that already ran at Idle priority goes back to Idle, not Normal.
            p.PriorityClass = ProcessPriorityClass.Idle;
            _service.SetEfficiencyMode(p.Id, true, entry.CreateTime).Succeeded.Should().BeTrue();
            _service.SetEfficiencyMode(p.Id, false, entry.CreateTime).Succeeded.Should().BeTrue();
            p.Refresh();
            p.PriorityClass.Should().Be(ProcessPriorityClass.Idle);
        }
        finally
        {
            Kill(p);
        }
    }

    [Fact]
    public void A_New_Pending_Episode_Starts_Its_Own_Stuck_Timer()
    {
        var name = "WfsTimer" + Guid.NewGuid().ToString("N")[..6];
        var stopping = new MemoryNative.ServiceStatusProcess { CurrentState = (uint)ServiceState.StopPending, CheckPoint = 1 };
        var t0 = DateTime.UtcNow;
        MemoryCleanerService.StuckFor(name, stopping, t0).Should().BeFalse("it has only just started stopping");
        MemoryCleanerService.StuckFor(name, stopping, t0.AddSeconds(20)).Should().BeTrue("no progress for 20 seconds");

        foreach (var state in new[] { ServiceState.Running, ServiceState.Stopped, ServiceState.Paused })
        {
            // Any read that is not pending ends the episode; the next one, even with the same state and checkpoint,
            // starts its own timer.
            MemoryCleanerService.NoteStatus(name, new MemoryNative.ServiceStatusProcess { CurrentState = (uint)state });
            var restart = t0.AddSeconds(21);
            MemoryCleanerService.StuckFor(name, stopping, restart).Should().BeFalse($"after a {state} read the old timer is gone");
            MemoryCleanerService.StuckFor(name, stopping, restart.AddSeconds(10)).Should().BeFalse("only 10 seconds into the new episode");
            MemoryCleanerService.StuckFor(name, stopping, restart.AddSeconds(16)).Should().BeTrue("15 seconds without progress again");
        }

        MemoryCleanerService.NoteStatus(name, new MemoryNative.ServiceStatusProcess { CurrentState = (uint)ServiceState.Stopped });
    }

    [Theory]
    [InlineData(5, true)] // Suspended
    [InlineData(12, true)] // WrSuspended
    [InlineData(26, false)] // WrKernel: waiting in the kernel, not suspended
    [InlineData(6, false)] // UserRequest
    public void Only_Suspend_Wait_Reasons_Count_As_Suspended(int reason, bool suspended) =>
        MemoryNative.IsSuspendWait(reason).Should().Be(suspended);

    [Fact]
    public async Task Ending_A_Tree_Ends_The_Children_Too()
    {
        var parent = Start(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\cmd.exe"), "/c ping -n 120 127.0.0.1 >nul");
        try
        {
            ProcessEntry? child = null;
            (await Until(async () =>
            {
                child = (await _service.GetProcessesAsync(TimeSpan.Zero)).FirstOrDefault(p => p.ParentId == parent.Id && p.Name.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase));
                return child != null;
            }, 15)).Should().BeTrue();

            var result = await _service.EndProcessAsync(parent.Id, tree: true);
            result.Succeeded.Should().BeTrue(result.Message);
            result.Message.Should().StartWith("Ended").And.NotContain(":"); // every process of the tree, no failures
            parent.WaitForExit(30_000).Should().BeTrue();
            var now = await Find(child!.Id); // Windows may have given its number to a new program already
            (now == null || now.CreateTime != child.CreateTime).Should().BeTrue("the child was ended too");
        }
        finally
        {
            Kill(parent);
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtSuspendProcess(IntPtr process);

    [Fact]
    public async Task A_Suspended_Process_Is_Recognized()
    {
        var p = Start(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\PING.EXE"), "-n 120 127.0.0.1");
        try
        {
            await Task.Delay(300);
            (await Find(p.Id))!.Suspended.Should().BeFalse();
            NtSuspendProcess(p.Handle).Should().Be(0);

            // A thread that is waiting (PING sleeps a second between pings) shows as suspended only once it next
            // wakes, so the scan is repeated for a few seconds.
            var suspended = false;
            for (var i = 0; i < 15 && !suspended; i++)
            {
                await Task.Delay(200);
                suspended = (await Find(p.Id))!.Suspended;
            }

            suspended.Should().BeTrue();
            (await _service.EndProcessAsync(p.Id)).Succeeded.Should().BeTrue();
        }
        finally
        {
            Kill(p);
        }
    }

    [Fact]
    public async Task Every_Protected_Process_Name_Is_Refused_And_Keeps_Running()
    {
        // 2.0 (plan B5): every name on the list, running or not. Running ones are really asked to end (and to go
        // into Efficiency mode) and must still be running afterwards.
        var list = await _service.GetProcessesAsync(TimeSpan.Zero);
        var tried = 0;
        foreach (var name in MemoryCleanerService.CoreSystemProcesses)
        {
            MemoryCleanerService.ProtectedReason(name, false, false).Should().NotBeNull($"{name} is protected by name");
            foreach (var p in list.Where(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Take(2))
            {
                var end = await _service.EndProcessAsync(p.Id, createTime: p.CreateTime);
                end.Succeeded.Should().BeFalse($"{name} ({p.Id}) must not be ended: {end.Message}");
                p.Critical.Should().BeTrue($"{name} is shown as protected in the list, so its End button is off");
                (await Find(p.Id)).Should().NotBeNull($"{name} keeps running");
                tried++;
            }
        }

        _output.WriteLine($"{tried} running protected processes were asked to end and refused");
        tried.Should().BeGreaterThan(5, "csrss, wininit, services, lsass, svchost and others always run");
        MemoryCleanerService.ProtectedReason("svchost.exe", false, false).Should().Contain("Services list");
        MemoryCleanerService.ProtectedReason("notepad.exe", false, false).Should().BeNull();
        MemoryCleanerService.ProtectedReason("notepad.exe", true, false).Should().Contain("critical");
        MemoryCleanerService.ProtectedReason("notepad.exe", false, true).Should().Contain("protects");
    }

    [Fact]
    public async Task Processes_Windows_Protects_Are_Recognised_And_Refused()
    {
        var list = await _service.GetProcessesAsync(TimeSpan.Zero);
        var csrss = list.First(p => p.Name.Equals("csrss.exe", StringComparison.OrdinalIgnoreCase));
        MemoryCleanerService.IsWindowsProtected(csrss.Id).Should().BeTrue("csrss runs as a protected process");
        MemoryCleanerService.IsWindowsProtected(Environment.ProcessId).Should().BeFalse();

        // Anti-malware (Microsoft Defender) when it runs on this PC: protected, shown as such, and refused.
        var defender = list.FirstOrDefault(p => p.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase));
        if (defender != null)
        {
            defender.Critical.Should().BeTrue();
            (await _service.EndProcessAsync(defender.Id)).Succeeded.Should().BeFalse();
            _service.SetEfficiencyMode(defender.Id, true).Succeeded.Should().BeFalse();
            _service.TrimProcess(defender.Id).Message.Should().Contain("protects");
        }
    }

    [Fact]
    public async Task Every_Service_Windows_Needs_Is_Refused_And_Keeps_Running()
    {
        var before = (await _service.GetServicesAsync()).ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in MemoryCleanerService.EssentialServices)
        {
            var stop = await _service.StopServiceAsync(name);
            stop.Succeeded.Should().BeFalse($"{name} must not be stopped");
            stop.Message.Should().Contain("Windows needs this service");
            (await _service.StopServiceAsync(name, force: true)).Succeeded.Should().BeFalse($"{name} must not be force stopped");
            (await _service.RestartServiceAsync(name)).Succeeded.Should().BeFalse($"{name} must not be restarted");
            (await _service.ForceStopIfStuckAsync(name)).Succeeded.Should().BeFalse();
        }

        var after = (await _service.GetServicesAsync()).ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var name in MemoryCleanerService.EssentialServices.Where(n => before.TryGetValue(n, out var s) && s.State == ServiceState.Running))
        {
            after[name].State.Should().Be(ServiceState.Running, $"{name} keeps running");
        }

        // A stuck service Windows needs is never suggested for Force Stop.
        var stuck = new ServiceEntry("WinDefend", "Microsoft Defender Antivirus", ServiceState.StopPending, "Automatic", 300, false, 50 * MB, false, null)
        { Stuck = true, OwnProcess = true, HostKnown = true };
        var lists = new MemoryLists(0, 0, 0, 0, new ulong[8]);
        var snapshot = new MemorySnapshot(DateTime.Now, 16384 * MB, 8000 * MB, 0, 0, 0, 0, 0, 0, 0, 0, 0, lists);
        MemoryAdvisor.Suggest(snapshot, Array.Empty<ProcessEntry>(), new[] { stuck }).Should().NotContain(x => x.Kind == SuggestionKind.ForceStopService);
    }

    [Fact]
    public async Task Critical_Processes_Are_Never_Ended()
    {
        var list = await _service.GetProcessesAsync(TimeSpan.Zero);
        var csrss = list.First(p => p.Name.Equals("csrss.exe", StringComparison.OrdinalIgnoreCase));
        var result = await _service.EndProcessAsync(csrss.Id);
        result.Succeeded.Should().BeFalse();
        result.Message.Should().Contain("blue screen");
        (await Find(csrss.Id)).Should().NotBeNull();

        (await _service.EndProcessAsync(Environment.ProcessId)).Succeeded.Should().BeFalse();
        (await _service.EndProcessAsync(4)).Succeeded.Should().BeFalse();
        _service.SetEfficiencyMode(csrss.Id, true).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Services_Are_Listed_With_Their_Start_Type_And_Process()
    {
        var services = await _service.GetServicesAsync();
        services.Count.Should().BeGreaterThan(50);
        var eventLog = services.Single(s => s.Name.Equals("EventLog", StringComparison.OrdinalIgnoreCase));
        eventLog.State.Should().Be(ServiceState.Running);
        eventLog.StartType.Should().StartWith("Automatic");
        eventLog.ProcessId.Should().BeGreaterThan(0);
        eventLog.HostMemory.Should().BeGreaterThan(0);
        services.Where(s => s.State == ServiceState.Stopped).Should().OnlyContain(s => s.ProcessId == 0 && !s.CanStop);
        services.Should().Contain(s => s.StartType == "Manual");
        services.Should().Contain(s => s.Description != null);
    }

    [Fact]
    public void Suggestions_Cover_Hung_Suspended_Idle_Groups_Stuck_Services_And_Page_Lists()
    {
        static ProcessEntry P(int id, string name, ulong ws, string? window = null, bool hung = false, bool suspended = false, double cpu = 0, bool critical = false, int session = 1, bool measured = true) =>
            new(id, 1, name, $@"C:\Apps\{name}", null, session, ws, ws, cpu, TimeSpan.Zero, null, 4, 100, window, hung, suspended, critical, false, Array.Empty<string>()) { CpuMeasured = measured, NoCpuUsed = measured && cpu == 0 };

        var processes = new List<ProcessEntry>
        {
            P(100, "frozen.exe", 400 * MB, window: "Report - Frozen", hung: true),
            P(101, "Photos.exe", 300 * MB, suspended: true),
            P(102, "updater.exe", 600 * MB),
            P(103, "busy.exe", 900 * MB, cpu: 12),
            P(104, "small.exe", 20 * MB),
            P(105, "lsass.exe", 900 * MB, critical: true),
            P(106, "svc.exe", 700 * MB, session: 0),
            P(107, "new.exe", 800 * MB, measured: false), // started during the measurement: its CPU use is unknown
        };
        processes.AddRange(Enumerable.Range(0, 10).Select(i => P(200 + i, "msedgewebview2.exe", 80 * MB, cpu: 1)));
        var services = new[]
        {
            new ServiceEntry("Stuck", "Stuck Service", ServiceState.StopPending, "Manual", 300, false, 50 * MB, false, null) { Stuck = true, OwnProcess = true, HostKnown = true },
            new ServiceEntry("NeverRan", "Stuck Starting", ServiceState.StartPending, "Manual", 0, false, 0, false, null) { Stuck = true, OwnProcess = true },
            new ServiceEntry("StuckShared", "Stuck In A Shared Host", ServiceState.StopPending, "Manual", 303, true, 900 * MB, false, null) { Stuck = true },
            new ServiceEntry("Slow", "Just Starting", ServiceState.StartPending, "Manual", 302, false, 50 * MB, false, null),
            new ServiceEntry("Fine", "Fine Service", ServiceState.Running, "Automatic", 301, false, 50 * MB, true, null),
        };
        var lists = new MemoryLists(0, 100 * MB, 800 * MB, 0, new ulong[] { 0, 500 * MB, 1024 * MB, 0, 0, 2048 * MB, 0, 0 });
        var snapshot = new MemorySnapshot(DateTime.Now, 16384 * MB, 3700 * MB, 0, 0, 0, 0, 0, 0, 0, 0, 0, lists);

        var s = MemoryAdvisor.Suggest(snapshot, processes, services);
        s.Select(x => x.Kind).Should().Contain(new[]
        {
            SuggestionKind.EndNotResponding, SuggestionKind.EndSuspended, SuggestionKind.TrimIdle, SuggestionKind.TrimGroup,
            SuggestionKind.ForceStopService, SuggestionKind.FlushModified, SuggestionKind.PurgeStandby,
        });
        s.Take(2).Select(x => x.Kind).Should().BeEquivalentTo(new[] { SuggestionKind.EndNotResponding, SuggestionKind.ForceStopService }); // urgent first
        s.Single(x => x.Kind == SuggestionKind.TrimIdle).ProcessIds.Should().Equal(102); // not busy, unmeasured, critical, session 0 or small
        s.Single(x => x.Kind == SuggestionKind.TrimGroup).ProcessIds.Should().HaveCount(10);
        s.Single(x => x.Kind == SuggestionKind.ForceStopService).ServiceName.Should().Be("Stuck"); // not one only starting, a shared host, or one never seen running
        s.Single(x => x.Kind == SuggestionKind.PurgeStandby).Bytes.Should().Be(1524 * MB); // priorities 0-4
        s.Should().NotContain(x => x.ProcessIds.Contains(105));
    }

    [Fact]
    public void Freed_Memory_Is_Reported_As_Available_And_As_Empty()
    {
        var before = new MemorySnapshot(DateTime.Now, 16384 * MB, 4000 * MB, 0, 0, 0, 0, 0, 0, 0, 0, 0, new MemoryLists(100 * MB, 200 * MB, 0, 0, new ulong[8]));
        var after = before with { AvailablePhysical = 4500 * MB, Lists = new MemoryLists(1000 * MB, 300 * MB, 0, 0, new ulong[8]) };
        var result = new MemoryCleanResult(before, after, Array.Empty<MemoryOperationResult>());
        result.AvailableGained.Should().Be((long)(500 * MB));
        result.EmptyGained.Should().Be((long)(1000 * MB));
        new MemoryCleanResult(before with { Lists = null }, after, Array.Empty<MemoryOperationResult>()).EmptyGained.Should().BeNull();
        MemoryAdvisor.Format(1536 * MB).Should().Be("1.5 GB");
        MemoryAdvisor.Format(300 * MB).Should().Be("300 MB");
    }

    // ---------- Opt-in: changes system-wide state (WINHANCE_REAL_SYSTEM_TESTS=1, Administrator) ----------

    [Fact]
    public async Task Real_Deep_Clean_Runs_Every_Operation()
    {
        if (!RealSystemTests)
        {
            return;
        }

        var all = Enum.GetValues<MemoryOperation>();
        var result = await _service.CleanAsync(all);
        result.Steps.Select(s => s.Operation).Should().Equal(all); // in order
        result.Steps.Should().OnlyContain(s => s.Succeeded, string.Join("; ", result.Steps.Where(s => !s.Succeeded).Select(s => $"{s.Operation}: {s.Error}")));
        result.EmptyGained.Should().NotBeNull("the page lists are read before and after");
        // Other programs use memory meanwhile, so no particular gain is required; the purged cache stays small.
        result.After.Lists!.StandbyLowPriority.Should().BeLessThan(result.Before.Lists!.StandbyLowPriority + 256 * MB);
    }

    [Fact]
    public async Task Real_A_Hung_Window_Is_Found_And_Ended()
    {
        if (!RealSystemTests)
        {
            return;
        }

        var title = "wfs-hung-" + Guid.NewGuid().ToString("N")[..8];
        // A form that is shown but whose thread then blocks (Thread.Sleep handles no messages, unlike Start-Sleep):
        // Windows reports it "Not responding" within seconds.
        var hung = PowerShell($"Add-Type -AssemblyName System.Windows.Forms; $f = New-Object System.Windows.Forms.Form; $f.Text = '{title}'; $f.Show(); [System.Windows.Forms.Application]::DoEvents(); [System.Threading.Thread]::Sleep(120000)", window: true);
        try
        {
            (await Until(async () => (await Find(hung.Id))?.NotResponding == true, 30)).Should().BeTrue("Windows marks the window hung");
            var processes = await _service.GetProcessesAsync(TimeSpan.FromMilliseconds(200));
            var entry = processes.Single(p => p.Id == hung.Id);
            entry.WindowTitle.Should().Be(title);
            var suggestion = _service.Suggest(_service.GetSnapshot(), processes, Array.Empty<ServiceEntry>())
                .Single(s => s.Kind == SuggestionKind.EndNotResponding && s.ProcessIds.Contains(hung.Id));
            suggestion.Detail.Should().Contain(title);

            (await _service.EndProcessAsync(hung.Id)).Succeeded.Should().BeTrue();
            hung.WaitForExit(30_000).Should().BeTrue();
        }
        finally
        {
            Kill(hung);
        }
    }

    [Fact]
    public async Task Real_A_Service_Stuck_Starting_That_Never_Ran_Is_Not_Force_Stopped()
    {
        if (!RealSystemTests)
        {
            return;
        }

        // A "service" that never talks to the service manager stays "starting" until the manager gives up (30 s).
        // It runs a copy of PING under a name of its own, so only this test's process is ever checked or ended.
        var name = "WfsStuckTest" + Guid.NewGuid().ToString("N")[..6];
        var sc = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\sc.exe");
        var folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), name);
        var host = System.IO.Path.Combine(folder, name + ".exe");
        Process? starter = null;
        var problems = new List<string>();
        var completed = false;
        try
        {
            // Everything the fixture creates is inside the cleanup scope, so a failure anywhere still removes it.
            System.IO.Directory.CreateDirectory(folder);
            System.IO.File.Copy(Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\PING.EXE"), host);
            // The program path is quoted inside the command line (temp folders can contain spaces).
            Run(sc, $"create {name} binPath= \"\\\"{host}\\\" -n 300 127.0.0.1\" start= demand").Should().Be(0);
            starter = Start(sc, $"start {name}");
            ServiceEntry? stuck = null;
            (await Until(async () =>
            {
                stuck = (await _service.GetServicesAsync()).FirstOrDefault(s => s.Name == name);
                return stuck is { State: ServiceState.StartPending };
            }, 15)).Should().BeTrue("the service is stuck starting");
            stuck!.Pending.Should().BeTrue();
            stuck.OwnProcess.Should().BeTrue();
            stuck.Stuck.Should().BeFalse("it has only just started; stuck means no progress for a while");
            stuck.ProcessId.Should().Be(0, "the service manager learns the process ID only when the service checks in");
            stuck.HostKnown.Should().BeFalse("it never ran, so no process is tied to it");

            // A suggestion's force stop sends nothing to a service that is not (or no longer) stuck.
            var early = await _service.ForceStopIfStuckAsync(name);
            early.Succeeded.Should().BeFalse();
            early.Message.Should().Contain("no longer stuck");
            (await _service.GetServicesAsync()).Single(s => s.Name == name).State.Should().Be(ServiceState.StartPending, "nothing was sent to it");

            var plain = await _service.StopServiceAsync(name, force: false);
            plain.Succeeded.Should().BeFalse("a service that is starting does not accept a stop");

            // Force stop ends only a process tied to the service while it ran; this one never ran, so nothing is ended.
            var forced = await _service.StopServiceAsync(name, force: true);
            forced.Succeeded.Should().BeFalse(forced.Message);
            forced.Message.Should().Contain("cannot be tied to the service");
            (await _service.GetProcessesAsync(TimeSpan.Zero)).Should().Contain(p => string.Equals(p.Path, host, StringComparison.OrdinalIgnoreCase), "its process was left alone");
            (await _service.GetServicesAsync()).Single(s => s.Name == name).State.Should().Be(ServiceState.StartPending);
            completed = true;
        }
        finally
        {
            try
            {
                Kill(starter);
                // The service's own process (this test's copy of PING) never outlives the test.
                foreach (var own in (await _service.GetProcessesAsync(TimeSpan.Zero)).Where(p => string.Equals(p.Path, host, StringComparison.OrdinalIgnoreCase)))
                {
                    var ended = await _service.EndProcessAsync(own.Id, createTime: own.CreateTime);
                    if (!ended.Succeeded)
                    {
                        problems.Add($"its process {own.Id} was not ended: {ended.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                problems.Add($"its process could not be ended: {ex.Message}");
            }
            finally
            {
                try
                {
                    var deleted = Run(sc, $"delete {name}");
                    if (deleted != 0 && deleted != 1060) // 1060: never registered (creation failed), nothing to remove
                    {
                        problems.Add($"sc delete {name} returned {deleted}");
                    }
                }
                catch (Exception ex)
                {
                    // Recorded with the rest: an exception here must not hide an earlier failure or the report below.
                    problems.Add($"sc delete {name} could not run: {ex.Message}");
                }

                try
                {
                    System.IO.Directory.Delete(folder, true);
                }
                catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
                {
                    // Removed with the temp folder later; the service registration is what matters.
                }

                // Reported even when the test already failed (then it cannot fail again without hiding the cause).
                foreach (var problem in problems)
                {
                    _output.WriteLine($"Cleanup of {name}: {problem}");
                }
            }
        }

        if (completed)
        {
            problems.Should().BeEmpty($"the test service {name} and its process must be removed");
        }
    }

    private static int Run(string file, string arguments)
    {
        using var p = Start(file, arguments);
        if (!p.WaitForExit(30000))
        {
            Kill(p);
            return -1;
        }

        return p.ExitCode;
    }
}
