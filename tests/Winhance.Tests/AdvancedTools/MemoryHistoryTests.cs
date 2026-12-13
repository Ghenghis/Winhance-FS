using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>2.0.0 Memory history (plan G3) and leak detection by measurement (G4).</summary>
public sealed class MemoryHistoryTests : IDisposable
{
    /// <summary>The cheap commit and kernel pool reader, in bytes.</summary>
    private static class MemoryCleanerService_Native
    {
        public static (ulong Committed, ulong Paged, ulong NonPaged)? Performance()
        {
            var page = (ulong)Environment.SystemPageSize;
            return MemoryNative.ReadPerformance() is { } p ? (p.CommittedPages * page, p.PagedPoolPages * page, p.NonPagedPoolPages * page) : null;
        }
    }

    private const double MB = 1024 * 1024;
    private static readonly DateTime T0 = new(2026, 12, 5, 9, 0, 0);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wfs-history-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, true);
        }
    }

    private static readonly HistoryProcess App = new("leaky.exe", 4242, 133_000_000_000_000_000);

    /// <summary>A process series every 30 seconds for <paramref name="minutes"/>, private memory from a function of the minute.</summary>
    private static ProcessHistory Series(HistoryProcess process, int minutes, Func<double, double> megabytes, Func<double, int>? handles = null) =>
        new(process, Enumerable.Range(0, (minutes * 2) + 1)
            .Select(i => i / 2.0)
            .Select(m => new ProcessPoint(T0.AddMinutes(m), (ulong)(megabytes(m) * MB), (ulong)(megabytes(m) * MB), 1, handles?.Invoke(m) ?? 500, 20, 0))
            .ToList());

    private static MemoryHistoryRange Range(params ProcessHistory[] processes) =>
        new(T0, T0.AddDays(1), Array.Empty<SystemPoint>(), processes);

    // Small, repeatable noise (no randomness in tests).
    private static double Noise(double m) => Math.Sin(m * 7.3) * 0.3;

    [Fact]
    public void A_Program_Leaking_1_MB_A_Minute_Is_Flagged_Within_30_Minutes()
    {
        LeakDetector.Find(Range(Series(App, 20, m => 120 + m + Noise(m)))).Should().BeEmpty("20 minutes is too short to call it a leak");

        var found = LeakDetector.Find(Range(Series(App, 30, m => 120 + m + Noise(m))));
        var leak = found.Should().ContainSingle().Which;
        leak.Kind.Should().Be(LeakKind.Memory);
        leak.Process.Should().Be(App);
        leak.GrowthPerHour.Should().BeApproximately(60 * MB, 3 * MB);
        leak.Steadiness.Should().BeGreaterThan(0.85);
        leak.Detail.Should().Contain("an hour");
    }

    [Fact]
    public void A_Browser_In_Use_Is_Not_A_Leak()
    {
        // Tabs open (memory rises), pages are released (it falls back), all day long; plus a long climb with drops.
        var browser = new HistoryProcess("browser.exe", 100, 1);
        var sawtooth = Series(browser, 180, m => 900 + ((m % 20) * 15) + Noise(m));
        var busy = Series(browser with { Id = 101 }, 180, m => 900 + (m * 1.5) + (Math.Sin(m / 3) * 60));
        LeakDetector.Find(Range(sawtooth, busy)).Should().BeEmpty();

        var flat = Series(App, 240, m => 300 + Noise(m));
        LeakDetector.Find(Range(flat)).Should().BeEmpty("no growth");
    }

    [Fact]
    public void An_Old_Leak_Ended_By_A_Restart_Is_Judged_From_The_Restart()
    {
        // Leaked for two hours, then the program was restarted (a large drop) and has been flat since.
        var history = Series(App, 240, m => m < 120 ? 100 + (m * 2) : 100 + Noise(m));
        LeakDetector.Find(Range(history)).Should().BeEmpty();
    }

    [Fact]
    public void Growth_Across_Gaps_In_Recording_Is_Not_A_Leak()
    {
        // The app was open for four short sessions over three hours; the kernel pools were a little higher each time,
        // but flat within each session. A straight line through those clusters is not evidence of a leak.
        var sessions = new[] { 0, 60, 120, 180 };
        var pool = sessions.SelectMany((start, k) => Enumerable.Range(0, 9)
                .Select(i => new SystemPoint(T0.AddMinutes(start + (i / 2.0)), (ulong)(8000 * MB), (ulong)(16000 * MB), (ulong)((400 + (k * 80)) * MB), (ulong)(200 * MB))))
            .ToList();
        var range = new MemoryHistoryRange(T0, T0.AddDays(1), pool, Array.Empty<ProcessHistory>());
        LeakDetector.Find(range).Should().BeEmpty();

        // The same for a program recorded in sessions.
        var program = new ProcessHistory(App, sessions.SelectMany((start, k) => Enumerable.Range(0, 9)
                .Select(i => new ProcessPoint(T0.AddMinutes(start + (i / 2.0)), (ulong)((200 + (k * 40)) * MB), 0, 0, 100, 10, 0)))
            .ToList());
        LeakDetector.Find(Range(program)).Should().BeEmpty();

        // Continuous recording of the same growth is still a leak.
        LeakDetector.Find(Range(Series(App, 40, m => 200 + m))).Should().ContainSingle();
    }

    [Fact]
    public void Handle_And_Kernel_Pool_Leaks_Are_Flagged()
    {
        var handles = Series(App, 60, m => 200 + Noise(m), m => 1000 + (int)(m * 40));
        LeakDetector.Find(Range(handles)).Should().ContainSingle(s => s.Kind == LeakKind.Handles)
            .Which.GrowthPerHour.Should().BeApproximately(2400, 50);

        var pool = Enumerable.Range(0, 241).Select(i => i / 2.0)
            .Select(m => new SystemPoint(T0.AddMinutes(m), (ulong)(8000 * MB), (ulong)(16000 * MB), (ulong)((400 + m) * MB), (ulong)(200 * MB)))
            .ToList();
        var range = new MemoryHistoryRange(T0, T0.AddDays(1), pool, Array.Empty<ProcessHistory>());
        LeakDetector.Find(range).Should().ContainSingle(s => s.Kind == LeakKind.KernelPool)
            .Which.Detail.Should().Contain("driver");
    }

    [Fact]
    public void Regression_Gives_Slope_And_Fit()
    {
        var line = Enumerable.Range(0, 10).Select(i => (T0.AddSeconds(i * 10), 5.0 + (2 * i * 10))).ToList();
        var (slope, fit) = LeakDetector.Regression(line);
        slope.Should().BeApproximately(2, 1e-9);
        fit.Should().BeApproximately(1, 1e-9);
    }

    // ---------------- File store ----------------

    private static MemoryHistoryStore.Sample Sample(DateTime time, int processes, double scale = 1) =>
        new(time,
            new SystemPoint(time, (ulong)(8000 * MB), (ulong)(16000 * MB), (ulong)(512 * MB), (ulong)(256 * MB)),
            Enumerable.Range(0, processes)
                .Select(i => (new HistoryProcess($"app{i}.exe", 1000 + i, 133_000_000_000_000_000 + i),
                              new ProcessPoint(time, (ulong)((50 + (i * 7) + scale) * MB), (ulong)((40 + (i * 5)) * MB), 2.5, 300 + i, 12, (ulong)(i == 0 ? 512 * MB : 0))))
                .ToList());

    [Fact]
    public void Samples_Are_Written_And_Read_Back_Across_Midnight()
    {
        var defined = new Dictionary<string, Dictionary<(int, long), int>>();
        var times = new[] { new DateTime(2026, 12, 4, 23, 59, 0), new DateTime(2026, 12, 4, 23, 59, 30), new DateTime(2026, 12, 5, 0, 0, 0) };
        MemoryHistoryStore.Append(_folder, times.Take(2).Select(t => Sample(t, 3)), defined);
        MemoryHistoryStore.Append(_folder, times.Skip(2).Select(t => Sample(t, 3, scale: 5)), new()); // a new run: numbering re-read
        Directory.GetFiles(_folder).Should().HaveCount(2, "one file per day");

        var range = MemoryHistoryStore.Read(_folder, times[0], times[2]);
        range.System.Select(s => s.Time).Should().Equal(times);
        range.System[0].KernelPaged.Should().Be((ulong)(512 * MB));
        range.Processes.Should().HaveCount(3);
        var first = range.Processes.Single(p => p.Process.Name == "app0.exe");
        first.Process.Id.Should().Be(1000);
        first.Points.Should().HaveCount(3);
        first.Points[0].PrivateBytes.Should().Be((ulong)(51 * MB));
        first.Points[2].PrivateBytes.Should().Be((ulong)(55 * MB));
        first.Points[0].CpuPercent.Should().Be(2.5);
        first.Points[0].Handles.Should().Be(300);
        first.Points[0].GpuMemory.Should().Be((ulong)(512 * MB));

        MemoryHistoryStore.Read(_folder, times[2], times[2]).System.Should().ContainSingle("only the asked range");
    }

    [Fact]
    public void A_Record_Cut_Off_By_A_Crash_Is_Ignored()
    {
        var defined = new Dictionary<string, Dictionary<(int, long), int>>();
        MemoryHistoryStore.Append(_folder, new[] { Sample(T0, 4), Sample(T0.AddSeconds(30), 4) }, defined);
        var file = Directory.GetFiles(_folder).Single();
        var bytes = File.ReadAllBytes(file);
        File.WriteAllBytes(file, bytes[..^7]); // the last sample loses its end

        var range = MemoryHistoryStore.Read(_folder, T0, T0.AddMinutes(1));
        range.System.Should().ContainSingle().Which.Time.Should().Be(T0);
        range.Processes.Should().OnlyContain(p => p.Points.Count == 1);
    }

    [Fact]
    public void A_Week_Stays_Under_20_MB_And_Older_Days_Are_Removed()
    {
        // A busy day: 2,880 samples of 40 processes whose figures change every sample.
        var defined = new Dictionary<string, Dictionary<(int, long), int>>();
        var day = new DateTime(2026, 12, 1);
        MemoryHistoryStore.Append(_folder, Enumerable.Range(0, 2880).Select(i => Sample(day.AddSeconds(i * 30), 40, scale: i % 97)), defined);
        var perDay = new FileInfo(MemoryHistoryStore.FileFor(_folder, day)).Length;
        (perDay * 7).Should().BeLessThan(20L * 1024 * 1024, $"a day is {perDay / 1024} KB");

        File.Copy(MemoryHistoryStore.FileFor(_folder, day), MemoryHistoryStore.FileFor(_folder, day.AddDays(-10)));
        MemoryHistoryStore.Prune(_folder, day.AddDays(1), MemoryHistoryService.Keep).Should().Be(1);
        File.Exists(MemoryHistoryStore.FileFor(_folder, day)).Should().BeTrue();
    }

    // ---------------- Recorder on this PC ----------------

    private static Process PowerShell(string command) => Process.Start(new ProcessStartInfo(
        Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"),
        $"-NoProfile -ExecutionPolicy Bypass -Command \"{command}\"")
    { UseShellExecute = false, CreateNoWindow = true })!;

    [Fact]
    public async Task The_Recorder_Finds_A_Real_Leak_And_Not_A_Busy_Program()
    {
        // A real program that leaks 8 MB a second and one that allocates and releases 150 MB over and over. Time is
        // scaled: samples every second, a leak judged after 25 seconds (as 25 minutes would be at 30-second samples).
        var leaker = PowerShell("$k = New-Object System.Collections.ArrayList; while ($true) { $b = New-Object byte[] (8MB); for ($i = 0; $i -lt $b.Length; $i += 4096) { $b[$i] = 1 }; [void]$k.Add($b); Start-Sleep -Milliseconds 1000 }");
        var busy = PowerShell("while ($true) { $k = New-Object System.Collections.ArrayList; for ($j = 0; $j -lt 15; $j++) { $b = New-Object byte[] (10MB); for ($i = 0; $i -lt $b.Length; $i += 4096) { $b[$i] = 1 }; [void]$k.Add($b); Start-Sleep -Milliseconds 300 }; $k = $null; [GC]::Collect(); Start-Sleep -Milliseconds 500 }");
        var service = new MemoryHistoryService(_folder, TimeSpan.FromSeconds(1), onBattery: () => false);
        try
        {
            // PowerShell can take many seconds to start on a busy CI runner; recording starts once the leaker really
            // allocates, so it grows for the whole recording (a late start left it too little time to be judged).
            var startedAt = Stopwatch.StartNew();
            leaker.Refresh();
            var first = leaker.PrivateMemorySize64;
            while (startedAt.Elapsed < TimeSpan.FromSeconds(90))
            {
                await Task.Delay(500);
                leaker.Refresh();
                if (leaker.HasExited || leaker.PrivateMemorySize64 - first > 20 * MB)
                {
                    break;
                }
            }

            leaker.HasExited.Should().BeFalse("the leaking test program runs");
            var watch = Stopwatch.StartNew();
            var took = new List<TimeSpan>(); // CPU time of each sample
            var elapsed = new List<TimeSpan>(); // wall-clock time of each sample
            for (var i = 0; i < 45; i++)
            {
                // The sample runs at high thread priority, so its wall-clock time is what it costs and what it waits
                // for, not how long other test classes running in parallel kept it off the processor.
                var (sample, cpu, wall) = AtHighPriority(service.Tick);
                sample.Should().NotBeNull();
                if (i > 0) // the first sample includes loading the code
                {
                    took.Add(cpu);
                    elapsed.Add(wall);
                }
                await Task.Delay(1000);
            }

            // The budget is CPU cost, so it is measured as CPU time of the sampling thread (user + kernel, the kernel
            // snapshot included) and judged on the average: on a busy machine (shared CI runners) a sample waits longer
            // but costs no more CPU, and wall-clock time would count that wait.
            TimeSpan.FromTicks((long)took.Average(t => t.Ticks)).Should().BeLessThan(TimeSpan.FromMilliseconds(150), "a sample is cheap (one kernel snapshot, no process opened): under 0.5 % of one core at one sample every 30 seconds");
            // Wall-clock time: on a shared CI runner one sample can wait for the machine (seen: 1.2 s), so one slow
            // sample is allowed; a sample that really stalls is caught by the 3-second limit, repeated slowness by the
            // count.
            elapsed.Count(t => t > TimeSpan.FromMilliseconds(500)).Should().BeLessThanOrEqualTo(1, "samples do not stall");
            elapsed.Max().Should().BeLessThan(TimeSpan.FromSeconds(3), "no sample stalls");

            var range = await service.ReadAsync(DateTime.Now.AddMinutes(-5), DateTime.Now.AddMinutes(1));
            var scaled = LeakDetector.Rules.Default with
            {
                MinDuration = TimeSpan.FromSeconds(25),
                MinMemoryPerHour = 30 * MB * 60, // per hour at 60 times the speed
                MinMemoryGrowth = 20 * MB,
                MinPoints = 6,
            };
            var leaks = LeakDetector.Find(range, scaled);
            leaks.Should().Contain(s => s.Kind == LeakKind.Memory && s.Process!.Id == leaker.Id, "the leaking program grows steadily");
            leaks.Should().NotContain(s => s.Process != null && s.Process.Id == busy.Id, "the busy program rises and falls");
            range.Processes.Should().Contain(p => p.Process.Id == busy.Id, "it was recorded, just not called a leak");
            service.GetStatus().FileBytes.Should().BeGreaterThan(0);
        }
        finally
        {
            service.Dispose();
            foreach (var p in new[] { leaker, busy })
            {
                try
                {
                    p.Kill(true);
                }
                catch (InvalidOperationException)
                {
                }
            }
        }
    }

    [Fact]
    public async Task On_Battery_Nothing_Is_Written_Until_The_PC_Is_Plugged_In()
    {
        var battery = true;
        var service = new MemoryHistoryService(_folder, TimeSpan.FromSeconds(30), onBattery: () => battery);
        service.Tick();
        service.Tick();
        Directory.Exists(_folder).Should().BeFalse("no disk activity on battery");
        service.GetStatus().HeldForBattery.Should().BeTrue();
        (await service.ReadAsync(DateTime.Now.AddMinutes(-1), DateTime.Now.AddMinutes(1))).System.Should().HaveCount(2, "held samples still show in the app");

        battery = false;
        service.Tick();
        MemoryHistoryStore.Read(_folder, DateTime.Now.AddMinutes(-1), DateTime.Now.AddMinutes(1)).System.Should().HaveCount(3, "all of them are written once plugged in");
        service.GetStatus().HeldForBattery.Should().BeFalse();
    }

    [Fact]
    public void Commit_And_Kernel_Pools_Are_Read_Cheaply_And_Match_Windows()
    {
        var mine = MemoryCleanerService_Native.Performance();
        mine.Should().NotBeNull();
        var snapshot = new MemoryCleanerService().GetSnapshot(); // GetPerformanceInfo: the documented (slow) source
        ((double)mine!.Value.Paged).Should().BeApproximately(snapshot.KernelPaged, snapshot.KernelPaged * 0.10 + (64 * MB));
        ((double)mine.Value.NonPaged).Should().BeApproximately(snapshot.KernelNonPaged, snapshot.KernelNonPaged * 0.10 + (64 * MB));
        ((double)mine.Value.Committed).Should().BeApproximately(snapshot.CommitTotal, snapshot.CommitTotal * 0.05 + (256 * MB));

        var (_, _, wall) = AtHighPriority(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                MemoryCleanerService_Native.Performance();
            }

            return 0;
        });

        wall.Should().BeLessThan(TimeSpan.FromMilliseconds(100), "100 reads take well under a tenth of a second");
    }

    [Fact]
    public void Gpu_Memory_Counters_Are_Read_Without_Failing()
    {
        using var gpu = new GpuMemoryReader();
        var map = gpu.Read();
        map.Should().NotBeNull();
        // A PC without a GPU (build machines) reports nothing; whatever is reported is a real amount.
        map.Values.Where(v => v <= 0).Should().BeEmpty();
    }

    /// <summary>
    /// Runs <paramref name="work"/> on the calling thread at the highest thread priority and returns its result, the CPU
    /// time it used and its wall-clock time. The full test suite runs many test classes at once; at normal priority a
    /// measured call can wait for the processor behind them, which is the machine's load, not the call's cost.
    /// </summary>
    private static (T Result, TimeSpan Cpu, TimeSpan Wall) AtHighPriority<T>(Func<T> work)
    {
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        thread.Priority = ThreadPriority.Highest;
        try
        {
            var cpu = ThreadCpuTime();
            var wall = Stopwatch.StartNew();
            var result = work();
            wall.Stop();
            return (result, ThreadCpuTime() - cpu, wall.Elapsed);
        }
        finally
        {
            thread.Priority = priority;
        }
    }

    /// <summary>CPU time (user + kernel) the calling thread has used so far.</summary>
    private static TimeSpan ThreadCpuTime()
    {
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user).Should().BeTrue();
        return TimeSpan.FromTicks(kernel + user);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
}
