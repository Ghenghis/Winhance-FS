using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>Why a process run ended. Anything other than <see cref="None"/> means Winhance killed it.</summary>
internal enum ProcessTermination
{
    None,
    Cancelled,
    TimedOut,
}

/// <param name="ExitCode">The process exit code, or <see cref="ProcessRunner.StoppedExitCode"/> whenever Winhance stopped
/// the run: a root that exited 0 while a child kept its output open must not read as success.</param>
/// <param name="StandardOutput">Everything the process wrote to stdout, including before a stop.</param>
/// <param name="StandardError">Everything the process wrote to stderr, including before a stop.</param>
/// <param name="Termination">Why Winhance stopped the run, or <see cref="ProcessTermination.None"/>.</param>
/// <param name="Duration">Wall-clock time of the run.</param>
/// <param name="StopConfirmed">False when Winhance stopped the run but could not confirm that the process and the
/// processes it started are gone (the kill failed, or they did not exit within <see cref="ProcessRunner.KillWaitLimit"/>).</param>
internal sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    ProcessTermination Termination,
    TimeSpan Duration,
    bool StopConfirmed = true)
{
    /// <summary>Winhance tried to stop the run (time limit or cancel), whether or not the stop was confirmed.</summary>
    public bool StopRequested => Termination != ProcessTermination.None;

    /// <summary>Winhance stopped the run and confirmed that it (and what it started) is gone.</summary>
    public bool WasKilled => StopRequested && StopConfirmed;

    /// <summary>Winhance tried to stop the run but could not confirm that everything it started has stopped.</summary>
    public bool StopUnconfirmed => StopRequested && !StopConfirmed;
}

/// <summary>
/// Runs an external process (cmd, powershell, winget, ...) so it cannot hang forever:
/// a wall-clock time limit, cancellation that stops the process and everything it started,
/// both output streams drained (no pipe-buffer deadlock), and the output collected so far
/// kept when the run is stopped. The process is put in a job object at launch, so a stop
/// also ends descendants that outlived the root (it falls back to a process-tree kill when
/// Windows refuses the job). A run that ends by itself is not affected: programs it started
/// on purpose keep running.
/// </summary>
internal static class ProcessRunner
{
    /// <summary>Exit code reported for every run Winhance stopped (time limit or cancel); never 0.</summary>
    internal const int StoppedExitCode = -1;

    // After a stop, how long to wait for the process to be reaped, its pipes to close and its job to empty.
    // A grandchild that escaped could hold the pipes open; do not wait on it forever.
    internal static readonly TimeSpan KillWaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs <paramref name="startInfo"/> to completion.
    /// </summary>
    /// <param name="timeout">Wall-clock limit. <see cref="Timeout.InfiniteTimeSpan"/> or a non-positive value disables it.</param>
    /// <param name="cancellationToken">Stops the run when cancelled. The result then reports
    /// <see cref="ProcessTermination.Cancelled"/>; callers decide whether to throw.</param>
    public static Task<ProcessRunResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        ILogService? logService = null) =>
        RunAsync(startInfo, timeout, TimeProvider.System, cancellationToken, onOutputLine, onErrorLine, logService);

    /// <summary>
    /// Runs <paramref name="startInfo"/> to completion, with the time limit on <paramref name="clock"/> (tests use a
    /// clock they advance themselves).
    /// </summary>
    public static async Task<ProcessRunResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        TimeProvider clock,
        CancellationToken cancellationToken = default,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        ILogService? logService = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(startInfo);
        cancellationToken.ThrowIfCancellationRequested();

        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var hasTimeout = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;

        using var timeoutCts = hasTimeout ? new CancellationTokenSource(timeout, clock) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var process = new Process { StartInfo = startInfo };

        process.OutputDataReceived += (_, e) => Collect(e.Data, stdout, onOutputLine, logService);
        process.ErrorDataReceived += (_, e) => Collect(e.Data, stderr, onErrorLine, logService);

        var stopwatch = Stopwatch.StartNew();
        process.Start();

        // Right after start, so the programs it launches from now on are in the job too.
        using var job = ProcessJob.TryAssign(process, logService);
        logService?.Log(
            LogLevel.Debug,
            $"[process] Started {SafeName(process)} (PID {SafeId(process)}){(job == null ? ", no job object" : string.Empty)}");

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var killed = false;
        var stopConfirmed = true;
        try
        {
            // Also waits for both redirected streams to reach EOF.
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            stopConfirmed = await StopAsync(process, job, logService);
        }

        stopwatch.Stop();

        var termination = ProcessTermination.None;
        if (killed)
        {
            // Caller cancellation wins: a user who pressed cancel should hear "cancelled".
            termination = cancellationToken.IsCancellationRequested
                ? ProcessTermination.Cancelled
                : ProcessTermination.TimedOut;
        }

        int exitCode;
        try
        {
            // A stopped run never reports the root's own code: it may have exited 0 while a child still ran.
            exitCode = !killed && process.HasExited ? process.ExitCode : StoppedExitCode;
        }
        catch (InvalidOperationException)
        {
            exitCode = StoppedExitCode;
        }

        string output;
        string error;
        lock (stdout)
        {
            output = stdout.ToString();
        }

        lock (stderr)
        {
            error = stderr.ToString();
        }

        return new ProcessRunResult(exitCode, output, error, termination, stopwatch.Elapsed, stopConfirmed);
    }

    /// <summary>One-line, human-readable reason for a killed run, or null when the process exited by itself.
    /// When Winhance could not confirm the stop, that is said after the reason.</summary>
    public static string? DescribeTermination(ProcessRunResult result, string processName, TimeSpan timeout)
    {
        if (!result.StopRequested)
        {
            return null;
        }

        var why = result.Termination == ProcessTermination.TimedOut
            ? $"{processName} exceeded its {FormatDuration(timeout)} time limit"
            : "The operation was cancelled";
        return result.StopConfirmed
            ? $"{why}; Winhance stopped {processName}."
            : $"{why}; Winhance tried to stop {processName}, but {UnconfirmedNote(processName)}";
    }

    internal static string UnconfirmedNote(string processName) =>
        $"could not confirm that {processName} and the programs it started have stopped.";

    /// <summary>
    /// Stops a run: ends its job (every process in it, even after the root exited) or, without a job, kills the
    /// process tree; then waits, bounded by <see cref="KillWaitLimit"/>, for the root to exit, its output to close
    /// and the job to empty. Returns true only when an assigned job is verified empty. Without a job the tree kill is
    /// still attempted, but nothing can show that every program the run started has exited (a root that had already
    /// exited leaves them out of reach, and the root's exit says nothing about them), so that stop is not confirmed.
    /// </summary>
    internal static async Task<bool> StopAsync(Process process, ProcessJob? job, ILogService? logService)
    {
        var name = SafeName(process);
        var stopIssued = false;
        var rootAlreadyExited = false;
        if (job != null)
        {
            stopIssued = job.Terminate(StoppedExitCode, out var error);
            if (!stopIssued)
            {
                logService?.LogWarning($"Could not end the job object of {name} (Windows error {error}); killing the process tree instead");
            }
        }

        if (!stopIssued)
        {
            var kill = KillTree(process, logService);
            stopIssued = kill == TreeKill.Killed;
            rootAlreadyExited = kill == TreeKill.RootAlreadyExited;
        }

        var waited = Stopwatch.StartNew();
        try
        {
            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWaitLimit);
        }
        catch (TimeoutException)
        {
            logService?.LogWarning($"{name} (PID {SafeId(process)}) or a program it started did not exit within {KillWaitLimit.TotalSeconds:0}s of being stopped");
            return false;
        }
        catch (InvalidOperationException ex)
        {
            logService?.LogWarning($"Could not wait for {name} to stop: {ex.Message}");
            return false;
        }

        if (job == null)
        {
            if (rootAlreadyExited)
            {
                logService?.LogWarning($"{name} had already exited and is not in a job object, so the programs it started could not be reached; the stop is not confirmed");
            }
            else if (stopIssued)
            {
                logService?.LogWarning($"{name} was stopped, but it is not in a job object, so Winhance cannot check that the programs it started have exited; the stop is not confirmed");
            }

            return false;
        }

        // With a job, an empty job confirms the stop even when the root had already exited and the job could not be ended.
        if (!stopIssued && !rootAlreadyExited)
        {
            return false;
        }

        while (true)
        {
            var active = job.ActiveProcessCount();
            if (active == 0)
            {
                return true;
            }

            if (active == null || waited.Elapsed >= KillWaitLimit)
            {
                logService?.LogWarning(active == null
                    ? $"Could not read the job object of {name} after stopping it"
                    : $"{active} process(es) started by {name} were still running {KillWaitLimit.TotalSeconds:0}s after stopping it");
                return false;
            }

            await Task.Delay(50);
        }
    }

    // Used adjectivally ("its 120 minute time limit"), so always singular.
    internal static string FormatDuration(TimeSpan duration)
    {
        return duration >= TimeSpan.FromMinutes(1) && duration.Seconds == 0
            ? $"{(int)duration.TotalMinutes} minute"
            : $"{Math.Max(1, (int)Math.Round(duration.TotalSeconds))} second";
    }

    private static void Collect(string? line, StringBuilder builder, Action<string>? callback, ILogService? logService)
    {
        if (line == null)
        {
            return;
        }

        lock (builder)
        {
            builder.AppendLine(line);
        }

        if (callback == null)
        {
            return;
        }

        // An exception escaping a DataReceived handler would take the whole app down.
        try
        {
            callback(line);
        }
        catch (Exception ex)
        {
            logService?.LogWarning($"Process output handler failed (ignored): {ex.Message}");
        }
    }

    private enum TreeKill
    {
        Killed,
        RootAlreadyExited,
        Failed,
    }

    // Killed when the kill of a running tree was issued; RootAlreadyExited when there was no running root to start
    // from (its descendants, if any, cannot be found that way); Failed when the kill failed.
    private static TreeKill KillTree(Process process, ILogService? logService)
    {
        try
        {
            if (process.HasExited)
            {
                return TreeKill.RootAlreadyExited;
            }

            process.Kill(entireProcessTree: true);
            return TreeKill.Killed;
        }
        catch (Exception ex)
        {
            // Access denied, or not a started process: the result reports the stop as unconfirmed.
            logService?.LogWarning($"Could not kill process tree of {SafeName(process)}: {ex.Message}");
            return TreeKill.Failed;
        }
    }

    private static string SafeName(Process process)
    {
        var fileName = process.StartInfo.FileName;
        return string.IsNullOrEmpty(fileName) ? "process" : Path.GetFileName(fileName);
    }

    private static string SafeId(Process process)
    {
        try
        {
            return process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (InvalidOperationException)
        {
            return "?";
        }
    }
}
