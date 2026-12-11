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

/// <summary>
/// Autopilot's real process operations (plan Z10, G7), each with its undo, against a child process the test starts
/// (PING, hidden, no window); never another program.
/// </summary>
[Collection("Autopilot")]
public sealed class AutopilotActuatorTests
{
    private static readonly string Ping = Environment.ExpandEnvironmentVariables(@"%SystemRoot%\System32\PING.EXE");

    private readonly AutopilotActuator _actuator = new(start: (_, _) => throw new InvalidOperationException("not expected to start anything"));

    /// <summary>A hidden child process that waits two minutes (PING to this PC).</summary>
    internal static Process StartChild()
    {
        var child = Process.Start(new ProcessStartInfo(Ping, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;

        // A child takes its parent's priority class; CI runs the tests at Below normal, so start from Normal here.
        child.PriorityClass = ProcessPriorityClass.Normal;
        return child;
    }

    internal static void Kill(Process child)
    {
        try
        {
            if (!child.HasExited)
            {
                child.Kill();
                child.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
            // gone
        }
    }

    private static long CreateTime(Process child) => MemoryNative.ReadProcesses().Single(p => p.Id == child.Id).CreateTime;

    [Fact]
    public void Lower_Priority_And_Its_Undo()
    {
        using var child = StartChild();
        try
        {
            var created = CreateTime(child);
            _actuator.Look(child.Id, created)!.Priority.Should().Be(0x20u, "a child starts at Normal priority");

            var step = _actuator.LowerPriority(child.Id, created);

            step.Ok.Should().BeTrue(step.Message);
            step.PriorityBefore.Should().Be(0x20u);
            step.PriorityAfter.Should().Be(AutopilotActuator.BelowNormalPriorityClass);
            child.Refresh();
            child.PriorityClass.Should().Be(ProcessPriorityClass.BelowNormal);

            var undo = _actuator.Restore(child.Id, created, AutopilotActionKind.LowerPriority, step.PriorityBefore, false);
            undo.Ok.Should().BeTrue(undo.Message);
            child.Refresh();
            child.PriorityClass.Should().Be(ProcessPriorityClass.Normal);
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public void Efficiency_Mode_And_Its_Undo()
    {
        using var child = StartChild();
        try
        {
            var created = CreateTime(child);

            var step = _actuator.SetEfficiency(child.Id, created);

            step.Ok.Should().BeTrue(step.Message);
            step.EfficiencyBefore.Should().BeFalse();
            step.EfficiencyAfter.Should().BeTrue();
            var look = _actuator.Look(child.Id, created)!;
            look.Efficiency.Should().BeTrue();
            look.Priority.Should().Be(0x40u, "Efficiency mode runs at Idle priority, as in Task Manager");

            var undo = _actuator.Restore(child.Id, created, AutopilotActionKind.EfficiencyMode, step.PriorityBefore, step.EfficiencyBefore);
            undo.Ok.Should().BeTrue(undo.Message);
            look = _actuator.Look(child.Id, created)!;
            look.Efficiency.Should().BeFalse();
            look.Priority.Should().Be(0x20u);
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public void Undo_Leaves_A_Priority_Someone_Else_Changed_Since()
    {
        using var child = StartChild();
        try
        {
            var created = CreateTime(child);
            var step = _actuator.LowerPriority(child.Id, created);
            step.Ok.Should().BeTrue(step.Message);
            child.PriorityClass = ProcessPriorityClass.AboveNormal; // the user changed it in Task Manager

            var undo = _actuator.Restore(child.Id, created, AutopilotActionKind.LowerPriority, step.PriorityBefore, false);

            undo.Message.Should().Contain("changed since");
            child.Refresh();
            child.PriorityClass.Should().Be(ProcessPriorityClass.AboveNormal);
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public void Trim_Reports_The_Memory_Before_And_After()
    {
        using var child = StartChild();
        try
        {
            var created = CreateTime(child);
            var step = _actuator.Trim(child.Id, created);

            step.Ok.Should().BeTrue(step.Message);
            step.MemoryBefore.Should().BeGreaterThan(0);
            step.MemoryAfter.Should().BeLessThanOrEqualTo(step.MemoryBefore);
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public void A_Process_That_Is_Not_The_One_Seen_Winhance_And_The_System_Are_Left_Alone()
    {
        using var child = StartChild();
        try
        {
            var created = CreateTime(child);
            var other = _actuator.LowerPriority(child.Id, created + 1);
            other.Ok.Should().BeFalse("a different start time is a different process (IDs are reused)");
            child.Refresh();
            child.PriorityClass.Should().Be(ProcessPriorityClass.Normal);

            _actuator.LowerPriority(Environment.ProcessId, 0).Ok.Should().BeFalse("never Winhance itself");
            _actuator.SetEfficiency(4, 0).Ok.Should().BeFalse("never the System process");
            var restored = _actuator.Restore(child.Id, created + 1, AutopilotActionKind.LowerPriority, 0x20, false);
            restored.Message.Should().Contain("ended", "an undo for a process that is gone does nothing");
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public async Task Restart_Ends_The_Child_And_Starts_The_Same_Program_With_Its_Arguments()
    {
        var started = new List<(string Path, string Arguments)>();
        var actuator = new AutopilotActuator(start: (path, arguments) =>
        {
            started.Add((path, arguments));
            return 4242;
        });
        using var child = StartChild();
        try
        {
            var created = CreateTime(child);
            AutopilotActuator.CommandLine(child.Id).Should().Contain("-n 120 127.0.0.1");

            var step = await actuator.RestartAsync(child.Id, created, CancellationToken.None);

            step.Ok.Should().BeTrue(step.Message);
            child.WaitForExit(5000).Should().BeTrue("the leaking program was ended");
            started.Should().ContainSingle();
            started[0].Path.Should().BeEquivalentTo(Ping);
            started[0].Arguments.Should().Be("-n 120 127.0.0.1");
            step.Message.Should().Contain("4242");
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public async Task Restart_Refuses_A_Process_That_Is_Not_The_One_Seen()
    {
        using var child = StartChild();
        try
        {
            var step = await _actuator.RestartAsync(child.Id, CreateTime(child) + 1, CancellationToken.None);

            step.Ok.Should().BeFalse();
            child.HasExited.Should().BeFalse();
        }
        finally
        {
            Kill(child);
        }
    }

    [Theory]
    [InlineData("\"C:\\Program Files\\App\\app.exe\" --background --x \"a b\"", "--background --x \"a b\"")]
    [InlineData("C:\\Windows\\System32\\PING.EXE -n 120 127.0.0.1", "-n 120 127.0.0.1")]
    [InlineData("app.exe", "")]
    [InlineData("\"C:\\a b\\app.exe\"", "")]
    [InlineData("", "")]
    public void The_Arguments_Are_What_Follows_The_Program(string commandLine, string arguments) =>
        AutopilotActuator.ArgumentsOf(commandLine).Should().Be(arguments);
}
