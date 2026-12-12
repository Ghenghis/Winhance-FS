using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// Plan G10: graphics memory per program, the finder for programs that keep it while minimized, and Close and Restart.
/// No user program is ever ended or restarted here: the watch and the page get fixed readings, and the one restart
/// that runs for real works on a hidden process the test started itself.
/// </summary>
public sealed class GpuMemoryTests
{
    private const ulong MB = 1024 * 1024;
    private static readonly DateTime T0 = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    private readonly ITestOutputHelper _output;

    public GpuMemoryTests(ITestOutputHelper output)
    {
        _output = output;
        System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("en-US");
    }

    // ---- Acceptance: the reader agrees with Task Manager's counter within 5 % ----

    /// <summary>
    /// Task Manager's "Dedicated GPU memory" column is the counter <c>\GPU Process Memory(pid_*)\Dedicated Usage</c>.
    /// It is read here on its own (wildcard expanded, one counter per instance, formatted values: a different path
    /// through PDH than the reader's raw array) and compared per process. Values move while programs draw, so each is
    /// read between two readings of the reader; a process passes when it is within 5 % of either or between them. On a
    /// PC without these counters (no GPU driver that has them) there is nothing to compare and the test ends there.
    /// </summary>
    [Fact]
    public void The_Reader_Matches_The_Dedicated_Usage_Counter_Within_Five_Percent()
    {
        using var reader = new GpuMemoryReader();
        if (!reader.Available)
        {
            _output.WriteLine("No GPU Process Memory counters on this PC: nothing to compare.");
            return;
        }

        var before = reader.Read();
        var independent = IndependentCounter.Read();
        var after = reader.Read();
        if (independent == null || independent.Count == 0)
        {
            _output.WriteLine("The counter has no instances on this PC (no GPU in use): nothing to compare.");
            return;
        }

        var compared = 0;
        var failures = new List<string>();
        foreach (var (pid, value) in independent.Where(kv => kv.Value >= 16 * MB))
        {
            var a = before.TryGetValue(pid, out var x) ? x : 0UL;
            var b = after.TryGetValue(pid, out var y) ? y : 0UL;
            if (a == 0 && b == 0)
            {
                continue; // started or ended between the reads
            }

            compared++;
            bool Near(ulong reading) => reading > 0 && Math.Abs((double)value - reading) <= 0.05 * Math.Max(value, reading);
            var between = value >= Math.Min(a, b) && value <= Math.Max(a, b);
            if (!Near(a) && !Near(b) && !between)
            {
                failures.Add($"pid {pid}: counter {value / MB} MB, reader {a / MB} MB then {b / MB} MB");
            }
        }

        _output.WriteLine($"{compared} process(es) with 16 MB or more of dedicated GPU memory compared.");
        failures.Should().BeEmpty();
    }

    // ---- The watch ----

    private sealed class Readings
    {
        public DateTime Now { get; set; } = T0;

        public Dictionary<int, ulong> Gpu { get; } = new();

        public List<ProgramWindowLook> Windows { get; } = new();

        public GpuMemoryWatch Watch() => new(() => Gpu, () => Windows, () => Now);
    }

    [Fact]
    public void A_Program_Minimized_For_Long_Enough_With_Enough_Graphics_Memory_Is_Found()
    {
        var r = new Readings();
        r.Windows.Add(new ProgramWindowLook(10, 1010, "game.exe", "Game", Minimized: true));
        r.Windows.Add(new ProgramWindowLook(11, 1011, "editor.exe", "Notes", Minimized: true));
        r.Windows.Add(new ProgramWindowLook(12, 1012, "browser.exe", "News", Minimized: false));
        r.Gpu[10] = 1500 * MB;
        r.Gpu[11] = 40 * MB;
        r.Gpu[12] = 900 * MB;
        var watch = r.Watch();

        watch.Sample();
        watch.FindMinimizedHolders(TimeSpan.FromMinutes(10), 256 * MB).Should().BeEmpty("nothing has been minimized for 10 minutes yet");

        r.Now = T0.AddMinutes(11);
        watch.Sample();
        var found = watch.FindMinimizedHolders(TimeSpan.FromMinutes(10), 256 * MB);

        found.Should().ContainSingle();
        found[0].Should().Be(new MinimizedGpuHolder(10, 1010, "game.exe", "Game", 1500 * MB, T0));
        watch.FindMinimizedHolders(TimeSpan.FromMinutes(10), 16 * MB).Select(h => h.Name).Should().Equal("game.exe", "editor.exe");
    }

    [Fact]
    public void Restoring_A_Window_Starts_The_Count_Again_And_A_Program_That_Ended_Is_Forgotten()
    {
        var r = new Readings();
        r.Windows.Add(new ProgramWindowLook(10, 1010, "game.exe", "Game", Minimized: true));
        r.Gpu[10] = 1500 * MB;
        var watch = r.Watch();
        watch.Sample();

        r.Now = T0.AddMinutes(20);
        r.Windows[0] = r.Windows[0] with { Minimized = false };
        watch.Sample();
        r.Now = T0.AddMinutes(21);
        r.Windows[0] = r.Windows[0] with { Minimized = true };
        watch.Sample();
        watch.FindMinimizedHolders(TimeSpan.FromMinutes(10), 256 * MB).Should().BeEmpty("it was restored a minute ago");

        r.Now = T0.AddMinutes(40);
        watch.Sample();
        watch.FindMinimizedHolders(TimeSpan.FromMinutes(10), 256 * MB).Single().MinimizedSinceUtc.Should().Be(T0.AddMinutes(21));

        // The same ID reused by another program is a new program; the old one is gone.
        r.Windows[0] = new ProgramWindowLook(10, 2020, "other.exe", "Other", Minimized: true);
        watch.Sample();
        watch.FindMinimizedHolders(TimeSpan.Zero, 1).Single().CreateTime.Should().Be(2020);
        watch.FindMinimizedHolders(TimeSpan.FromMinutes(1), 1).Should().BeEmpty();
    }

    [Fact]
    public void The_Real_Watch_Looks_Without_Failing_And_Never_Lists_Winhance()
    {
        using var watch = new GpuMemoryWatch();

        watch.Sample();

        watch.FindMinimizedHolders(TimeSpan.Zero, 0).Should().NotContain(h => h.ProcessId == Environment.ProcessId);
        watch.IsWatching.Should().BeFalse("it starts only when the app starts its background work");
    }

    // ---- The page ----

    private static (MemoryCleanerViewModel Vm, Mock<IMemoryCleanerService> Service, List<string> Asked, Mock<IGpuMemoryWatch> Watch) Page(bool answer)
    {
        var service = new Mock<IMemoryCleanerService>();
        var watch = new Mock<IGpuMemoryWatch>();
        watch.SetupGet(w => w.Available).Returns(true);
        watch.SetupGet(w => w.IsWatching).Returns(true);
        watch.Setup(w => w.FindMinimizedHolders(It.IsAny<TimeSpan>(), It.IsAny<ulong>()))
            .Returns(new[] { new MinimizedGpuHolder(10, 1010, "game.exe", "Game", 1500 * MB, T0) });
        var asked = new List<string>();
        var vm = new MemoryCleanerViewModel(service.Object, null)
        {
            GpuWatch = watch.Object,
            Confirm = (_, message) =>
            {
                asked.Add(message);
                return answer;
            },
            Now = () => T0.AddMinutes(25).ToLocalTime(),
        };
        return (vm, service, asked, watch);
    }

    [Fact]
    public async Task The_Finder_Lists_Minimized_Holders_With_The_Chosen_Time_And_Size()
    {
        var (vm, _, _, watch) = Page(answer: true);
        vm.GpuMinutes = 15;
        vm.GpuThresholdMb = 512;

        await vm.FindGpuHoldersCommand.ExecuteAsync(null);

        watch.Verify(w => w.Sample());
        watch.Verify(w => w.FindMinimizedHolders(TimeSpan.FromMinutes(15), 512 * MB));
        vm.GpuHolders.Should().ContainSingle().Which.Text.Should().Be("game.exe (10): 1.5 GB of graphics memory, minimized for 25 min (\"Game\")");
        vm.GpuHolderSummary.Should().Be("1 minimized program(s) hold 1.5 GB of graphics memory.");
    }

    [Fact]
    public async Task Close_And_Restart_Ask_First_And_Act_Only_On_The_Same_Process()
    {
        var (vm, service, asked, _) = Page(answer: true);
        service.Setup(s => s.EndProcessAsync(10, false, 1010, It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(true, "Ended game.exe"));
        service.Setup(s => s.RestartProcessAsync(10, 1010, It.IsAny<CancellationToken>())).ReturnsAsync(new ProcessActionResult(true, "Restarted game.exe (new process 77)"));
        service.Setup(s => s.GetProcessesAsync(It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<ProcessEntry>());
        await vm.FindGpuHoldersCommand.ExecuteAsync(null);

        await vm.RestartGpuHolderCommand.ExecuteAsync(vm.GpuHolders[0]);

        asked.Should().ContainSingle().Which.Should().Contain("Restart game.exe (10)?").And.Contain("Unsaved work in it is lost.");
        service.Verify(s => s.RestartProcessAsync(10, 1010, It.IsAny<CancellationToken>()), Times.Once);
        vm.GpuHolders[0].Done.Should().BeTrue();
        vm.IsBusy.Should().BeFalse();

        await vm.FindGpuHoldersCommand.ExecuteAsync(null);
        await vm.CloseGpuHolderCommand.ExecuteAsync(vm.GpuHolders[0]);

        asked.Should().HaveCount(2);
        asked[1].Should().Contain("Close game.exe (10)?");
        service.Verify(s => s.EndProcessAsync(10, false, 1010, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Answering_No_Ends_And_Restarts_Nothing()
    {
        var (vm, service, asked, _) = Page(answer: false);
        await vm.FindGpuHoldersCommand.ExecuteAsync(null);

        await vm.CloseGpuHolderCommand.ExecuteAsync(vm.GpuHolders[0]);
        await vm.RestartGpuHolderCommand.ExecuteAsync(vm.GpuHolders[0]);

        asked.Should().HaveCount(2);
        service.Verify(s => s.EndProcessAsync(It.IsAny<int>(), It.IsAny<bool>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        service.Verify(s => s.RestartProcessAsync(It.IsAny<int>(), It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
        vm.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void The_Process_List_And_History_Show_Graphics_Memory()
    {
        var entry = new ProcessEntry(10, 1, "game.exe", @"C:\Games\game.exe", null, 1, 800 * MB, 600 * MB, 0, TimeSpan.Zero, null, 30, 400, "Game", false, false, false, false, Array.Empty<string>())
        {
            GpuMemory = 1536 * MB,
            Minimized = true,
        };
        var row = new ProcessRow(entry);
        row.GpuText.Should().Be("1.5 GB");
        row.Status.Should().Contain("Minimized");
        row.Tooltip.Should().Contain("Graphics memory: 1.5 GB while minimized");
        new ProcessRow(new ProcessEntry(11, 1, "calc.exe", null, null, 1, MB, MB, 0, TimeSpan.Zero, null, 1, 1, null, false, false, false, false, Array.Empty<string>())).GpuText.Should().BeEmpty();

        var points = new[]
        {
            new ProcessPoint(T0, 500 * MB, 400 * MB, 1, 100, 10, 200 * MB),
            new ProcessPoint(T0.AddMinutes(1), 510 * MB, 400 * MB, 1, 100, 10, 900 * MB),
            new ProcessPoint(T0.AddMinutes(2), 520 * MB, 400 * MB, 1, 100, 10, 700 * MB),
        };
        var history = new HistoryRow(new ProcessHistory(new HistoryProcess("game.exe", 10, 1010), points), null);
        history.GpuText.Should().Be("700 MB");
        history.Tooltip.Should().Contain("Graphics memory: 700 MB now, 900 MB at most");
    }

    // ---- Restart ----

    [Fact]
    public async Task Restart_Never_Touches_Winhance_Or_Windows()
    {
        var restarter = new ProgramRestarter(_ => throw new InvalidOperationException("must not start anything"));

        (await restarter.RestartAsync(Environment.ProcessId, 0, CancellationToken.None)).Succeeded.Should().BeFalse();
        (await restarter.RestartAsync(4, 0, CancellationToken.None)).Succeeded.Should().BeFalse();
    }

    [Fact]
    public async Task Restart_Ends_The_Program_And_Starts_It_Again_With_Its_Command_Line_And_Folder()
    {
        // A hidden program the test starts itself (never a user's): ping waits a minute and draws nothing.
        var folder = System.IO.Path.GetTempPath().TrimEnd('\\');
        using var own = Process.Start(new ProcessStartInfo("ping.exe", "-n 60 127.0.0.1")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
        })!;
        RestartPlan? started = null;
        try
        {
            var restarter = new ProgramRestarter(plan =>
            {
                started = plan;
                return 4242;
            });
            var createTime = own.StartTime.ToFileTime();

            var result = await restarter.RestartAsync(own.Id, createTime, CancellationToken.None);

            result.Succeeded.Should().BeTrue(result.Message);
            result.Message.Should().Contain("new process 4242");
            own.WaitForExit(30_000).Should().BeTrue("the old process is ended first");
            started.Should().NotBeNull();
            started!.Path.Should().EndWithEquivalentOf("ping.exe");
            started.Arguments.Should().Be("-n 60 127.0.0.1");
            started.Folder.TrimEnd('\\').Should().BeEquivalentTo(folder);
            started.WithoutAdminRights.Should().BeFalse("it ran with the test's own rights");
        }
        finally
        {
            if (!own.HasExited)
            {
                own.Kill();
            }
        }
    }

    [Fact]
    public async Task Restart_Leaves_A_Reused_Process_ID_Alone()
    {
        using var own = Process.Start(new ProcessStartInfo("ping.exe", "-n 30 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            var restarter = new ProgramRestarter(_ => throw new InvalidOperationException("must not start anything"));

            var result = await restarter.RestartAsync(own.Id, own.StartTime.ToFileTime() + 1, CancellationToken.None);

            result.AlreadyGone.Should().BeTrue();
            own.HasExited.Should().BeFalse("a different start time means a different program, left alone");
        }
        finally
        {
            own.Kill();
        }
    }

    /// <summary>The Dedicated Usage counter read on its own: wildcard expanded, one counter per instance, formatted.</summary>
    private static class IndependentCounter
    {
        public static Dictionary<int, ulong>? Read()
        {
            uint length = 0;
            var path = @"\GPU Process Memory(pid_*)\Dedicated Usage";
            var status = PdhExpandWildCardPath(null, path, null, ref length, 0);
            if (status != PdhMoreData || length == 0)
            {
                return null;
            }

            var buffer = new char[length];
            if (PdhExpandWildCardPath(null, path, buffer, ref length, 0) != 0)
            {
                return null;
            }

            var paths = new string(buffer, 0, (int)length).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (PdhOpenQuery(null, IntPtr.Zero, out var query) != 0)
            {
                return null;
            }

            try
            {
                var counters = new List<(int Pid, IntPtr Counter)>();
                foreach (var p in paths)
                {
                    var open = p.IndexOf("(pid_", StringComparison.Ordinal);
                    var end = open < 0 ? -1 : p.IndexOf('_', open + 5);
                    if (end < 0 || !int.TryParse(p.AsSpan(open + 5, end - open - 5), out var pid))
                    {
                        continue;
                    }

                    if (PdhAddCounter(query, p, IntPtr.Zero, out var counter) == 0)
                    {
                        counters.Add((pid, counter));
                    }
                }

                if (PdhCollectQueryData(query) != 0)
                {
                    return null;
                }

                var result = new Dictionary<int, ulong>();
                foreach (var (pid, counter) in counters)
                {
                    if (PdhGetFormattedCounterValue(counter, PdhFmtLarge, out _, out var value) == 0 && value.CStatus == 0 && value.LargeValue > 0)
                    {
                        result[pid] = (result.TryGetValue(pid, out var sum) ? sum : 0) + (ulong)value.LargeValue;
                    }
                }

                return result;
            }
            finally
            {
                PdhCloseQuery(query);
            }
        }

        private const uint PdhMoreData = 0x800007D2;
        private const uint PdhFmtLarge = 0x00000400;

        [StructLayout(LayoutKind.Explicit)]
        private struct PdhFmtCounterValue
        {
            [FieldOffset(0)]
            public uint CStatus;

            [FieldOffset(8)]
            public long LargeValue;
        }

        [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhExpandWildCardPathW")]
        private static extern uint PdhExpandWildCardPath(string? source, string wildCardPath, [Out] char[]? expandedPathList, ref uint pathListLength, uint flags);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
        private static extern uint PdhOpenQuery(string? source, IntPtr userData, out IntPtr query);

        [DllImport("pdh.dll", CharSet = CharSet.Unicode, EntryPoint = "PdhAddCounterW")]
        private static extern uint PdhAddCounter(IntPtr query, string path, IntPtr userData, out IntPtr counter);

        [DllImport("pdh.dll")]
        private static extern uint PdhCollectQueryData(IntPtr query);

        [DllImport("pdh.dll")]
        private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PdhFmtCounterValue value);

        [DllImport("pdh.dll")]
        private static extern uint PdhCloseQuery(IntPtr query);
    }
}
