using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.SoftwareApps.Services;

namespace Winhance.Tests.Common;

// External process runs (cmd, powershell, winget) must not hang forever: each has a wall-clock limit, cancellation
// stops the process and everything it started, and the outcome is logged. The "never exits" process here is ping.exe
// sleeping on the loopback address (about a minute). Each test finds the ping its own run started (by the run's root
// PID, which the runner logs, and the ping's parent chain), waits for it to be running before the run is stopped, and
// checks that this same ping exits. Only those pings are ever checked or killed; nothing is installed or changed.
// Time limits run on a ManualClock that the test moves past the limit once the ping is running: on a busy machine
// starting cmd, a batch file or PowerShell can take longer than the limit, and a limit that fired before the ping
// started left nothing to check. One test keeps the real clock to show that a limit on it stops a run by itself.
public class ProcessTimeoutTests
{
    private const string SlowCommand = "ping -n 60 127.0.0.1";

    // A killed run must come back promptly; well under the minute the ping would take.
    private static readonly TimeSpan PromptReturn = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ProcessRunner_ProcessThatOutlivesTimeout_IsKilledWithTreeAndReportedAsTimedOut()
    {
        var log = new RecordingLogService();
        using var pings = new OwnedPings();
        var clock = new ManualClock();

        // The limit fires only once ping has written its first line, so there is output from before the kill to keep
        // (a ping stopped a moment after it started may not have written anything yet).
        var wrote = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = ProcessRunner.RunAsync(
            CmdStartInfo(SlowCommand),
            TimeSpan.FromSeconds(3),
            clock,
            onOutputLine: line =>
            {
                if (line.Contains("127.0.0.1", StringComparison.Ordinal))
                {
                    wrote.TrySetResult();
                }
            },
            logService: log);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        await wrote.Task.WaitAsync(TimeSpan.FromSeconds(60));
        clock.Advance(TimeSpan.FromSeconds(3));
        var result = await run;

        result.Termination.Should().Be(ProcessTermination.TimedOut);
        result.WasKilled.Should().BeTrue();
        result.ExitCode.Should().Be(ProcessRunner.StoppedExitCode);
        result.StopConfirmed.Should().BeTrue();
        result.Duration.Should().BeLessThan(PromptReturn);
        result.StandardOutput.Should().Contain("127.0.0.1", "output collected before the kill is kept");
        ProcessRunner.DescribeTermination(result, "Test", TimeSpan.FromSeconds(3)).Should().Contain("time limit").And.NotContain("could not confirm");
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task ProcessRunner_LimitOnTheRealClock_StopsTheRunByItself()
    {
        // Nothing moves this clock but time. Whether the ping had started when the limit fired depends on how busy the
        // machine is, so what is checked is the run: stopped by its limit, not before it, and its job object (with
        // everything the run started) confirmed empty.
        var limit = TimeSpan.FromSeconds(2);
        var log = new RecordingLogService();

        var result = await ProcessRunner.RunAsync(CmdStartInfo(SlowCommand), limit, logService: log);

        result.Termination.Should().Be(ProcessTermination.TimedOut);
        result.WasKilled.Should().BeTrue("the job object was ended and is empty");
        result.ExitCode.Should().Be(ProcessRunner.StoppedExitCode);
        result.Duration.Should().BeGreaterThan(limit - TimeSpan.FromMilliseconds(500), "the limit, not something else, stopped it");
        result.Duration.Should().BeLessThan(PromptReturn);
    }

    [Fact]
    public async Task ProcessRunner_Cancellation_KillsTreeAndReportsCancelled()
    {
        var log = new RecordingLogService();
        using var pings = new OwnedPings();
        using var cts = new CancellationTokenSource();

        var run = ProcessRunner.RunAsync(CmdStartInfo(SlowCommand), Timeout.InfiniteTimeSpan, cts.Token, logService: log);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        cts.Cancel();
        var result = await run;

        result.Termination.Should().Be(ProcessTermination.Cancelled);
        result.ExitCode.Should().NotBe(0);
        result.Duration.Should().BeLessThan(PromptReturn);
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task ProcessRunner_ChildThatOutlivesItsRoot_IsStoppedAndTheRunIsNotASuccess()
    {
        // cmd starts ping in the background and exits 0 at once. Ping inherits cmd's redirected output and keeps it
        // open, so the run only ends when the time limit fires, after the root has exited. That stopped run must not
        // report the root's exit code 0, and the ping must be stopped even though its parent is already gone.
        var log = new RecordingLogService();
        using var pings = new OwnedPings();
        var clock = new ManualClock();

        var run = ProcessRunner.RunAsync(CmdStartInfo($"start /b {SlowCommand} & exit 0"), TimeSpan.FromSeconds(3), clock, logService: log);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        clock.Advance(TimeSpan.FromSeconds(3));
        var result = await run;

        result.Termination.Should().Be(ProcessTermination.TimedOut);
        result.ExitCode.Should().NotBe(0, "a stopped run is never a success");
        result.StopConfirmed.Should().BeTrue();
        result.Duration.Should().BeLessThan(PromptReturn);
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task ProcessRunner_ProgramStartedOnPurpose_KeepsRunningAfterANormalExit()
    {
        // Only a timeout or cancel stops what a run started: a program launched on purpose (here a hidden ping started
        // through the shell, so it does not hold the run's output open) keeps running after the run ends normally.
        var log = new RecordingLogService();
        using var pings = new OwnedPings();

        var run = ProcessRunner.RunAsync(
            new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -NonInteractive -Command \"Start-Process ping -ArgumentList '-n','60','127.0.0.1' -WindowStyle Hidden\"",
                CreateNoWindow = true,
            },
            TimeSpan.FromMinutes(1),
            logService: log);
        var result = await run;
        var ping = await pings.WaitForStartAsync(log, "powershell.exe", run);

        result.Termination.Should().Be(ProcessTermination.None);
        result.ExitCode.Should().Be(0);
        ping.WaitForExit(1000).Should().BeFalse("the program a command started on purpose is not stopped by a normal exit");
    }

    [Fact]
    public async Task ProcessRunner_StopThatCannotBeConfirmed_IsReportedSeparately()
    {
        // Kill fails on a process object that was never started; the stop must not be reported as done.
        var log = new RecordingLogService();
        using var neverStarted = new Process { StartInfo = CmdStartInfo("exit 0") };

        (await ProcessRunner.StopAsync(neverStarted, job: null, log)).Should().BeFalse();
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("Could not kill"));

        var unconfirmed = new ProcessRunResult(
            ProcessRunner.StoppedExitCode, string.Empty, string.Empty, ProcessTermination.Cancelled, TimeSpan.FromSeconds(1), StopConfirmed: false);
        unconfirmed.StopUnconfirmed.Should().BeTrue();
        unconfirmed.StopRequested.Should().BeTrue("a stop was attempted");
        unconfirmed.WasKilled.Should().BeFalse("an unconfirmed stop is not a kill");
        ProcessRunner.DescribeTermination(unconfirmed, "PowerShell", TimeSpan.FromMinutes(1))
            .Should().Contain("cancelled", "the reason is kept").And.Contain("could not confirm").And.NotContain("Winhance stopped");
        ProcessRunner.DescribeTermination(unconfirmed with { Termination = ProcessTermination.TimedOut }, "PowerShell", TimeSpan.FromMinutes(1))
            .Should().Contain("time limit").And.Contain("could not confirm").And.NotContain("Winhance stopped");
        ProcessRunner.DescribeTermination(unconfirmed with { StopConfirmed = true }, "PowerShell", TimeSpan.FromMinutes(1))
            .Should().NotContain("could not confirm").And.Contain("Winhance stopped");
        (unconfirmed with { StopConfirmed = true }).WasKilled.Should().BeTrue();
        (unconfirmed with { Termination = ProcessTermination.None }).StopUnconfirmed.Should().BeFalse("only a stopped run can be unconfirmed");
    }

    [Fact]
    public async Task ProcessRunner_StopWithoutAJobAfterTheRootExited_IsNotConfirmed()
    {
        // Without a job object, a root that has already exited leaves nothing to kill the programs it started from:
        // Winhance cannot tell that they are gone, so the stop is not confirmed.
        var log = new RecordingLogService();
        using var exited = Process.Start(CmdStartInfo("exit 0"))!;
        exited.WaitForExit();

        (await ProcessRunner.StopAsync(exited, job: null, log)).Should().BeFalse();
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("not confirmed"));
    }

    [Fact]
    public async Task ProcessRunner_TreeKillWithoutAJob_IsNotConfirmed()
    {
        // Without a job object the root can be killed, but nothing shows that every program it started has exited.
        var log = new RecordingLogService();
        using var running = Process.Start(CmdStartInfo("ping -n 30 127.0.0.1 > nul"))!;

        (await ProcessRunner.StopAsync(running, job: null, log)).Should().BeFalse();
        running.HasExited.Should().BeTrue("the tree kill is still attempted");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("not in a job object") && e.Message.Contains("not confirmed"));
    }

    [Fact]
    public async Task ProcessRunner_ProcessThatExits_ReturnsExitCodeAndBothStreams()
    {
        var result = await ProcessRunner.RunAsync(
            CmdStartInfo("echo out-line & echo err-line 1>&2 & exit 3"), TimeSpan.FromMinutes(1));

        result.Termination.Should().Be(ProcessTermination.None);
        result.ExitCode.Should().Be(3);
        result.StopConfirmed.Should().BeTrue();
        result.StandardOutput.Should().Contain("out-line");
        result.StandardError.Should().Contain("err-line");
    }

    [Fact]
    public async Task ProcessRunner_ZeroTimeout_MeansNoLimitRatherThanImmediateKill()
    {
        // A CancellationTokenSource(0) is born cancelled; 0 must mean "no wall-clock limit".
        var result = await ProcessRunner.RunAsync(CmdStartInfo("ping -n 2 127.0.0.1 >nul & exit 0"), TimeSpan.Zero);

        result.Termination.Should().Be(ProcessTermination.None);
        result.ExitCode.Should().Be(0);
    }

    [Fact]
    public async Task CommandService_CommandThatNeverFinishes_IsStoppedAndReportedAsFailure()
    {
        var log = new RecordingLogService();
        var clock = new ManualClock();
        var service = new CommandService(log) { Clock = clock };
        using var pings = new OwnedPings();
        var stopwatch = Stopwatch.StartNew();

        var run = service.ExecuteCommandAsync(SlowCommand, timeout: TimeSpan.FromSeconds(3));
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        clock.Advance(TimeSpan.FromSeconds(3));
        var (success, _, error) = await run;

        stopwatch.Elapsed.Should().BeLessThan(PromptReturn);
        success.Should().BeFalse();
        error.Should().Contain("time limit");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("time limit"));
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task CommandService_Cancellation_KillsCommandAndThrows()
    {
        var log = new RecordingLogService();
        var service = new CommandService(log);
        using var pings = new OwnedPings();
        using var cts = new CancellationTokenSource();

        var run = service.ExecuteCommandAsync(SlowCommand, cancellationToken: cts.Token);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        cts.Cancel();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        pings.AssertExited(ping);
    }

    [Fact]
    public void CommandService_DefaultTimeout_IsFiniteAndGenerous()
    {
        CommandService.DefaultTimeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMinutes(5));
        CommandService.DefaultTimeout.Should().BeLessThan(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task PowerShell_ScriptExceedingTimeout_IsKilledAndThrowsTimeoutException()
    {
        var log = new RecordingLogService();
        var clock = new ManualClock();
        var service = new PowerShellExecutionService(log) { Clock = clock };
        using var pings = new OwnedPings();
        var stopwatch = Stopwatch.StartNew();

        var run = service.ExecuteScriptAsync($"& {SlowCommand}", timeout: TimeSpan.FromSeconds(5));
        var ping = await pings.WaitForStartAsync(log, "powershell.exe", run);
        clock.Advance(TimeSpan.FromSeconds(5));

        (await FluentActions.Awaiting(() => run).Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("time limit");
        stopwatch.Elapsed.Should().BeLessThan(PromptReturn);
        log.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("time limit"));
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task PowerShell_CancellingScriptFromContent_KillsWholeTreeAndThrows()
    {
        // This path used Process.Kill() without the tree: the ping child outlived the cancelled script.
        var log = new RecordingLogService();
        var service = new PowerShellExecutionService(log);
        using var pings = new OwnedPings();
        using var cts = new CancellationTokenSource();

        var run = service.ExecuteScriptFromContentAsync($"& {SlowCommand}", cancellationToken: cts.Token);
        var ping = await pings.WaitForStartAsync(log, "powershell.exe", run);
        cts.Cancel();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        log.Entries.Should().Contain(e => e.Message.StartsWith("PowerShell run cancelled") && e.Message.Contains("were stopped"));
        pings.AssertExited(ping);
    }

    [Fact]
    public void PowerShell_DefaultTimeout_LeavesRoomForLongJobs()
    {
        PowerShellExecutionService.DefaultTimeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(1));
    }

    [Fact]
    public async Task WinGet_RunThatExceedsTimeLimit_IsKilledAndReportsWhy()
    {
        var log = new RecordingLogService();
        var clock = new ManualClock();
        var service = CreateWinGetService(log, clock: clock);
        using var pings = new OwnedPings();
        var stopwatch = Stopwatch.StartNew();

        // Any executable exercises the same runner; cmd + ping stands in for a stuck winget.
        var run = service.ExecuteProcessAsync(
            "cmd.exe", $"/c {SlowCommand}", "Test package", CancellationToken.None, timeout: TimeSpan.FromSeconds(3));
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        clock.Advance(TimeSpan.FromSeconds(3));
        var result = await run;

        stopwatch.Elapsed.Should().BeLessThan(PromptReturn);
        result.ExitCode.Should().NotBe(0);
        result.TerminationNote.Should().Contain("time limit");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.StartsWith("[winget]") && e.Message.Contains("time limit"));
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task WinGet_Cancellation_KillsTreeAndThrows()
    {
        var log = new RecordingLogService();
        var service = CreateWinGetService(log);
        using var pings = new OwnedPings();
        using var cts = new CancellationTokenSource();

        var run = service.ExecuteProcessAsync(
            "cmd.exe", $"/c {SlowCommand}", "Test package", cts.Token, timeout: WinGetService.InstallTimeout);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
        cts.Cancel();

        await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        pings.AssertExited(ping);
    }

    [Fact]
    public async Task WinGet_RunThatExits_LogsExitCodeWithSourceTag()
    {
        var log = new RecordingLogService();
        var service = CreateWinGetService(log);

        var result = await service.ExecuteProcessAsync(
            "cmd.exe", "/c exit 5 & rem --source msstore", "Test package", CancellationToken.None, timeout: TimeSpan.FromMinutes(1));

        result.ExitCode.Should().Be(5);
        result.TerminationNote.Should().BeNull();
        log.Entries.Should().Contain(e => e.Message.StartsWith("[winget:msstore]") && e.Message.Contains("exit code 5"));
    }

    [Fact]
    public async Task WinGet_VersionProbeThatTimesOut_IsNotTreatedAsMissing()
    {
        using var winget = new StandInWinGet(version: StandInWinGet.Hang);
        var log = new RecordingLogService();
        var powerShell = new Mock<IPowerShellExecutionService>();
        var clock = new ManualClock();
        var service = CreateWinGetService(log, winget, powerShell.Object, clock: clock);
        using var pings = new OwnedPings();

        var installWinGet = service.InstallWinGetAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, installWinGet);
        clock.Advance(StandInWinGet.Limit);
        (await installWinGet).Should().BeFalse("WinGet's state is unknown, not missing");
        pings.AssertExited(ping);

        var installPackage = service.InstallPackageAsync("Some.App");
        ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, installPackage);
        clock.Advance(StandInWinGet.Limit);
        (await installPackage).Should().BeFalse();
        pings.AssertExited(ping);

        powerShell.Invocations.Should().BeEmpty("the WinGet installer must only start when WinGet is confirmed missing");
        winget.Calls.Should().OnlyContain(c => c == "--version", "nothing but the probe may run while WinGet does not answer");
    }

    [Fact]
    public async Task WinGet_SourceListThatTimesOut_DoesNotResetSources()
    {
        using var winget = new StandInWinGet(sourceList: StandInWinGet.Hang);
        var log = new RecordingLogService();
        var clock = new ManualClock();
        var service = CreateWinGetService(log, winget, clock: clock);
        using var pings = new OwnedPings();

        var init = service.InitializeWinGetSourcesAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, init);
        clock.Advance(StandInWinGet.Limit);

        (await init).Should().BeFalse("initialization did not complete");
        pings.AssertExited(ping);
        winget.Calls.Should().Equal("source list");
    }

    [Fact]
    public async Task WinGet_SourceResetThatTimesOut_ReportsInitializationIncomplete()
    {
        using var winget = new StandInWinGet(sourceList: StandInWinGet.Fail, sourceReset: StandInWinGet.Hang);
        var log = new RecordingLogService();
        var clock = new ManualClock();
        var service = CreateWinGetService(log, winget, clock: clock);
        using var pings = new OwnedPings();

        var init = service.InitializeWinGetSourcesAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, init);
        clock.Advance(StandInWinGet.Limit);

        (await init).Should().BeFalse();
        pings.AssertExited(ping);
        winget.Calls.Should().Equal("source list", "source reset --force");
        log.Entries.Should().Contain(e => e.Message.Contains("initialization is incomplete"));
    }

    [Fact]
    public async Task WinGet_SourceFailureFixedByReset_ReportsInitialized()
    {
        using var winget = new StandInWinGet(sourceList: StandInWinGet.Fail, sourceReset: StandInWinGet.Ok);
        var service = CreateWinGetService(new RecordingLogService(), winget);

        (await service.InitializeWinGetSourcesAsync()).Should().BeTrue();
        winget.Calls.Should().Equal("source list", "source reset --force");
    }

    [Fact]
    public async Task WinGet_SelfUpdateThatTimesOut_ReportsFailure()
    {
        using var winget = new StandInWinGet(version: StandInWinGet.Ok, install: StandInWinGet.Hang);
        var log = new RecordingLogService();
        var powerShell = new Mock<IPowerShellExecutionService>();
        var clock = new ManualClock();
        var service = CreateWinGetService(log, winget, powerShell.Object, clock: clock);
        using var pings = new OwnedPings();

        var update = service.EnsureWinGetUpToDateAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, update);
        clock.Advance(StandInWinGet.Limit);

        (await update).Should().BeFalse("nothing confirmed that the stopped update completed");
        pings.AssertExited(ping);
        powerShell.Invocations.Should().BeEmpty("a stopped update is not 'repaired' by reinstalling");
    }

    [Fact]
    public async Task WinGet_VersionCheckThatTimesOut_IsLoggedAsUnknownNotAsNotInstalled()
    {
        var runner = new FakeWinGetRunner(_ => FakeWinGetRunner.TimedOut(confirmed: true));
        var log = new RecordingLogService();
        var service = CreateWinGetService(log, runner: runner);

        (await service.EnsureWinGetReadyAsync()).Should().BeFalse();

        log.Entries.Should().NotContain(e => e.Message.Contains("not installed"), "a timed-out check does not show that WinGet is missing");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("unknown"));
    }

    [Theory]
    [InlineData(2, "Missing")] // file not found
    [InlineData(3, "Missing")] // path not found
    [InlineData(5, "Unknown")] // access denied
    [InlineData(1260, "Unknown")] // blocked by policy
    public async Task WinGet_StartError_OnlyNotFoundCountsAsMissing(int windowsError, string expectedProbe)
    {
        var expected = Enum.Parse<WinGetService.WinGetProbe>(expectedProbe);
        var runner = new FakeWinGetRunner(_ => throw new System.ComponentModel.Win32Exception(windowsError));
        var powerShell = new Mock<IPowerShellExecutionService>();
        var service = CreateWinGetService(new RecordingLogService(), powerShell: powerShell.Object, runner: runner);

        (await service.ProbeWinGetAsync()).Should().Be(expected);

        if (expected == WinGetService.WinGetProbe.Unknown)
        {
            (await service.InstallWinGetAsync()).Should().BeFalse();
            powerShell.Invocations.Should().BeEmpty("WinGet that exists but could not be started is not reinstalled");
        }
    }

    [Fact]
    public async Task WinGet_SourceSetupThatDidNotComplete_IsFinishedBeforeWinGetIsReportedReady()
    {
        var sourceListExit = 1;
        var runner = new FakeWinGetRunner(args => args switch
        {
            "source list" => FakeWinGetRunner.Exit(sourceListExit),
            "source reset --force" => FakeWinGetRunner.TimedOut(confirmed: true),
            _ => FakeWinGetRunner.Exit(0),
        });
        var service = CreateWinGetService(new RecordingLogService(), runner: runner);

        // As after an install whose source set-up failed.
        (await service.InitializeWinGetSourcesAsync()).Should().BeFalse();

        // --version answers, but the set-up is still pending: it is run again, and still fails.
        (await service.InstallWinGetAsync()).Should().BeFalse("the sources are still not set up");
        runner.Calls.Count(c => c == "source list").Should().Be(2);

        sourceListExit = 0;
        (await service.InstallWinGetAsync()).Should().BeTrue();
        runner.Calls.Count(c => c == "source list").Should().Be(3);

        (await service.InstallWinGetAsync()).Should().BeTrue();
        runner.Calls.Count(c => c == "source list").Should().Be(3, "a completed set-up is not repeated");
    }

    [Fact]
    public async Task WinGet_VersionCheckWithAnErrorExit_IsUnknownNotMissing()
    {
        var runner = new FakeWinGetRunner(_ => FakeWinGetRunner.Exit(1));
        var powerShell = new Mock<IPowerShellExecutionService>();
        var service = CreateWinGetService(new RecordingLogService(), powerShell: powerShell.Object, runner: runner);

        (await service.ProbeWinGetAsync()).Should().Be(WinGetService.WinGetProbe.Unknown, "winget started, so it exists");
        (await service.InstallWinGetAsync()).Should().BeFalse();
        powerShell.Invocations.Should().BeEmpty("the WinGet installer is not started for an error exit");
    }

    [Fact]
    public async Task WinGet_ReadinessCheck_FinishesPendingSourceSetupFirst()
    {
        var sourceListExit = 1;
        var runner = new FakeWinGetRunner(args => args switch
        {
            "source list" => FakeWinGetRunner.Exit(sourceListExit),
            "source reset --force" => FakeWinGetRunner.Exit(1),
            _ => FakeWinGetRunner.Exit(0),
        });
        var service = CreateWinGetService(new RecordingLogService(), runner: runner);
        (await service.InitializeWinGetSourcesAsync()).Should().BeFalse();

        (await service.EnsureWinGetReadyAsync()).Should().BeFalse("the sources are not set up, so discovery uses WMI and the registry");

        sourceListExit = 0;
        (await service.EnsureWinGetReadyAsync()).Should().BeTrue();
        var listed = runner.Calls.Count(c => c == "source list");
        (await service.EnsureWinGetReadyAsync()).Should().BeTrue();
        runner.Calls.Count(c => c == "source list").Should().Be(listed, "a completed set-up is not repeated");
    }

    [Fact]
    public async Task WinGet_AfterAStopThatWasNotConfirmed_NoWinGetRunStartsWhileWinGetIsStillRunning()
    {
        var resetHangs = true;
        var runner = new FakeWinGetRunner(args => args switch
        {
            "source list" => FakeWinGetRunner.Exit(1),
            "source reset --force" => resetHangs ? FakeWinGetRunner.TimedOut(confirmed: false) : FakeWinGetRunner.Exit(0),
            _ => FakeWinGetRunner.Exit(0),
        });
        var stillRunning = true;
        var log = new RecordingLogService();
        var service = CreateWinGetService(log, runner: runner, anyWinGetRunning: () => stillRunning);

        (await service.InitializeWinGetSourcesAsync()).Should().BeFalse();
        var calls = runner.Calls.Count;

        (await service.InstallWinGetAsync()).Should().BeFalse("the stopped reset may still be running");
        (await service.EnsureWinGetReadyAsync()).Should().BeFalse();
        runner.Calls.Count.Should().Be(calls, "no winget run started");
        log.Entries.Should().Contain(e => e.Message.Contains("may still be running"));

        stillRunning = false;
        resetHangs = false;
        (await service.InstallWinGetAsync()).Should().BeTrue("no winget process is left, so the set-up resumes");
        runner.Calls.Count.Should().BeGreaterThan(calls);
    }

    [Fact]
    public async Task WinGet_RepairWhoseSourceResetMayStillRun_DoesNotRetryTheInstall()
    {
        // The install reports corrupted sources, WinGet is repaired (the installer script goes to a mock), and the
        // source reset after it times out without a confirmed stop: no winget install may start on top of it.
        var runner = new FakeWinGetRunner(args =>
            args.StartsWith("install --id Some.App", StringComparison.Ordinal) ? FakeWinGetRunner.Exit(-1978335230)
            : args == "source list" ? FakeWinGetRunner.Exit(1)
            : args == "source reset --force" ? FakeWinGetRunner.TimedOut(confirmed: false)
            : FakeWinGetRunner.Exit(0));
        var log = new RecordingLogService();
        var service = CreateWinGetService(log, runner: runner);

        (await service.InstallPackageAsync("Some.App")).Should().BeFalse("the repair did not complete");

        runner.Calls.Count(c => c.StartsWith("install --id Some.App", StringComparison.Ordinal)).Should().Be(1);
        runner.Calls.Should().Contain("source reset --force");
        log.Entries.Should().Contain(e => e.Message.Contains("not retried"));
    }

    [Theory]
    [InlineData("install --id Some.App --source winget --silent", "[winget:winget]")]
    [InlineData("install --id 9NBLGGH4NNS1 --source msstore", "[winget:msstore]")]
    [InlineData("install --id Some.App --source \"MSStore\"", "[winget:msstore]")]
    [InlineData("list --id Some.App --exact", "[winget]")]
    public void WinGet_LogTag_NamesTheSource(string arguments, string expected)
    {
        WinGetService.GetLogTag(arguments).Should().Be(expected);
    }

    [Fact]
    public void WinGet_InstallLimit_IsGenerousButFinite()
    {
        // Large packages on slow links take well over an hour; the limit is only a backstop for a stuck run.
        WinGetService.InstallTimeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromHours(1));
        WinGetService.InstallTimeout.Should().BeLessThanOrEqualTo(TimeSpan.FromHours(4));
        WinGetService.QueryTimeout.Should().BeLessThan(WinGetService.InstallTimeout);
    }

    private static WinGetService CreateWinGetService(
        ILogService log, StandInWinGet? winget = null, IPowerShellExecutionService? powerShell = null, FakeWinGetRunner? runner = null,
        Func<bool>? anyWinGetRunning = null, ManualClock? clock = null)
    {
        // With a stand-in, every winget run goes to it with a three-second limit; with a fake runner nothing is started.
        // With a clock, the limits run on it (they fire when the test advances it).
        return new WinGetService(
            Mock.Of<ITaskProgressService>(),
            powerShell ?? Mock.Of<IPowerShellExecutionService>(),
            log,
            Mock.Of<ILocalizationService>())
        {
            WinGetCommand = winget?.Path ?? "winget",
            QueryLimit = winget == null ? WinGetService.QueryTimeout : StandInWinGet.Limit,
            InstallLimit = winget == null ? WinGetService.InstallTimeout : StandInWinGet.Limit,
            RunProcess = runner != null ? runner.RunAsync
                : clock != null ? (startInfo, limit, ct, onOutput, onError, logService) => ProcessRunner.RunAsync(startInfo, limit, clock, ct, onOutput, onError, logService)
                : ProcessRunner.RunAsync,
            AnyWinGetRunning = anyWinGetRunning ?? (() => false),
        };
    }

    // Answers each winget run from its arguments without starting a process, and records the arguments.
    private sealed class FakeWinGetRunner(Func<string, ProcessRunResult> answer)
    {
        private readonly ConcurrentQueue<string> _calls = new();

        public IReadOnlyList<string> Calls => _calls.ToList();

        public static ProcessRunResult Exit(int code) =>
            new(code, string.Empty, string.Empty, ProcessTermination.None, TimeSpan.FromMilliseconds(10));

        public static ProcessRunResult TimedOut(bool confirmed) =>
            new(ProcessRunner.StoppedExitCode, string.Empty, string.Empty, ProcessTermination.TimedOut, TimeSpan.FromSeconds(3), confirmed);

        public Task<ProcessRunResult> RunAsync(
            ProcessStartInfo startInfo, TimeSpan limit, CancellationToken cancellationToken,
            Action<string>? onOutputLine, Action<string>? onErrorLine, ILogService? logService)
        {
            _calls.Enqueue(startInfo.Arguments);
            return Task.FromResult(answer(startInfo.Arguments));
        }
    }

    private static ProcessStartInfo CmdStartInfo(string command) => new()
    {
        FileName = "cmd.exe",
        Arguments = $"/c {command}",
        CreateNoWindow = true,
    };

    // A batch file standing in for winget.exe: each command answers at once (Ok / Fail) or hangs on a ping (Hang), and
    // every call's arguments are recorded. It lives in its own temporary folder, deleted afterwards.
    private sealed class StandInWinGet : IDisposable
    {
        public const string FileName = "winget-standin.cmd";

        /// <summary>The time limit of every winget run that goes to the stand-in.</summary>
        public static readonly TimeSpan Limit = TimeSpan.FromSeconds(3);
        public const string Ok = "echo v1.9.0\r\nexit /b 0";
        public const string Fail = "exit /b 1";
        public const string Hang = $"{SlowCommand} >nul\r\nexit /b 0";

        private readonly string _folder = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"winhance-winget-{Guid.NewGuid():N}");

        public StandInWinGet(string version = Ok, string sourceList = Ok, string sourceReset = Ok, string install = Ok)
        {
            Directory.CreateDirectory(_folder);
            Path = System.IO.Path.Combine(_folder, FileName);
            File.WriteAllText(Path, string.Join("\r\n",
                "@echo off",
                $"echo %*>>\"{CallsPath}\"",
                "if \"%~1\"==\"--version\" goto version",
                "if \"%~1 %~2\"==\"source list\" goto list",
                "if \"%~1 %~2\"==\"source reset\" goto reset",
                "if \"%~1\"==\"install\" goto install",
                "exit /b 9",
                ":version",
                version,
                ":list",
                sourceList,
                ":reset",
                sourceReset,
                ":install",
                install,
                string.Empty));
        }

        public string Path { get; }

        public IReadOnlyList<string> Calls =>
            File.Exists(CallsPath) ? File.ReadAllLines(CallsPath).Select(l => l.Trim()).ToList() : new List<string>();

        private string CallsPath => System.IO.Path.Combine(_folder, "calls.txt");

        public void Dispose()
        {
            try
            {
                Directory.Delete(_folder, recursive: true);
            }
            catch (IOException)
            {
                // A just-stopped batch may still hold the file for a moment; the folder is in %TEMP%.
            }
        }
    }

    // Finds and tracks the ping.exe processes started by this test's own runs. A run's root PID comes from the runner's
    // "[process] Started <name> (PID n)" log line; a ping belongs to the run when its parent chain (read from a process
    // snapshot, which keeps the parent ID even after the parent exited) leads to that root. Pings found are held open
    // by handle, so their IDs cannot be reused while the test checks them; survivors are killed on dispose.
    private sealed class OwnedPings : IDisposable
    {
        private static readonly Regex StartedLine = new(@"^\[process\] Started (?<name>\S+) \(PID (?<pid>\d+)\)", RegexOptions.CultureInvariant);

        private readonly List<Process> _owned = new();

        public async Task<Process> WaitForStartAsync(RecordingLogService log, string rootName, Task run)
        {
            // Generous: on a busy machine cmd, a batch file or PowerShell can take many seconds to start the ping, and
            // the run's time limit (on a ManualClock) does not fire meanwhile. Found pings return at once.
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromSeconds(60))
            {
                var roots = log.Entries
                    .Select(e => StartedLine.Match(e.Message))
                    .Where(m => m.Success && m.Groups["name"].Value.Equals(rootName, StringComparison.OrdinalIgnoreCase))
                    .Select(m => int.Parse(m.Groups["pid"].Value))
                    .ToHashSet();

                if (roots.Count > 0)
                {
                    var snapshot = ProcessSnapshot.Take();
                    foreach (var (id, entry) in snapshot)
                    {
                        if (!entry.Name.Equals("PING.EXE", StringComparison.OrdinalIgnoreCase) ||
                            _owned.Any(p => p.Id == id) ||
                            !DescendsFrom(id, roots, snapshot))
                        {
                            continue;
                        }

                        var ping = TryOpen(id, roots);
                        if (ping != null)
                        {
                            _owned.Add(ping);
                            return ping;
                        }
                    }
                }

                // A run that has finished starts nothing more; allow a moment for the snapshot to catch up.
                if (run.IsCompleted && waited.Elapsed > TimeSpan.FromSeconds(2))
                {
                    break;
                }

                await Task.Delay(50);
            }

            throw new Xunit.Sdk.XunitException($"No ping started by this test's {rootName} run was found");
        }

        public void AssertExited(Process ping)
        {
            if (ping.WaitForExit(30_000))
            {
                return;
            }

            Kill(ping);
            throw new Xunit.Sdk.XunitException($"ping (PID {ping.Id}) started by the run was still running after the run was stopped");
        }

        public void Dispose()
        {
            foreach (var ping in _owned)
            {
                Kill(ping);
                ping.Dispose();
            }
        }

        private static bool DescendsFrom(int id, HashSet<int> roots, Dictionary<int, (int ParentId, string Name)> snapshot)
        {
            var current = id;
            for (var hop = 0; hop < 8 && snapshot.TryGetValue(current, out var entry); hop++)
            {
                if (roots.Contains(entry.ParentId))
                {
                    return true;
                }

                current = entry.ParentId;
            }

            return false;
        }

        // Opens the process and keeps its handle in the Process object (SafeHandle caches it), so the exit check and the
        // kill later go through this handle, never a new open by PID. While the handle is held the PID cannot be reused,
        // so it is checked again only after opening: still ping, still running, still descended from the run's root.
        private static Process? TryOpen(int id, HashSet<int> roots)
        {
            Process? process = null;
            try
            {
                process = Process.GetProcessById(id);
                _ = process.SafeHandle;
                if (process.ProcessName.Equals("PING", StringComparison.OrdinalIgnoreCase) &&
                    !process.HasExited &&
                    DescendsFrom(id, roots, ProcessSnapshot.Take()))
                {
                    return process;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Exited (or the PID went to another process) between the snapshot and the open.
            }

            process?.Dispose();
            return null;
        }

        private static void Kill(Process ping)
        {
            try
            {
                if (!ping.HasExited)
                {
                    ping.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Already gone.
            }
        }
    }

    // Process ID -> (parent ID, executable name) for every running process (Toolhelp snapshot).
    private static class ProcessSnapshot
    {
        private const uint Th32csSnapProcess = 0x00000002;

        public static Dictionary<int, (int ParentId, string Name)> Take()
        {
            var result = new Dictionary<int, (int ParentId, string Name)>();
            var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
            if (snapshot == new IntPtr(-1))
            {
                return result;
            }

            try
            {
                var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
                for (var ok = Process32FirstW(snapshot, ref entry); ok; ok = Process32NextW(snapshot, ref entry))
                {
                    result[(int)entry.ProcessId] = ((int)entry.ParentProcessId, entry.ExeFile);
                }
            }
            finally
            {
                CloseHandle(snapshot);
            }

            return result;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct ProcessEntry32
        {
            public uint Size;
            public uint Usage;
            public uint ProcessId;
            public IntPtr DefaultHeapId;
            public uint ModuleId;
            public uint Threads;
            public uint ParentProcessId;
            public int PriorityClassBase;
            public uint Flags;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
            public string ExeFile;
        }
    }

    private sealed class RecordingLogService : ILogService
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        public event EventHandler<LogMessageEventArgs>? LogMessageGenerated;

        public string GetLogPath() => string.Empty;

        public void Log(LogLevel level, string message, Exception? exception = null)
        {
            Entries.Enqueue((level, message));
            LogMessageGenerated?.Invoke(this, new LogMessageEventArgs(level, message, exception));
        }

        public void LogError(string message, Exception? exception = null) => Log(LogLevel.Error, message, exception);

        public void LogInformation(string message) => Log(LogLevel.Info, message);

        public Task LogPerformanceAsync(string operation, TimeSpan duration, string? source = null) => Task.CompletedTask;

        public void LogSuccess(string message) => Log(LogLevel.Success, message);

        public void LogWarning(string message) => Log(LogLevel.Warning, message);

        public void StartLog()
        {
        }

        public void StopLog()
        {
        }
    }
}
