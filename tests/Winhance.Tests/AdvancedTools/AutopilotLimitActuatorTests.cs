using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// The real operations behind plan G7, G9 and G12, run only on child processes this test starts (hidden, no window):
/// a memory cap from a Windows job object that a child which allocates memory cannot pass, and that is lifted cleanly;
/// balancing that lowers two children and puts them back; an end whose Undo starts the program again with its
/// arguments. Never another program.
/// </summary>
[Collection("Autopilot")]
public sealed class AutopilotLimitActuatorTests
{
    private const ulong MB = 1024 * 1024;

    private static readonly string PowerShell = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe");

    /// <summary>
    /// A child that allocates memory on request: each line read is a number of MB to allocate in 10 MB blocks; it
    /// answers "ok" when it got them all, or "refused" when an allocation failed (then it lets go of what it has).
    /// </summary>
    private const string Allocator = """
        $l = New-Object System.Collections.Generic.List[byte[]]
        [Console]::Out.WriteLine('ready')
        while ($true) {
            $n = [Console]::In.ReadLine()
            if ($n -eq $null) { break }
            try {
                for ($i = 0; $i -lt [int]$n; $i += 10) { $l.Add((New-Object byte[] (10MB))) }
                [Console]::Out.WriteLine('ok')
            } catch {
                $l.Clear(); [GC]::Collect()
                [Console]::Out.WriteLine('refused')
            }
        }
        """;

    private static long CreateTime(Process child) => MemoryNative.ReadProcesses().Single(p => p.Id == child.Id).CreateTime;

    private static Process StartAllocator()
    {
        var info = new ProcessStartInfo(PowerShell, "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(Allocator)))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
        };
        return Process.Start(info)!;
    }

    private static async Task<string?> Answer(Process child) =>
        await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(90));

    [Fact]
    public async Task A_Capped_Child_Cannot_Pass_Its_Cap_And_The_Cap_Is_Lifted_Cleanly()
    {
        var actuator = new AutopilotActuator(start: (_, _, _) => throw new InvalidOperationException("not expected to start anything"));
        using var child = StartAllocator();
        try
        {
            (await Answer(child)).Should().Be("ready");
            var created = CreateTime(child);
            child.Refresh();
            var cap = (ulong)child.PrivateMemorySize64 + 150 * MB;

            var step = actuator.Limit(child.Id, created, AutopilotActionKind.MemoryCap, cap);
            step.Ok.Should().BeTrue(step.Message);
            actuator.JobMemory(child.Id, created)!.Value.Cap.Should().Be(cap);

            // It asks for twice the room it has under the cap: Windows refuses the memory and it stays under the cap.
            await child.StandardInput.WriteLineAsync("300");
            (await Answer(child)).Should().Be("refused");
            var job = actuator.JobMemory(child.Id, created)!.Value;
            job.PeakProcessMemory.Should().BeLessThanOrEqualTo(cap, "a capped program cannot pass its cap");
            child.Refresh();
            ((ulong)child.PrivateMemorySize64).Should().BeLessThanOrEqualTo(cap);

            // A cap over what it uses is refused for a program already over it (it would fail at once).
            actuator.Limit(child.Id, created, AutopilotActionKind.MemoryCap, 1 * MB).Message.Should().Contain("more than the cap");

            // Lifted: the job keeps no memory limit, and the same request now succeeds past the old cap.
            var lifted = actuator.Unlimit(child.Id, created, AutopilotActionKind.MemoryCap);
            lifted.Ok.Should().BeTrue(lifted.Message);
            actuator.JobMemory(child.Id, created)!.Value.Cap.Should().Be(0);
            await child.StandardInput.WriteLineAsync("300");
            (await Answer(child)).Should().Be("ok");
            child.Refresh();
            ((ulong)child.PrivateMemorySize64).Should().BeGreaterThan(cap, "the cap is gone");

            // A CPU limit on the same job is set and lifted the same way.
            actuator.Limit(child.Id, created, AutopilotActionKind.CpuLimit, 50).Ok.Should().BeTrue();
            actuator.Unlimit(child.Id, created, AutopilotActionKind.CpuLimit).Message.Should().Be("CPU limit lifted");

            // Winhance restarted (the job handle is gone): Windows cannot take it out of its job, and that is said.
            actuator.Limit(child.Id, created, AutopilotActionKind.CpuLimit, 50).Ok.Should().BeTrue();
            actuator.ForgetJobs();
            var orphan = actuator.Unlimit(child.Id, created, AutopilotActionKind.CpuLimit);
            orphan.Ok.Should().BeFalse();
            orphan.Message.Should().Contain("close it and start it again");
        }
        finally
        {
            AutopilotActuatorTests.Kill(child);
            actuator.ForgetJobs();
        }

        actuator.Unlimit(child.Id, 1, AutopilotActionKind.MemoryCap).Ok.Should().BeTrue("a program that ended needs nothing lifted");
    }

    [Fact]
    public void Balancing_Lowers_Two_Background_Children_And_Puts_Them_Back()
    {
        var actuator = new AutopilotActuator(start: (_, _, _) => throw new InvalidOperationException("not expected to start anything"));
        using var first = AutopilotActuatorTests.StartChild();
        using var second = AutopilotActuatorTests.StartChild();
        try
        {
            var steps = new[] { first, second }.Select(c => (Child: c, Created: CreateTime(c), Step: actuator.Balance(c.Id, CreateTime(c)))).ToList();
            foreach (var (child, _, step) in steps)
            {
                step.Ok.Should().BeTrue(step.Message);
                step.Message.Should().Contain("CPU priority Below normal");
                step.PriorityBefore.Should().Be(0x20u);
                child.Refresh();
                child.PriorityClass.Should().Be(ProcessPriorityClass.BelowNormal);
            }

            foreach (var (child, created, step) in steps)
            {
                var back = actuator.RestoreBalance(child.Id, created, step.PriorityBefore, step.IoPriorityBefore, step.MemoryPriorityBefore);
                back.Ok.Should().BeTrue(back.Message);
                child.Refresh();
                child.PriorityClass.Should().Be(ProcessPriorityClass.Normal);
            }
        }
        finally
        {
            AutopilotActuatorTests.Kill(first);
            AutopilotActuatorTests.Kill(second);
        }
    }

    [Fact]
    public async Task Ending_A_Child_Keeps_What_Undo_Needs_And_Undo_Starts_It_Again_With_Its_Arguments()
    {
        var started = new List<Process>();
        var actuator = new AutopilotActuator(start: (path, arguments, folder) =>
        {
            var again = Process.Start(new ProcessStartInfo(path, arguments) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder })!;
            started.Add(again);
            return again.Id;
        });
        var folder = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32");
        using var child = AutopilotActuatorTests.StartChild(folder);
        try
        {
            var ended = await actuator.EndAsync(child.Id, CreateTime(child), CancellationToken.None);

            ended.Ok.Should().BeTrue(ended.Message);
            child.WaitForExit(30_000).Should().BeTrue();
            ended.ProgramPath.Should().EndWithEquivalentOf("PING.EXE");
            ended.Arguments.Should().Be("-n 120 127.0.0.1");
            ended.WorkingFolder!.TrimEnd('\\').Should().BeEquivalentTo(folder);

            var undo = actuator.Start(ended.ProgramPath!, ended.Arguments, ended.WorkingFolder);

            undo.Ok.Should().BeTrue(undo.Message);
            started.Should().ContainSingle();
            AutopilotActuator.CommandLine(started[0].Id).Should().EndWith("-n 120 127.0.0.1");
        }
        finally
        {
            AutopilotActuatorTests.Kill(child);
            foreach (var p in started)
            {
                AutopilotActuatorTests.Kill(p);
                p.Dispose();
            }
        }
    }
}
