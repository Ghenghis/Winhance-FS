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

        var run = ProcessRunner.RunAsync(CmdStartInfo(SlowCommand), TimeSpan.FromSeconds(3), logService: log);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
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

        var run = ProcessRunner.RunAsync(CmdStartInfo($"start /b {SlowCommand} & exit 0"), TimeSpan.FromSeconds(3), logService: log);
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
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
        var service = new CommandService(log);
        using var pings = new OwnedPings();
        var stopwatch = Stopwatch.StartNew();

        var run = service.ExecuteCommandAsync(SlowCommand, timeout: TimeSpan.FromSeconds(3));
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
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
        var service = new PowerShellExecutionService(log);
        using var pings = new OwnedPings();
        var stopwatch = Stopwatch.StartNew();

        var run = service.ExecuteScriptAsync($"& {SlowCommand}", timeout: TimeSpan.FromSeconds(5));
        var ping = await pings.WaitForStartAsync(log, "powershell.exe", run);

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
        var service = CreateWinGetService(log);
        using var pings = new OwnedPings();
        var stopwatch = Stopwatch.StartNew();

        // Any executable exercises the same runner; cmd + ping stands in for a stuck winget.
        var run = service.ExecuteProcessAsync(
            "cmd.exe", $"/c {SlowCommand}", "Test package", CancellationToken.None, timeout: TimeSpan.FromSeconds(3));
        var ping = await pings.WaitForStartAsync(log, "cmd.exe", run);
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
        var service = CreateWinGetService(log, winget, powerShell.Object);
        using var pings = new OwnedPings();

        var installWinGet = service.InstallWinGetAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, installWinGet);
        (await installWinGet).Should().BeFalse("WinGet's state is unknown, not missing");
        pings.AssertExited(ping);

        var installPackage = service.InstallPackageAsync("Some.App");
        ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, installPackage);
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
        var service = CreateWinGetService(log, winget);
        using var pings = new OwnedPings();

        var init = service.InitializeWinGetSourcesAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, init);

        (await init).Should().BeFalse("initialization did not complete");
        pings.AssertExited(ping);
        winget.Calls.Should().Equal("source list");
    }

    [Fact]
    public async Task WinGet_SourceResetThatTimesOut_ReportsInitializationIncomplete()
    {
        using var winget = new StandInWinGet(sourceList: StandInWinGet.Fail, sourceReset: StandInWinGet.Hang);
        var log = new RecordingLogService();
        var service = CreateWinGetService(log, winget);
        using var pings = new OwnedPings();

        var init = service.InitializeWinGetSourcesAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, init);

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
        var service = CreateWinGetService(log, winget, powerShell.Object);
        using var pings = new OwnedPings();

        var update = service.EnsureWinGetUpToDateAsync();
        var ping = await pings.WaitForStartAsync(log, StandInWinGet.FileName, update);

        (await update).Should().BeFalse("nothing confirmed that the stopped update completed");
        pings.AssertExited(ping);
        powerShell.Invocations.Should().BeEmpty("a stopped update is not 'repaired' by reinstalling");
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
        ILogService log, StandInWinGet? winget = null, IPowerShellExecutionService? powerShell = null)
    {
        // With a stand-in, every winget run goes to it with a three-second limit.
        return new WinGetService(
            Mock.Of<ITaskProgressService>(),
            powerShell ?? Mock.Of<IPowerShellExecutionService>(),
            log,
            Mock.Of<ILocalizationService>())
        {
            WinGetCommand = winget?.Path ?? "winget",
            QueryLimit = winget == null ? WinGetService.QueryTimeout : TimeSpan.FromSeconds(3),
            InstallLimit = winget == null ? WinGetService.InstallTimeout : TimeSpan.FromSeconds(3),
        };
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
            var waited = Stopwatch.StartNew();
            while (waited.Elapsed < TimeSpan.FromSeconds(15))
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

                        var ping = TryOpen(id);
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
            if (ping.WaitForExit(5000))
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

        private static Process? TryOpen(int id)
        {
            try
            {
                var process = Process.GetProcessById(id);
                if (process.ProcessName.Equals("PING", StringComparison.OrdinalIgnoreCase) && !process.HasExited)
                {
                    return process;
                }

                process.Dispose();
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Exited between the snapshot and the open.
            }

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
