using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;

namespace Winhance.Infrastructure.Features.Common.Services;

public class PowerShellExecutionService(ILogService logService) : IPowerShellExecutionService
{
    private const string PowerShellPath = @"C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe";

    // Hidden PowerShell runs include long jobs (bloat removal, WIM export, ISO build, direct-download installers),
    // so the default limit is generous: it only stops a run that is genuinely stuck. Callers can pass a tighter one.
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromHours(2);

    /// <summary>Gets the clock the time limit runs on (tests set one they advance themselves).</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    // Runs powershell.exe hidden. Cancellation stops it and everything it started and throws OperationCanceledException;
    // exceeding the time limit kills it and throws TimeoutException; a non-zero exit with stderr throws
    // InvalidOperationException. Output collected before a kill is kept in the log and the exception.
    private async Task<string> RunPowerShellAsync(
        string arguments,
        string failureHeader,
        Action<string>? onOutputLine,
        Action<string>? onErrorLine,
        TimeSpan? timeout,
        CancellationToken cancellationToken)
    {
        var limit = timeout ?? DefaultTimeout;
        var startInfo = new ProcessStartInfo
        {
            FileName = PowerShellPath,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        var outputBuilder = new StringBuilder();
        var errorBuilder = new StringBuilder();

        var result = await ProcessRunner.RunAsync(
            startInfo,
            limit,
            Clock,
            cancellationToken,
            onOutputLine: line => Append(outputBuilder, line, onOutputLine),
            onErrorLine: line => Append(errorBuilder, line, onErrorLine),
            logService: logService);

        string output;
        string error;
        lock (outputBuilder)
        {
            output = outputBuilder.ToString().TrimEnd();
        }

        lock (errorBuilder)
        {
            error = errorBuilder.ToString().TrimEnd();
        }

        if (result.Termination == ProcessTermination.Cancelled)
        {
            if (result.StopUnconfirmed)
            {
                logService.Log(LogLevel.Warning, $"PowerShell run cancelled after {result.Duration.TotalSeconds:0}s - {ProcessRunner.UnconfirmedNote("PowerShell")}");
            }
            else
            {
                logService.Log(LogLevel.Info, $"PowerShell run cancelled after {result.Duration.TotalSeconds:0}s - PowerShell and the programs it started were stopped");
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        if (result.Termination == ProcessTermination.TimedOut)
        {
            var timeoutDetails = $"{failureHeader}\n" +
                                 $"{ProcessRunner.DescribeTermination(result, "PowerShell", limit)}\n" +
                                 $"Error Output: {error}\n" +
                                 $"Standard Output: {output}";

            logService.Log(LogLevel.Error, timeoutDetails);
            throw new TimeoutException(timeoutDetails);
        }

        if (result.ExitCode != 0 && !string.IsNullOrEmpty(error))
        {
            var errorDetails = $"{failureHeader}\n" +
                               $"Exit Code: {result.ExitCode}\n" +
                               $"Error Output: {error}\n" +
                               $"Standard Output: {output}";

            logService.Log(LogLevel.Error, errorDetails);
            throw new InvalidOperationException(errorDetails);
        }

        return output;
    }

    // Blank lines are dropped, as before, so callers that parse the output see the same text.
    private static void Append(StringBuilder builder, string line, Action<string>? forward)
    {
        if (string.IsNullOrEmpty(line))
        {
            return;
        }

        lock (builder)
        {
            builder.AppendLine(line);
        }

        forward?.Invoke(line);
    }

    public async Task<string> ExecuteScriptAsync(
        string script,
        IProgress<TaskProgressDetail>? progress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(script))
        {
            throw new ArgumentException("Script cannot be null or empty.", nameof(script));
        }

        return await RunPowerShellAsync(
            $"-ExecutionPolicy Bypass -Command \"{EscapeScript(script)}\"",
            "PowerShell execution failed:",
            onOutputLine: null,
            onErrorLine: null,
            timeout,
            cancellationToken);
    }

    public Task<bool> ExecuteScriptVisibleAsync(string script, string windowTitle = "Winhance PowerShell Task - Administrator")
    {
        if (string.IsNullOrEmpty(script))
        {
            throw new ArgumentException("Script cannot be null or empty.", nameof(script));
        }

        var windowSetupCommands = $"$Host.UI.RawUI.WindowTitle='{EscapeScript(windowTitle)}';$Host.UI.RawUI.BackgroundColor='Black';$Host.PrivateData.ProgressBackgroundColor='Black';$Host.PrivateData.ProgressForegroundColor='White';Clear-Host;";

        var startInfo = new ProcessStartInfo
        {
            FileName = PowerShellPath,
            Arguments = $"-ExecutionPolicy Bypass -Command \"{windowSetupCommands} & {{ {EscapeScript(script)} }}\"",
            UseShellExecute = true,
            CreateNoWindow = false,
            WindowStyle = ProcessWindowStyle.Normal,
        };

        try
        {
            var process = Process.Start(startInfo);
            return Task.FromResult(process != null);
        }
        catch (Exception ex)
        {
            logService.Log(Core.Features.Common.Enums.LogLevel.Error, $"Failed to launch visible PowerShell: {ex.Message}");
            return Task.FromResult(false);
        }
    }

    private static string EscapeScript(string script)
    {
        return script.Replace("\"", "'", StringComparison.Ordinal);
    }

    public async Task<string> ExecuteScriptFileAsync(
        string scriptPath,
        string arguments = "",
        IProgress<TaskProgressDetail>? progress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(scriptPath))
        {
            throw new ArgumentException("Script path cannot be null or empty.", nameof(scriptPath));
        }

        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"PowerShell script file not found: {scriptPath}");
        }

        return await RunPowerShellAsync(
            $"-ExecutionPolicy Bypass -File \"{scriptPath}\" {arguments}",
            $"PowerShell script execution failed:\nScript Path: {scriptPath}\nArguments: {arguments}",
            onOutputLine: null,
            onErrorLine: null,
            timeout,
            cancellationToken);
    }

    private static string? FilterPowerShellOutput(string? rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
        {
            return null;
        }

        var trimmed = rawOutput.Trim();

        if (string.IsNullOrEmpty(trimmed))
        {
            return null;
        }

        if (trimmed.Contains("â–", StringComparison.Ordinal) || trimmed.Contains("█", StringComparison.Ordinal) || trimmed.Contains("▓", StringComparison.Ordinal))
        {
            return null;
        }

        if (trimmed.Length < 10 && trimmed.Contains("%", StringComparison.Ordinal))
        {
            return null;
        }

        if (trimmed.StartsWith("WARNING:", StringComparison.Ordinal) && trimmed.Contains("culture", StringComparison.Ordinal))
        {
            return null;
        }

        return trimmed;
    }

    public async Task<string> ExecuteScriptFileWithProgressAsync(
        string scriptPath,
        string arguments = "",
        IProgress<TaskProgressDetail>? progress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(scriptPath))
        {
            throw new ArgumentException("Script path cannot be null or empty.", nameof(scriptPath));
        }

        if (!File.Exists(scriptPath))
        {
            throw new FileNotFoundException($"PowerShell script file not found: {scriptPath}");
        }

        return await RunPowerShellAsync(
            $"-ExecutionPolicy Bypass -File \"{scriptPath}\" {arguments}",
            $"PowerShell script execution failed:\nScript Path: {scriptPath}\nArguments: {arguments}",
            onOutputLine: line => ReportFiltered(progress, line, LogLevel.Info),
            onErrorLine: line => ReportFiltered(progress, line, LogLevel.Warning),
            timeout,
            cancellationToken);
    }

    private static void ReportFiltered(IProgress<TaskProgressDetail>? progress, string line, LogLevel level)
    {
        var filteredOutput = FilterPowerShellOutput(line);
        if (!string.IsNullOrEmpty(filteredOutput))
        {
            progress?.Report(new TaskProgressDetail
            {
                TerminalOutput = filteredOutput,
                IsActive = true,
                LogLevel = level,
            });
        }
    }

    public async Task<string> ExecuteScriptFromContentAsync(
        string scriptContent,
        IProgress<TaskProgressDetail>? progress = null,
        CancellationToken cancellationToken = default,
        TimeSpan? timeout = null)
    {
        if (string.IsNullOrEmpty(scriptContent))
        {
            throw new ArgumentException("Script content cannot be null or empty.", nameof(scriptContent));
        }

        var tempScriptPath = Path.Combine(Path.GetTempPath(), $"winhance_{Guid.NewGuid()}.ps1");
        await File.WriteAllTextAsync(tempScriptPath, scriptContent, cancellationToken);

        try
        {
            return await RunPowerShellAsync(
                $"-ExecutionPolicy Bypass -File \"{tempScriptPath}\"",
                "PowerShell execution failed:",
                onOutputLine: line => progress?.Report(new TaskProgressDetail
                {
                    TerminalOutput = line,
                    IsActive = true,
                    LogLevel = LogLevel.Info,
                }),
                onErrorLine: null,
                timeout,
                cancellationToken);
        }
        finally
        {
            try
            {
                if (File.Exists(tempScriptPath))
                {
                    File.Delete(tempScriptPath);
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Failed to cleanup temp script: {ex.Message}");
            }
        }
    }
}
