using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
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

    private readonly AutopilotActuator _actuator = new(start: (_, _, _) => throw new InvalidOperationException("not expected to start anything"));

    /// <summary>A hidden child process that waits two minutes (PING to this PC).</summary>
    internal static Process StartChild(string? folder = null)
    {
        var info = new ProcessStartInfo(Ping, "-n 120 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true };
        if (folder != null)
        {
            info.WorkingDirectory = folder;
        }

        var child = Process.Start(info)!;
        try
        {
            // A child takes its parent's priority class; CI runs the tests at Below normal, so start from Normal here.
            child.PriorityClass = ProcessPriorityClass.Normal;
            return child;
        }
        catch
        {
            Kill(child);
            child.Dispose();
            throw;
        }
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
    public async Task Restart_Ends_The_Child_And_Starts_The_Same_Program_With_Its_Arguments_In_Its_Folder()
    {
        var started = new List<(string Path, string Arguments, string Folder)>();
        var actuator = new AutopilotActuator(start: (path, arguments, folder) =>
        {
            started.Add((path, arguments, folder));
            return 4242;
        });
        var folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "wfs-autopilot-cwd-" + Guid.NewGuid().ToString("N"))).FullName;
        using var child = StartChild(folder);
        try
        {
            var created = CreateTime(child);
            AutopilotActuator.CommandLine(child.Id).Should().Contain("-n 120 127.0.0.1");

            var step = await actuator.RestartAsync(child.Id, created, CancellationToken.None);

            step.Ok.Should().BeTrue(step.Message);
            child.WaitForExit(30_000).Should().BeTrue("the leaking program was ended");
            started.Should().ContainSingle();
            started[0].Path.Should().BeEquivalentTo(Ping);
            started[0].Arguments.Should().Be("-n 120 127.0.0.1");
            Path.TrimEndingDirectorySeparator(started[0].Folder).Should().BeEquivalentTo(folder, "it comes back in the folder it ran in, not the program's own");
            step.Message.Should().Contain("4242");
        }
        finally
        {
            Kill(child);
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task Restart_Refuses_Before_Ending_When_The_Command_Line_Cannot_Be_Read()
    {
        var actuator = new AutopilotActuator(start: (_, _, _) => throw new InvalidOperationException("never started"), commandLine: _ => null);
        using var child = StartChild();
        try
        {
            var step = await actuator.RestartAsync(child.Id, CreateTime(child), CancellationToken.None);

            step.Ok.Should().BeFalse();
            step.Message.Should().Contain("command line");
            child.HasExited.Should().BeFalse("it would come back without its arguments");
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public async Task Restart_Does_Not_End_The_Program_When_Winhance_Is_Stopping()
    {
        using var child = StartChild();
        using var stopping = new CancellationTokenSource();
        stopping.Cancel();
        try
        {
            var step = await _actuator.RestartAsync(child.Id, CreateTime(child), stopping.Token);

            step.Ok.Should().BeFalse();
            child.HasExited.Should().BeFalse("a program ended now would not be started again");
        }
        finally
        {
            Kill(child);
        }
    }

    [Fact]
    public void A_Visible_Owned_Dialog_Blocks_A_Restart_And_A_Hidden_Window_Does_Not()
    {
        // Off screen, not activated: a hidden owner and a visible dialog it owns (as a program in the background
        // showing only a dialog).
        var owner = CreateWindowEx(0x08000080 /* NOACTIVATE | TOOLWINDOW */, "STATIC", "owner", 0x80000000 /* POPUP */, -20000, -20000, 20, 20, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        var dialog = CreateWindowEx(0x08000000 /* NOACTIVATE */, "STATIC", "Save changes?", 0x90000000 /* POPUP | VISIBLE */, -20000, -20000, 20, 20, owner, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        try
        {
            owner.Should().NotBe(IntPtr.Zero);
            dialog.Should().NotBe(IntPtr.Zero);

            MemoryNative.IsAppWindow(dialog).Should().BeFalse("an owned window is not in the app switcher");
            AutopilotActuator.BlocksRestart(dialog).Should().BeTrue("it may hold unsaved work");
            AutopilotActuator.BlocksRestart(owner).Should().BeFalse("a hidden window does not");
        }
        finally
        {
            DestroyWindow(dialog);
            DestroyWindow(owner);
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr window);
}
