using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.SoftwareApps.Services;

namespace Winhance.Tests.Common;

// External process runs (cmd, powershell, winget) must not hang forever: each has a wall-clock limit, cancellation
// kills the whole process tree, and the outcome is logged. The "never exits" process here is ping.exe sleeping on the
// loopback address (about a minute); every test checks that the ping it started is gone afterwards, which only
// happens when the tree, not just the parent shell, is killed. Nothing is installed or changed on the machine.
public class ProcessTimeoutTests
{
    private const string SlowCommand = "ping -n 60 127.0.0.1";

    // A killed run must come back promptly; well under the minute the ping would take.
    private static readonly TimeSpan PromptReturn = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task ProcessRunner_ProcessThatOutlivesTimeout_IsKilledWithTreeAndReportedAsTimedOut()
    {
        var log = new RecordingLogService();
        using var pings = new PingWatch();

        var result = await ProcessRunner.RunAsync(CmdStartInfo(SlowCommand), TimeSpan.FromSeconds(1), logService: log);

        result.Termination.Should().Be(ProcessTermination.TimedOut);
        result.WasKilled.Should().BeTrue();
        result.Duration.Should().BeLessThan(PromptReturn);
        result.StandardOutput.Should().Contain("127.0.0.1", "output collected before the kill is kept");
        ProcessRunner.DescribeTermination(result, "Test", TimeSpan.FromSeconds(1)).Should().Contain("time limit");
        pings.AssertAllStartedHaveExited();
    }

    [Fact]
    public async Task ProcessRunner_Cancellation_KillsTreeAndReportsCancelled()
    {
        using var pings = new PingWatch();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var result = await ProcessRunner.RunAsync(CmdStartInfo(SlowCommand), Timeout.InfiniteTimeSpan, cts.Token);

        result.Termination.Should().Be(ProcessTermination.Cancelled);
        result.Duration.Should().BeLessThan(PromptReturn);
        pings.AssertAllStartedHaveExited();
    }

    [Fact]
    public async Task ProcessRunner_ProcessThatExits_ReturnsExitCodeAndBothStreams()
    {
        var result = await ProcessRunner.RunAsync(
            CmdStartInfo("echo out-line & echo err-line 1>&2 & exit 3"), TimeSpan.FromMinutes(1));

        result.Termination.Should().Be(ProcessTermination.None);
        result.ExitCode.Should().Be(3);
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
        using var pings = new PingWatch();
        var stopwatch = Stopwatch.StartNew();

        var (success, _, error) = await service.ExecuteCommandAsync(SlowCommand, timeout: TimeSpan.FromSeconds(1));

        stopwatch.Elapsed.Should().BeLessThan(PromptReturn);
        success.Should().BeFalse();
        error.Should().Contain("time limit");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("time limit"));
        pings.AssertAllStartedHaveExited();
    }

    [Fact]
    public async Task CommandService_Cancellation_KillsCommandAndThrows()
    {
        var service = new CommandService(new RecordingLogService());
        using var pings = new PingWatch();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var act = () => service.ExecuteCommandAsync(SlowCommand, cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        pings.AssertAllStartedHaveExited();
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
        using var pings = new PingWatch();
        var stopwatch = Stopwatch.StartNew();

        var act = () => service.ExecuteScriptAsync($"& {SlowCommand}", timeout: TimeSpan.FromSeconds(3));

        (await act.Should().ThrowAsync<TimeoutException>()).Which.Message.Should().Contain("time limit");
        stopwatch.Elapsed.Should().BeLessThan(PromptReturn);
        log.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("time limit"));
        pings.AssertAllStartedHaveExited();
    }

    [Fact]
    public async Task PowerShell_CancellingScriptFromContent_KillsWholeTreeAndThrows()
    {
        // This path used Process.Kill() without the tree: the ping child outlived the cancelled script.
        var service = new PowerShellExecutionService(new RecordingLogService());
        using var pings = new PingWatch();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));

        var act = () => service.ExecuteScriptFromContentAsync($"& {SlowCommand}", cancellationToken: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        pings.AssertAllStartedHaveExited();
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
        using var pings = new PingWatch();
        var stopwatch = Stopwatch.StartNew();

        // Any executable exercises the same runner; cmd + ping stands in for a stuck winget.
        var result = await service.ExecuteProcessAsync(
            "cmd.exe", $"/c {SlowCommand}", "Test package", CancellationToken.None, timeout: TimeSpan.FromSeconds(1));

        stopwatch.Elapsed.Should().BeLessThan(PromptReturn);
        result.ExitCode.Should().NotBe(0);
        result.TerminationNote.Should().Contain("time limit");
        log.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.StartsWith("[winget]") && e.Message.Contains("time limit"));
        pings.AssertAllStartedHaveExited();
    }

    [Fact]
    public async Task WinGet_Cancellation_KillsTreeAndThrows()
    {
        var service = CreateWinGetService(new RecordingLogService());
        using var pings = new PingWatch();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        var act = () => service.ExecuteProcessAsync(
            "cmd.exe", $"/c {SlowCommand}", "Test package", cts.Token, timeout: WinGetService.InstallTimeout);

        await act.Should().ThrowAsync<OperationCanceledException>();
        pings.AssertAllStartedHaveExited();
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

    private static WinGetService CreateWinGetService(ILogService log) => new(
        Mock.Of<ITaskProgressService>(),
        Mock.Of<IPowerShellExecutionService>(),
        log,
        Mock.Of<ILocalizationService>());

    private static ProcessStartInfo CmdStartInfo(string command) => new()
    {
        FileName = "cmd.exe",
        Arguments = $"/c {command}",
        CreateNoWindow = true,
    };

    // Records the ping.exe processes that exist when created; AssertAllStartedHaveExited checks that every ping started
    // since then is gone (and kills any survivor so a failing test cannot leave one behind).
    private sealed class PingWatch : IDisposable
    {
        private readonly HashSet<int> _before = Snapshot();
        private bool _cleaned;

        public void AssertAllStartedHaveExited()
        {
            var deadline = DateTime.UtcNow.AddSeconds(5);
            List<int> survivors;
            do
            {
                survivors = Snapshot().Where(id => !_before.Contains(id)).ToList();
                if (survivors.Count == 0)
                {
                    return;
                }

                Thread.Sleep(200);
            }
            while (DateTime.UtcNow < deadline);

            Cleanup();
            survivors.Should().BeEmpty("the child ping must die with its parent when the run is stopped");
        }

        public void Dispose() => Cleanup();

        private void Cleanup()
        {
            if (_cleaned)
            {
                return;
            }

            _cleaned = true;
            foreach (var process in Process.GetProcessesByName("PING"))
            {
                using (process)
                {
                    if (_before.Contains(process.Id))
                    {
                        continue;
                    }

                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                        // Already gone.
                    }
                }
            }
        }

        private static HashSet<int> Snapshot()
        {
            var ids = new HashSet<int>();
            foreach (var process in Process.GetProcessesByName("PING"))
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            ids.Add(process.Id);
                        }
                    }
                    catch (Exception)
                    {
                        // Exited or inaccessible while enumerating; not ours to track.
                    }
                }
            }

            return ids;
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
