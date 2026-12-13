using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Plan G8: the Windows service manager behind <see cref="IServiceStartController"/>. Services are read through the
/// Memory Cleaner's list (Win32 services only, no drivers); a start type is changed with <c>ChangeServiceConfig</c>.
/// Disabled, Boot and System are refused: nothing here can disable a service or touch a driver.
/// </summary>
public sealed class WindowsServiceStartController(IMemoryCleanerService services) : IServiceStartController
{
    private const uint ServiceNoChange = 0xFFFFFFFF;
    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryConfig = 0x0001;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceConfigDelayedAutoStartInfo = 3;

    public async Task<IReadOnlyList<ServiceConfigInfo>> ReadServicesAsync(CancellationToken cancellationToken = default)
    {
        var list = await services.GetServicesAsync(cancellationToken).ConfigureAwait(false);
        var perProcess = list.Where(s => s.ProcessId != 0).GroupBy(s => s.ProcessId).ToDictionary(g => g.Key, g => g.Count());
        return list.Select(s =>
        {
            var alone = s.ProcessId != 0 && perProcess.TryGetValue(s.ProcessId, out var n) && n == 1;
            return new ServiceConfigInfo(
                s.Name,
                s.DisplayName,
                s.State,
                ParseStartType(s.StartType),
                IsDriver: false,
                s.ProcessId,
                alone,
                s.State == ServiceState.Running && s.ProcessId > 4 ? CpuTime(s.ProcessId) : null,
                s.Description);
        }).ToList();
    }

    /// <summary>The Memory Cleaner's start type text as a kind.</summary>
    public static ServiceStartKind ParseStartType(string? text) => text switch
    {
        "Automatic" => ServiceStartKind.Automatic,
        "Automatic (delayed)" => ServiceStartKind.AutomaticDelayed,
        "Manual" => ServiceStartKind.Manual,
        "Disabled" => ServiceStartKind.Disabled,
        "Boot" => ServiceStartKind.Boot,
        "System" => ServiceStartKind.System,
        _ => ServiceStartKind.Unknown,
    };

    public Task SetStartKindAsync(string name, ServiceStartKind kind, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        uint start = kind switch
        {
            ServiceStartKind.Automatic or ServiceStartKind.AutomaticDelayed => 2,
            ServiceStartKind.Manual => 3,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only Automatic, Automatic (delayed) and Manual can be set; a service is never disabled here."),
        };
        var scm = OpenSCManager(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "The service manager could not be opened");
        }

        try
        {
            var svc = OpenService(scm, name, ServiceQueryConfig | ServiceChangeConfig);
            if (svc == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"{name} could not be opened (Administrator needed)");
            }

            try
            {
                if (!ChangeServiceConfig(svc, ServiceNoChange, start, ServiceNoChange, null, null, IntPtr.Zero, null, null, null, null))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"{name}'s start type could not be changed");
                }

                if (start == 2)
                {
                    var info = new DelayedAutoStartInfo { Delayed = kind == ServiceStartKind.AutomaticDelayed };
                    if (!ChangeServiceConfig2(svc, ServiceConfigDelayedAutoStartInfo, ref info))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error(), $"{name}'s delayed start could not be set");
                    }
                }
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }, cancellationToken);

    private static TimeSpan? CpuTime(int processId)
    {
        try
        {
            using var p = Process.GetProcessById(processId);
            return p.TotalProcessorTime;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            return null; // ended, or not readable without more rights: its work is then not known
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DelayedAutoStartInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool Delayed;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenService(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig(
        IntPtr service, uint serviceType, uint startType, uint errorControl, string? binaryPath, string? loadOrderGroup,
        IntPtr tagId, string? dependencies, string? startName, string? password, string? displayName);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref DelayedAutoStartInfo info);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}

/// <summary>
/// Plan G8: makes a System Restore point with Windows PowerShell's <c>Checkpoint-Computer</c> (hidden). Windows makes
/// at most one every 24 hours; when it skips one, the recent one covers the change. When System Restore is off, says
/// so instead of turning it on.
/// </summary>
public sealed class PowerShellRestorePointMaker(IPowerShellExecutionService powerShell) : IRestorePointMaker
{
    public async Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default)
    {
        var safe = new string(description.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or ':' or ',' or '.').ToArray());
        var script = "try { $w = $null; Checkpoint-Computer -Description '" + safe + "' -RestorePointType MODIFY_SETTINGS " +
                     "-ErrorAction Stop -WarningVariable w -WarningAction SilentlyContinue; " +
                     "if ($w) { 'RECENT: ' + ($w | Select-Object -First 1) } else { 'CREATED' } } " +
                     "catch { 'FAILED: ' + $_.Exception.Message }";
        string output;
        try
        {
            output = (await powerShell.ExecuteScriptAsync(script, null, cancellationToken).ConfigureAwait(false) ?? string.Empty).Trim();
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException or Win32Exception)
        {
            return new RestorePointResult(RestorePointOutcome.Failed, $"A restore point could not be made ({ex.Message}).");
        }

        return Interpret(output);
    }

    /// <summary>Reads the script's answer.</summary>
    public static RestorePointResult Interpret(string output)
    {
        var last = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
        if (last.StartsWith("CREATED", StringComparison.Ordinal))
        {
            return new RestorePointResult(RestorePointOutcome.Created, "A restore point was made first.");
        }

        if (last.StartsWith("RECENT:", StringComparison.Ordinal))
        {
            return new RestorePointResult(RestorePointOutcome.RecentExists, "Windows already made a restore point in the last 24 hours; it covers this change.");
        }

        var message = last.StartsWith("FAILED:", StringComparison.Ordinal) ? last[7..].Trim() : last;
        return message.Contains("disabled", StringComparison.OrdinalIgnoreCase) || message.Contains("turned off", StringComparison.OrdinalIgnoreCase)
            ? new RestorePointResult(RestorePointOutcome.SystemRestoreOff, "System Restore is turned off on this PC, so no restore point can be made. Winhance-FS still records every original start type, and Revert all puts them back.")
            : new RestorePointResult(RestorePointOutcome.Failed, $"A restore point could not be made ({(message.Length == 0 ? "no answer" : message)}). Winhance-FS still records every original start type, and Revert all puts them back.");
    }
}
