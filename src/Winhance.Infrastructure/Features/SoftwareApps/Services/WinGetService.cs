using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.Common.Models;
using Winhance.Core.Features.SoftwareApps.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.SoftwareApps.Services.WinGet.Utilities;

namespace Winhance.Infrastructure.Features.SoftwareApps.Services
{
    public class WinGetService(
        ITaskProgressService taskProgressService,
        IPowerShellExecutionService powerShellExecutionService,
        ILogService logService,
        ILocalizationService localization) : IWinGetService
    {
        // Short queries (--version, source list, list --id): a healthy winget answers in seconds.
        internal static readonly TimeSpan QueryTimeout = TimeSpan.FromMinutes(5);

        // Installs, uninstalls and the winget self-update download and run installers; a large package on a slow link
        // legitimately takes well over an hour. Two hours only stops a run that is stuck; the user can cancel sooner.
        internal static readonly TimeSpan InstallTimeout = TimeSpan.FromHours(2);

        // Outcome of "winget --version". Unknown (it timed out or failed unexpectedly) is not proof that WinGet is
        // missing, so nothing is installed or repaired on it.
        internal enum WinGetProbe
        {
            Installed,
            Missing,
            Unknown,
        }

        // Outcome of setting up the package sources. StillRunning: a source command was stopped but the stop was not
        // confirmed, so it may still be changing the sources; no other winget run may start on top of it.
        internal enum SourceSetup
        {
            Ready,
            Incomplete,
            StillRunning,
        }

        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;

        private static readonly Regex SourceArgument = new(@"--source\s+""?(?<name>[\w.-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private readonly ILocalizationService _localization = localization;
        private string? _wingetExePath = null;

        // Set while a source set-up after installing or repairing WinGet has not completed; the next InstallWinGetAsync
        // finishes it before reporting WinGet as ready (its --version check alone would succeed).
        private volatile bool _sourceSetupPending;

        // Set when Winhance stopped a winget run (time limit or cancel) but could not confirm that it and what it started
        // have exited. Until no winget process is left, no new winget run starts, so nothing runs on top of a command
        // that may still be changing WinGet or its sources.
        private volatile bool _unconfirmedStop;

        // Whether any winget process is running; tests replace it.
        internal Func<bool> AnyWinGetRunning { get; init; } = () =>
        {
            var running = Process.GetProcessesByName("winget");
            foreach (var process in running)
            {
                process.Dispose();
            }

            return running.Length > 0;
        };

        // The command and limits used for winget runs; tests point them at a stand-in with short limits.
        internal string WinGetCommand { get; init; } = "winget";

        internal TimeSpan QueryLimit { get; init; } = QueryTimeout;

        internal TimeSpan InstallLimit { get; init; } = InstallTimeout;

        // Runs a process; tests replace it to return a given result without starting anything.
        internal Func<ProcessStartInfo, TimeSpan, CancellationToken, Action<string>?, Action<string>?, ILogService?, Task<ProcessRunResult>> RunProcess { get; init; }
            = ProcessRunner.RunAsync;

        private async Task<string?> GetWinGetFromAppXAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                string script = @"
                    $package = Get-AppxPackage -Name Microsoft.DesktopAppInstaller
                    if ($package) {
                        $installLocation = $package.InstallLocation
                        $wingetPath = Join-Path $installLocation 'winget.exe'
                        if (Test-Path $wingetPath) {
                            Write-Output $wingetPath,
                        }
                    }
                ";

                var output = await powerShellExecutionService.ExecuteScriptAsync(script, null, cancellationToken);

                if (!string.IsNullOrWhiteSpace(output))
                {
                    string path = output.Trim();
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }

                return null;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error getting WinGet path from AppX: {ex.Message}");
                return null;
            }
        }

        private async Task<string?> ResolveWinGetPathAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await ExecuteProcessAsync(WinGetCommand, "--version", "Checking WinGet", cancellationToken, timeout: QueryLimit);
                if (result.ExitCode == 0)
                {
                    logService?.LogInformation("WinGet is available in PATH");
                    return WinGetCommand;
                }
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error resolving WinGet path: {ex.Message}");
            }

            logService?.LogWarning("WinGet not in PATH, searching AppX location...");

            string directPath = await GetWinGetFromAppXAsync(cancellationToken);
            if (!string.IsNullOrEmpty(directPath))
            {
                var testResult = await ExecuteProcessAsync(directPath, "--version", "Testing WinGet", cancellationToken, timeout: QueryLimit);
                if (testResult.ExitCode == 0)
                {
                    logService?.LogInformation($"Found working WinGet at: {directPath}");
                    return directPath;
                }
            }

            logService?.LogError("Could not find working WinGet executable");
            return null;
        }

        private async Task<bool> IsWinGetAppXInstalledAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                string script = "Get-AppxPackage -Name Microsoft.DesktopAppInstaller | Select-Object -ExpandProperty Status";

                var output = await powerShellExecutionService.ExecuteScriptAsync(script, null, cancellationToken);

                if (!string.IsNullOrWhiteSpace(output))
                {
                    string status = output.Trim();
                    logService?.LogInformation($"WinGet AppX status: {status}");
                    return status.Equals("Ok", StringComparison.OrdinalIgnoreCase);
                }

                return false;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error checking WinGet AppX: {ex.Message}");
                return false;
            }
        }

        // True when the sources are confirmed initialised. A "source list" that times out is not a source failure, so
        // it never triggers "source reset --force"; a reset that times out or fails leaves initialisation incomplete.
        internal async Task<bool> InitializeWinGetSourcesAsync(CancellationToken cancellationToken = default)
        {
            return await SetUpSourcesAsync(cancellationToken) == SourceSetup.Ready;
        }

        // As InitializeWinGetSourcesAsync, and says when a stopped source command may still be running. Until a set-up
        // ends Ready, it stays pending for the next InstallWinGetAsync.
        internal async Task<SourceSetup> SetUpSourcesAsync(CancellationToken cancellationToken = default)
        {
            _sourceSetupPending = true;
            try
            {
                string wingetPath = _wingetExePath ?? WinGetCommand;
                logService?.LogInformation("Triggering WinGet source initialization...");

                var result = await ExecuteProcessAsync(wingetPath, "source list", "Initializing WinGet", cancellationToken, timeout: QueryLimit);

                if (result.TerminationNote != null)
                {
                    logService?.LogWarning("WinGet source list did not finish; sources were not reset and initialization is incomplete");
                    return result.StopUnconfirmed ? SourceSetup.StillRunning : SourceSetup.Incomplete;
                }

                if (result.ExitCode == 0)
                {
                    logService?.LogInformation("WinGet sources initialized successfully");
                    _sourceSetupPending = false;
                    return SourceSetup.Ready;
                }

                logService?.LogWarning($"WinGet source list returned exit code {result.ExitCode}, attempting reset");
                var reset = await ExecuteProcessAsync(wingetPath, "source reset --force", "Resetting WinGet sources", cancellationToken, timeout: QueryLimit);

                if (reset.TerminationNote != null || reset.ExitCode != 0)
                {
                    logService?.LogWarning(reset.TerminationNote != null
                        ? "WinGet source reset did not finish; initialization is incomplete"
                        : $"WinGet source reset returned exit code {reset.ExitCode}; initialization is incomplete");
                    return reset.StopUnconfirmed ? SourceSetup.StillRunning : SourceSetup.Incomplete;
                }

                logService?.LogInformation("WinGet sources reset and initialized");
                _sourceSetupPending = false;
                return SourceSetup.Ready;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logService?.LogWarning($"Failed to initialize WinGet sources: {ex.Message}");
                return SourceSetup.Incomplete;
            }
        }

        public async Task<bool> InstallPackageAsync(string packageId, string? displayName = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(packageId))
            {
                throw new ArgumentException("Package ID cannot be null or empty", nameof(packageId));
            }

            displayName ??= packageId;

            taskProgressService?.UpdateProgress(10, _localization.GetString("Progress_WinGet_CheckingPrerequisites", displayName));
            var probe = await ProbeWinGetAsync(cancellationToken);
            if (probe == WinGetProbe.Unknown)
            {
                taskProgressService?.UpdateProgress(0, $"WinGet did not respond, so {displayName} was not installed. Please try again.");
                return false;
            }

            if (probe == WinGetProbe.Missing)
            {
                taskProgressService?.UpdateProgress(20, _localization.GetString("Progress_WinGet_InstallingManager"));
                if (!await InstallWinGetAsync(cancellationToken))
                {
                    taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_FailedInstallManager", displayName));
                    return false;
                }
            }
            else
            {
                logService?.LogInformation("WinGet found, ensuring it's up to date...");
                taskProgressService?.UpdateProgress(15, "Checking WinGet version...");

                var updateProgress = taskProgressService?.CreateDetailedProgress();
                var isUpdated = await EnsureWinGetUpToDateAsync(updateProgress, cancellationToken);

                if (!isUpdated)
                {
                    logService?.LogWarning("Could not ensure WinGet is up to date, proceeding anyway...");
                }
            }

            try
            {
                taskProgressService?.UpdateProgress(30, _localization.GetString("Progress_WinGet_StartingInstallation", displayName));

                string wingetPath = _wingetExePath ?? WinGetCommand;
                var args = $"install --id {EscapeArgument(packageId)} --accept-package-agreements --accept-source-agreements --disable-interactivity --silent --force";
                var result = await ExecuteProcessAsync(wingetPath, args, displayName, cancellationToken, $"Installing {displayName}", InstallLimit);

                if (result.ExitCode == 0)
                {
                    taskProgressService?.UpdateProgress(100, _localization.GetString("Progress_WinGet_InstalledSuccess", displayName));
                    return true;
                }

                if (result.ExitCode == -1978335230)
                {
                    logService?.LogWarning("WinGet sources corrupted, reinstalling WinGet...");
                    taskProgressService?.UpdateProgress(40, _localization.GetString("Progress_WinGet_RepairingInstallation"));

                    _wingetExePath = null;

                    var progress = new Progress<TaskProgressDetail>(p => taskProgressService?.UpdateDetailedProgress(p));
                    var installResult = await WinGetInstallationScript.InstallWinGetAsync(powerShellExecutionService, progress, logService, cancellationToken);

                    if (!installResult.Success)
                    {
                        taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_FailedRepair", displayName));
                        return false;
                    }

                    // Until its sources are set up, a repaired WinGet is not ready, even if a later step is cancelled.
                    _sourceSetupPending = true;

                    await Task.Delay(2000, cancellationToken);

                    _wingetExePath = await ResolveWinGetPathAsync(cancellationToken);

                    if (string.IsNullOrEmpty(_wingetExePath))
                    {
                        taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_FailedLocateAfterRepair", displayName));
                        return false;
                    }

                    var sources = await SetUpSourcesAsync(cancellationToken);
                    if (sources == SourceSetup.StillRunning)
                    {
                        // The stopped source command may still be changing the sources: do not run winget on top of it.
                        logService?.LogWarning("A WinGet source command could not be confirmed stopped after the repair; the installation is not retried");
                        taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_FailedRepair", displayName));
                        return false;
                    }

                    if (sources != SourceSetup.Ready)
                    {
                        logService?.LogWarning("WinGet sources are not fully initialized after the repair; retrying the installation anyway");
                    }

                    taskProgressService?.UpdateProgress(60, _localization.GetString("Progress_WinGet_RetryingInstallation", displayName));
                    wingetPath = _wingetExePath;
                    result = await ExecuteProcessAsync(wingetPath, args, displayName, cancellationToken, $"Installing {displayName}", InstallLimit);

                    if (result.ExitCode == 0)
                    {
                        taskProgressService?.UpdateProgress(100, _localization.GetString("Progress_WinGet_InstalledSuccess", displayName));
                        return true;
                    }
                }

                var errorMessage = result.TerminationNote ?? GetErrorContextMessage(packageId, result.ExitCode, result.Output);
                taskProgressService?.UpdateProgress(0, errorMessage);
                return false;
            }
            catch (OperationCanceledException)
            {
                taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_InstallationCancelled", displayName));
                throw;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error installing {packageId}: {ex.Message}");

                var errorMessage = IsNetworkRelatedError(ex.Message)
                    ? _localization.GetString("Progress_WinGet_NetworkError", displayName)
                    : _localization.GetString("Progress_WinGet_InstallationError", displayName, ex.Message);

                taskProgressService?.UpdateProgress(0, errorMessage);
                return false;
            }
        }

        public async Task<bool> UninstallPackageAsync(string packageId, string? displayName = null, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(packageId))
            {
                throw new ArgumentException("Package ID cannot be null or empty", nameof(packageId));
            }

            displayName ??= packageId;

            taskProgressService?.UpdateProgress(10, _localization.GetString("Progress_WinGet_CheckingPrerequisitesUninstall", displayName));
            var probe = await ProbeWinGetAsync(cancellationToken);
            if (probe != WinGetProbe.Installed)
            {
                taskProgressService?.UpdateProgress(0, probe == WinGetProbe.Unknown
                    ? $"WinGet did not respond, so {displayName} was not uninstalled. Please try again."
                    : _localization.GetString("Progress_WinGet_NotInstalled"));
                return false;
            }

            try
            {
                taskProgressService?.UpdateProgress(30, _localization.GetString("Progress_WinGet_StartingUninstallation", displayName));

                string wingetPath = _wingetExePath ?? WinGetCommand;
                var args = $"uninstall --id {EscapeArgument(packageId)} --silent --force";
                var result = await ExecuteProcessAsync(wingetPath, args, displayName, cancellationToken, $"Uninstalling {displayName}", InstallLimit);

                if (result.ExitCode == 0)
                {
                    taskProgressService?.UpdateProgress(100, _localization.GetString("Progress_WinGet_UninstalledSuccess", displayName));
                    return true;
                }

                var errorMessage = result.TerminationNote ?? GetUninstallErrorMessage(packageId, result.ExitCode, result.Output);
                taskProgressService?.UpdateProgress(0, errorMessage);
                return false;
            }
            catch (OperationCanceledException)
            {
                taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_UninstallationCancelled", displayName));
                throw;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error uninstalling {packageId}: {ex.Message}");
                taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_UninstallationError", displayName, ex.Message));
                return false;
            }
        }

        public async Task<bool> InstallWinGetAsync(CancellationToken cancellationToken = default)
        {
            var probe = await ProbeWinGetAsync(cancellationToken);
            if (probe == WinGetProbe.Installed)
            {
                if (!_sourceSetupPending)
                {
                    return true;
                }

                // WinGet answers, but setting up its sources after it was installed or repaired did not complete.
                logService?.LogInformation("WinGet is installed; finishing the source set-up that did not complete earlier");
                if (await SetUpSourcesAsync(cancellationToken) == SourceSetup.Ready)
                {
                    return true;
                }

                taskProgressService?.UpdateProgress(0, "WinGet is installed, but setting up its package sources did not complete. Please try again.");
                return false;
            }

            if (probe == WinGetProbe.Unknown)
            {
                // Only a confirmed absence starts the installer.
                logService?.LogWarning("WinGet did not respond; not starting the WinGet installer because it may already be installed");
                taskProgressService?.UpdateProgress(0, "WinGet did not respond. Please try again.");
                return false;
            }

            var progress = new Progress<TaskProgressDetail>(p => taskProgressService?.UpdateDetailedProgress(p));

            try
            {
                taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_Installing"));
                var result = await WinGetInstallationScript.InstallWinGetAsync(powerShellExecutionService, progress, logService, cancellationToken);

                if (!result.Success)
                {
                    taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_InstallFailed"));
                    return false;
                }

                // Until its sources are set up, a new WinGet is not ready, even if the steps below are cancelled or fail.
                _sourceSetupPending = true;

                _wingetExePath = null;

                await Task.Delay(2000, cancellationToken);

                taskProgressService?.UpdateProgress(50, _localization.GetString("Progress_WinGet_VerifyingInstallation"));

                if (!await IsWinGetAppXInstalledAsync(cancellationToken))
                {
                    logService?.LogError("WinGet AppX package not found after installation");
                    taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_VerificationFailed"));
                    return false;
                }

                _wingetExePath = await ResolveWinGetPathAsync(cancellationToken);

                if (string.IsNullOrEmpty(_wingetExePath))
                {
                    taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_InstalledNotAccessible"));
                    return false;
                }

                taskProgressService?.UpdateProgress(75, _localization.GetString("Progress_WinGet_InitializingSources"));
                if (!await InitializeWinGetSourcesAsync(cancellationToken))
                {
                    taskProgressService?.UpdateProgress(0, "WinGet was installed, but setting up its package sources did not complete. Please try again.");
                    return false;
                }

                taskProgressService?.UpdateProgress(100, _localization.GetString("Progress_WinGet_InstalledSuccessfully"));
                return true;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Failed to install WinGet: {ex.Message}");
                taskProgressService?.UpdateProgress(0, _localization.GetString("Progress_WinGet_InstallError", ex.Message));
                return false;
            }
        }

        public async Task<bool> IsPackageInstalledAsync(string packageId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(packageId) || !await IsWinGetInstalledAsync(cancellationToken))
            {
                return false;
            }

            try
            {
                string wingetPath = _wingetExePath ?? WinGetCommand;
                var result = await ExecuteProcessAsync(wingetPath, $"list --id {packageId} --exact", packageId, cancellationToken, $"Checking if {packageId} is installed", QueryLimit);
                return result.ExitCode == 0;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error checking if package {packageId} is installed: {ex.Message}");
                return false;
            }
        }

        // Log prefix naming the CLI and, when the arguments pick one, the package source (winget / msstore), so support
        // transcripts show where each line came from.
        internal static string GetLogTag(string arguments)
        {
            var match = SourceArgument.Match(arguments ?? string.Empty);
            return match.Success
                ? $"[winget:{match.Groups["name"].Value.ToLowerInvariant()}]"
                : "[winget]";
        }

        // Runs winget with a wall-clock limit. Exceeding it stops winget and everything it started and returns a non-zero
        // exit code (ProcessRunner.StoppedExitCode) with a TerminationNote saying so; cancellation stops it the same way
        // and throws OperationCanceledException.
        internal async Task<(int ExitCode, string Output, string? TerminationNote, bool StopUnconfirmed)> ExecuteProcessAsync(
            string fileName,
            string arguments,
            string displayName,
            CancellationToken cancellationToken,
            string? operationContext = null,
            TimeSpan? timeout = null)
        {
            var limit = timeout ?? QueryTimeout;
            var logTag = GetLogTag(arguments);
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            var outputParser = new WinGetOutputParser(displayName);

            var progress = new Progress<WinGetProgress>(p =>
            {
                taskProgressService?.UpdateDetailedProgress(new TaskProgressDetail
                {
                    StatusText = p.Status,
                    TerminalOutput = p.Details,
                    IsActive = p.IsActive,
                    IsIndeterminate = true,
                });
            });

            var initialStatus = GetInitialStatusMessage(arguments, displayName, operationContext);
            ((IProgress<WinGetProgress>)progress).Report(new WinGetProgress { Status = initialStatus, IsActive = true });

            logService?.LogInformation($"{logTag} Running: {fileName} {arguments} (time limit {limit.TotalMinutes:0} min)");

            void HandleOutputLine(string line)
            {
                var installProgress = outputParser.ParseOutputLine(line);
                if (installProgress == null)
                {
                    return;
                }

                ((IProgress<WinGetProgress>)progress).Report(new WinGetProgress
                {
                    Status = installProgress.Status,
                    Details = installProgress.LastLine,
                    IsActive = installProgress.IsActive,
                    IsCancelled = installProgress.IsCancelled,
                });

                if (installProgress.IsConnectivityIssue)
                {
                    logService?.LogWarning($"{logTag} Network connectivity issue detected during {displayName} operation: {installProgress.LastLine}");
                }
            }

            void HandleErrorLine(string line)
            {
                if (!string.IsNullOrWhiteSpace(line))
                {
                    logService?.LogWarning($"{logTag} stderr: {line}");
                }
            }

            if (_unconfirmedStop)
            {
                if (AnyWinGetRunning())
                {
                    const string blocked = "An earlier winget run that Winhance stopped may still be running, so winget was not started again. Try again later or restart Windows.";
                    logService?.LogWarning($"{logTag} {blocked} ({displayName}: {fileName} {arguments})");
                    ((IProgress<WinGetProgress>)progress).Report(new WinGetProgress { Status = blocked, Details = blocked, IsActive = false });
                    return (ProcessRunner.StoppedExitCode, string.Empty, blocked, true);
                }

                logService?.LogInformation($"{logTag} No winget process is left from the earlier stopped run; continuing");
                _unconfirmedStop = false;
            }

            var result = await RunProcess(
                startInfo,
                limit,
                cancellationToken,
                HandleOutputLine,
                HandleErrorLine,
                logService);

            if (result.StopUnconfirmed)
            {
                _unconfirmedStop = true;
            }

            if (result.Termination == ProcessTermination.Cancelled)
            {
                ((IProgress<WinGetProgress>)progress).Report(new WinGetProgress { Status = "Cancelling...", IsCancelled = true });
                logService?.LogWarning($"{logTag} {ProcessRunner.DescribeTermination(result, "winget", limit)} ({displayName}, after {result.Duration.TotalSeconds:0}s)");
                cancellationToken.ThrowIfCancellationRequested();
            }

            if (result.Termination == ProcessTermination.TimedOut)
            {
                var note = ProcessRunner.DescribeTermination(result, "winget", limit)!;
                logService?.LogWarning($"{logTag} {note} ({displayName}: {fileName} {arguments})");
                ((IProgress<WinGetProgress>)progress).Report(new WinGetProgress { Status = note, Details = note, IsActive = false });
                return (result.ExitCode, result.StandardOutput, note, result.StopUnconfirmed);
            }

            logService?.LogInformation($"{logTag} {displayName}: exit code {result.ExitCode} (0x{result.ExitCode:X8}) after {result.Duration.TotalSeconds:0}s");

            if (result.ExitCode == 0)
            {
                ((IProgress<WinGetProgress>)progress).Report(new WinGetProgress { Status = "Completed", IsActive = false });
            }

            return (result.ExitCode, result.StandardOutput, null, false);
        }

        private string GetInitialStatusMessage(string arguments, string displayName, string operationContext)
        {
            if (!string.IsNullOrEmpty(operationContext))
            {
                return operationContext;
            }

            if (arguments.Contains("install", StringComparison.Ordinal))
            {
                return $"Preparing to install {displayName}...";
            }

            if (arguments.Contains("uninstall", StringComparison.Ordinal))
            {
                return $"Preparing to uninstall {displayName}...";
            }

            if (arguments.Contains("--version", StringComparison.Ordinal))
            {
                return displayName ?? "Checking version...";
            }

            if (arguments.Contains("list", StringComparison.Ordinal))
            {
                return $"Checking installation status of {displayName}...";
            }

            return $"Processing {displayName ?? "operation"}...";
        }

        private string GetErrorContextMessage(string packageId, int exitCode, string? output = null)
        {
            if (!string.IsNullOrEmpty(output) && IsNetworkRelatedError(output))
            {
                return $"Network error while installing {packageId}. Please check your internet connection and try again.";
            }

            return exitCode switch
            {
                -1978335189 => $"Package '{packageId}' not found in repositories. Please verify the package ID is correct.",
                -1978335135 => $"Another installation is already in progress. Please wait for it to complete before installing {packageId}.",
                -1978335148 => $"Installation cancelled by user for package '{packageId}'.",
                -1978335153 => $"Package '{packageId}' requires administrator privileges. Please run as administrator.",
                -1978335154 => $"Insufficient disk space to install '{packageId}'. Please free up space and try again.",
                -1978335092 => $"Package '{packageId}' is already installed with the same or newer version.",
                -1978335212 => $"Installation source is not available for package '{packageId}'. The package may have been removed from the repository.",
                unchecked((int)0x80070005) => $"Access denied while installing '{packageId}'. Please run as administrator.",
                unchecked((int)0x80072EE2) => $"Network timeout while downloading '{packageId}'. Please check your internet connection and try again.",
                unchecked((int)0x80072EFD) => $"Could not connect to package repository while installing '{packageId}'. Please check your internet connection.",
                _ => $"Installation failed for '{packageId}' with exit code {exitCode}. Please check the logs for more details.",
            };
        }

        private string GetUninstallErrorMessage(string packageId, int exitCode, string? output = null)
        {
            return exitCode switch
            {
                -1978335189 => $"Package '{packageId}' not found or not installed.",
                -1978335148 => $"Uninstallation cancelled by user for package '{packageId}'.",
                -1978335153 => $"Package '{packageId}' requires administrator privileges to uninstall. Please run as administrator.",
                unchecked((int)0x80070005) => $"Access denied while uninstalling '{packageId}'. Please run as administrator.",
                _ => $"Uninstallation failed for '{packageId}' with exit code {exitCode}. The app may require manual uninstallation.",
            };
        }

        private bool IsNetworkRelatedError(string output)
        {
            if (string.IsNullOrEmpty(output))
            {
                return false;
            }

            var lowerOutput = output.ToLowerInvariant();
            return lowerOutput.Contains("network", StringComparison.Ordinal) ||
                   lowerOutput.Contains("timeout", StringComparison.Ordinal) ||
                   lowerOutput.Contains("connection", StringComparison.Ordinal) ||
                   lowerOutput.Contains("dns", StringComparison.Ordinal) ||
                   lowerOutput.Contains("resolve", StringComparison.Ordinal) ||
                   lowerOutput.Contains("unreachable", StringComparison.Ordinal) ||
                   lowerOutput.Contains("offline", StringComparison.Ordinal) ||
                   lowerOutput.Contains("proxy", StringComparison.Ordinal) ||
                   lowerOutput.Contains("certificate", StringComparison.Ordinal) ||
                   lowerOutput.Contains("ssl", StringComparison.Ordinal) ||
                   lowerOutput.Contains("tls", StringComparison.Ordinal) ||
                   lowerOutput.Contains("download failed", StringComparison.Ordinal) ||
                   lowerOutput.Contains("no internet", StringComparison.Ordinal) ||
                   lowerOutput.Contains("connectivity", StringComparison.Ordinal);
        }

        private string EscapeArgument(string arg)
        {
            if (string.IsNullOrEmpty(arg))
            {
                return "\"\"";
            }

            arg = arg.Replace("\"", "\\\"", StringComparison.Ordinal);
            if (arg.Contains(" ", StringComparison.Ordinal))
            {
                arg = $"\"{arg}\"";
            }

            return arg;
        }

        public async Task<bool> IsWinGetInstalledAsync(CancellationToken cancellationToken = default)
        {
            return await ProbeWinGetAsync(cancellationToken) == WinGetProbe.Installed;
        }

        // "winget --version": Installed on exit code 0; Missing only when Windows cannot find winget; Unknown when the
        // probe timed out, winget exited with an error, winget exists but could not be started (for example access
        // denied), or the probe failed unexpectedly, which callers must not treat as "not installed".
        internal async Task<WinGetProbe> ProbeWinGetAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                var result = await ExecuteProcessAsync(WinGetCommand, "--version", "Checking WinGet availability", cancellationToken, timeout: QueryLimit);
                if (result.TerminationNote != null)
                {
                    logService?.LogWarning("WinGet did not answer --version in time; treating its state as unknown, not as missing");
                    return WinGetProbe.Unknown;
                }

                if (result.ExitCode != 0)
                {
                    // winget started, so it exists: an error exit does not show that it is missing.
                    logService?.LogWarning($"winget --version exited with code {result.ExitCode}; treating its state as unknown, not as missing");
                    return WinGetProbe.Unknown;
                }

                return WinGetProbe.Installed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is ErrorFileNotFound or ErrorPathNotFound)
            {
                // winget was not found (not on PATH): it is missing.
                logService?.LogInformation($"WinGet was not found: {ex.Message}");
                return WinGetProbe.Missing;
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // Any other start error (for example access denied) does not show that WinGet is missing.
                logService?.LogWarning($"WinGet could not be started (Windows error {ex.NativeErrorCode}: {ex.Message}); treating its state as unknown, not as missing");
                return WinGetProbe.Unknown;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error checking WinGet installation: {ex.Message}");
                return WinGetProbe.Unknown;
            }
        }

        public async Task<bool> EnsureWinGetReadyAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                logService?.LogInformation("Checking WinGet availability...");
                var probe = await ProbeWinGetAsync(cancellationToken);

                if (probe == WinGetProbe.Missing)
                {
                    logService?.LogInformation("WinGet is not installed - will use WMI/Registry for app detection");
                }
                else if (probe == WinGetProbe.Unknown)
                {
                    logService?.LogWarning("The WinGet check timed out or could not start WinGet, so whether WinGet is installed is unknown - will use WMI/Registry for app detection");
                }
                else if (_sourceSetupPending)
                {
                    // --version answers, but the sources were never set up: finish that before WinGet is used.
                    logService?.LogInformation("WinGet is installed; finishing the source set-up that did not complete earlier");
                    if (await SetUpSourcesAsync(cancellationToken) != SourceSetup.Ready)
                    {
                        logService?.LogWarning("WinGet's package sources are not set up - will use WMI/Registry for app detection");
                        return false;
                    }
                }

                return probe == WinGetProbe.Installed;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error checking WinGet availability: {ex.Message}");
                return false;
            }
        }

        public async Task<bool> EnsureWinGetUpToDateAsync(IProgress<TaskProgressDetail>? progress = null, CancellationToken cancellationToken = default)
        {
            try
            {
                logService?.LogInformation("Ensuring WinGet is up to date...");
                progress?.Report(new TaskProgressDetail
                {
                    Progress = 10,
                    StatusText = "Checking for WinGet updates...",
                });

                string wingetPath = _wingetExePath ?? WinGetCommand;
                var arguments = "install Microsoft.AppInstaller --source winget " +
                               "--accept-source-agreements --accept-package-agreements " +
                               "--disable-interactivity --silent";

                var result = await ExecuteProcessAsync(wingetPath, arguments, "WinGet Update", cancellationToken, "Updating WinGet", InstallLimit);

                if (result.TerminationNote != null)
                {
                    // A stopped update may have left WinGet half-updated, and nothing here confirms that it completed, so
                    // it is reported as not done (no reinstall either: that would only find the old WinGet and say "ready").
                    logService?.LogWarning($"WinGet self-update did not finish ({result.TerminationNote}); WinGet is not reported as up to date");
                    progress?.Report(new TaskProgressDetail
                    {
                        Progress = 0,
                        StatusText = "WinGet update did not finish",
                    });
                    return false;
                }

                if (result.ExitCode == 0 ||
                    result.ExitCode == -2147467260 ||
                    result.ExitCode == -1978335189 ||
                    result.ExitCode == -1978335135)
                {
                    if (result.ExitCode == -2147467260)
                    {
                        logService?.LogInformation("WinGet update initiated via Store, verifying completion...");
                        progress?.Report(new TaskProgressDetail
                        {
                            Progress = 50,
                            StatusText = "Waiting for WinGet update to complete...",
                        });

                        bool isReady = false;
                        for (int i = 0; i < 10; i++)
                        {
                            await Task.Delay(1000, cancellationToken);

                            if (await IsWinGetInstalledAsync(cancellationToken))
                            {
                                _wingetExePath = await ResolveWinGetPathAsync(cancellationToken);
                                logService?.LogInformation($"WinGet update completed and verified (waited {i + 1}s)");
                                isReady = true;
                                break;
                            }
                        }

                        if (!isReady)
                        {
                            logService?.LogWarning("WinGet update did not complete in time, attempting reinstall...");
                            return await InstallWinGetAsync(cancellationToken);
                        }
                    }

                    var status = result.ExitCode switch
                    {
                        0 => "WinGet updated successfully",
                        -2147467260 => "WinGet update completed",
                        -1978335189 => "WinGet is already up to date",
                        -1978335135 => "WinGet is already installed at latest version",
                        _ => "WinGet is ready",
                    };

                    logService?.LogInformation($"{status} (exit code: {result.ExitCode})");
                    progress?.Report(new TaskProgressDetail
                    {
                        Progress = 100,
                        StatusText = "WinGet is ready",
                    });
                    return true;
                }

                logService?.LogWarning($"WinGet self-update returned unexpected code: {result.ExitCode}, attempting reinstall...");
                progress?.Report(new TaskProgressDetail
                {
                    Progress = 40,
                    StatusText = "Reinstalling WinGet...",
                });

                return await InstallWinGetAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logService?.LogError($"Error updating WinGet: {ex.Message}");

                try
                {
                    return await InstallWinGetAsync(cancellationToken);
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }
    }
}
