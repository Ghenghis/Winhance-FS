using System;
using System.Diagnostics;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>Why a process run ended. Anything other than <see cref="None"/> means Winhance killed it.</summary>
internal enum ProcessTermination
{
    None,
    Cancelled,
    TimedOut,
}

internal sealed record ProcessRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    ProcessTermination Termination,
    TimeSpan Duration)
{
    public bool WasKilled => Termination != ProcessTermination.None;
}

/// <summary>
/// Runs an external process (cmd, powershell, winget, ...) so it cannot hang forever:
/// a wall-clock time limit, cancellation that kills the whole process tree, both output
/// streams drained (no pipe-buffer deadlock), and the output collected so far kept when
/// the run is stopped.
/// </summary>
internal static class ProcessRunner
{
    // After a kill, how long to wait for the process to be reaped and its pipes to close.
    // A grandchild that escaped the tree kill could hold the pipes open; do not wait on it forever.
    internal static readonly TimeSpan KillWaitLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Runs <paramref name="startInfo"/> to completion.
    /// </summary>
    /// <param name="timeout">Wall-clock limit. <see cref="Timeout.InfiniteTimeSpan"/> or a non-positive value disables it.</param>
    /// <param name="cancellationToken">Kills the process tree when cancelled. The result then reports
    /// <see cref="ProcessTermination.Cancelled"/>; callers decide whether to throw.</param>
    public static async Task<ProcessRunResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        Action<string>? onOutputLine = null,
        Action<string>? onErrorLine = null,
        ILogService? logService = null)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        cancellationToken.ThrowIfCancellationRequested();

        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var hasTimeout = timeout > TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan;

        using var timeoutCts = hasTimeout ? new CancellationTokenSource(timeout) : new CancellationTokenSource();
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        using var process = new Process { StartInfo = startInfo };

        process.OutputDataReceived += (_, e) => Collect(e.Data, stdout, onOutputLine, logService);
        process.ErrorDataReceived += (_, e) => Collect(e.Data, stderr, onErrorLine, logService);

        var stopwatch = Stopwatch.StartNew();
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        var killed = false;
        try
        {
            // Also waits for both redirected streams to reach EOF.
            await process.WaitForExitAsync(linkedCts.Token);
        }
        catch (OperationCanceledException)
        {
            killed = true;
            KillTree(process, logService);
            try
            {
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(KillWaitLimit);
            }
            catch (TimeoutException)
            {
                logService?.LogWarning($"{startInfo.FileName} (PID {SafeId(process)}) did not exit within {KillWaitLimit.TotalSeconds:0}s of being killed");
            }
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
            exitCode = process.HasExited ? process.ExitCode : -1;
        }
        catch (InvalidOperationException)
        {
            exitCode = -1;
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

        return new ProcessRunResult(exitCode, output, error, termination, stopwatch.Elapsed);
    }

    /// <summary>One-line, human-readable reason for a killed run, or null when the process exited by itself.</summary>
    public static string? DescribeTermination(ProcessRunResult result, string processName, TimeSpan timeout)
    {
        return result.Termination switch
        {
            ProcessTermination.TimedOut =>
                $"{processName} was stopped by Winhance after exceeding its {FormatDuration(timeout)} time limit.",
            ProcessTermination.Cancelled =>
                $"{processName} was stopped because the operation was cancelled.",
            _ => null,
        };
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

    private static void KillTree(Process process, ILogService? logService)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            // Already exited, or access denied: log and let the bounded wait decide.
            logService?.LogWarning($"Could not kill process tree of {process.StartInfo.FileName}: {ex.Message}");
        }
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
