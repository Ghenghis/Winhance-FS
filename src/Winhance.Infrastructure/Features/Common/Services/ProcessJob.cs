using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// A Windows job object holding a started process and every process it starts afterwards, so a run that is stopped
/// (time limit or cancel) can end its descendants even after the root process has exited. No limits are set by
/// <see cref="TryAssign"/>; in particular not JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, because a command may intentionally
/// start a long-lived program (for example <c>start</c>). Only <see cref="Terminate"/> stops the members; disposing
/// just closes the handle.
/// <para>Memory Autopilot (plan G12) uses <see cref="Create"/>, <see cref="Assign"/> and <see cref="SetLimits"/> for
/// memory caps (JOB_OBJECT_LIMIT_PROCESS_MEMORY) and CPU limits (a hard CPU rate cap). Windows never takes a process
/// out of a job: a limit is lifted by setting no limit on the job, which needs this handle.</para>
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    private const int JobObjectBasicAccountingInformation = 1;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectCpuRateControlInformation = 15;
    private const uint JobObjectLimitProcessMemory = 0x100;
    private const uint CpuRateControlEnable = 0x1;
    private const uint CpuRateControlHardCap = 0x4;

    private readonly SafeFileHandle _handle;

    // Whether a CPU rate limit is set on this job now.
    private bool _cpuRateSet;

    private ProcessJob(SafeFileHandle handle)
    {
        _handle = handle;
    }

    /// <summary>Puts <paramref name="process"/> in a new job, or returns null (logged) when Windows refuses.</summary>
    public static ProcessJob? TryAssign(Process process, ILogService? logService)
    {
        SafeFileHandle? handle = null;
        try
        {
            handle = CreateJobObjectW(IntPtr.Zero, null);
            if (handle.IsInvalid)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (!AssignProcessToJobObject(handle, process.Handle))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return new ProcessJob(handle);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            handle?.Dispose();
            logService?.LogWarning($"Could not put {process.StartInfo.FileName} in a job object; a stop falls back to killing the process tree: {ex.Message}");
            return null;
        }
    }

    /// <summary>Ends every process in the job. False (with the Windows error) when Windows refused.</summary>
    public bool Terminate(int exitCode, out int error)
    {
        if (TerminateJobObject(_handle, unchecked((uint)exitCode)))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>Processes in the job that are still running, or null when Windows cannot say.</summary>
    public int? ActiveProcessCount()
    {
        return QueryInformationJobObject(
            _handle,
            JobObjectBasicAccountingInformation,
            out BasicAccountingInformation info,
            Marshal.SizeOf<BasicAccountingInformation>(),
            IntPtr.Zero)
            ? (int)info.ActiveProcesses
            : null;
    }

    /// <summary>A new job with no process and no limit, or null (with the Windows error) when Windows refuses.</summary>
    public static ProcessJob? Create(out int error)
    {
        var handle = CreateJobObjectW(IntPtr.Zero, null);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastWin32Error();
            handle.Dispose();
            return null;
        }

        error = 0;
        return new ProcessJob(handle);
    }

    /// <summary>Puts a process (an open handle with PROCESS_SET_QUOTA and PROCESS_TERMINATE) in this job.</summary>
    public bool Assign(IntPtr process, out int error)
    {
        if (AssignProcessToJobObject(_handle, process))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>
    /// Sets the most private memory each process in the job may commit (null: no cap) and the most CPU the job may use
    /// in percent of the whole PC (null: no limit). Both null lifts every limit. False (with the Windows error) when
    /// Windows refused; what was set before then stays.
    /// </summary>
    public bool SetLimits(ulong? memoryBytes, double? cpuPercent, out int error)
    {
        var limits = new ExtendedLimitInformation();
        if (memoryBytes is { } bytes)
        {
            limits.BasicLimitInformation.LimitFlags = JobObjectLimitProcessMemory;
            limits.ProcessMemoryLimit = (UIntPtr)bytes;
        }

        if (!SetInformationJobObject(_handle, JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            error = Marshal.GetLastWin32Error();
            return false;
        }

        // CPU rate control is only touched when it is set or was set: Windows refuses to switch off what was never on.
        if (cpuPercent != null || _cpuRateSet)
        {
            var rate = new CpuRateControlInformation();
            if (cpuPercent is { } percent)
            {
                rate.ControlFlags = CpuRateControlEnable | CpuRateControlHardCap;

                // In hundredths of a percent of all processors, 1 to 10000.
                rate.CpuRate = (uint)Math.Clamp(Math.Round(percent * 100), 1, 10000);
            }

            if (!SetInformationJobObject(_handle, JobObjectCpuRateControlInformation, ref rate, Marshal.SizeOf<CpuRateControlInformation>()))
            {
                error = Marshal.GetLastWin32Error();
                return false;
            }

            _cpuRateSet = cpuPercent != null;
        }

        error = 0;
        return true;
    }

    /// <summary>The memory cap in force (0: none) and the most memory any process of the job committed, or null when Windows cannot say.</summary>
    public (ulong Cap, ulong PeakProcessMemory)? MemoryLimit()
    {
        if (!QueryInformationJobObject(_handle, JobObjectExtendedLimitInformation, out ExtendedLimitInformation info, Marshal.SizeOf<ExtendedLimitInformation>(), IntPtr.Zero))
        {
            return null;
        }

        var cap = (info.BasicLimitInformation.LimitFlags & JobObjectLimitProcessMemory) != 0 ? (ulong)info.ProcessMemoryLimit : 0;
        return (cap, (ulong)info.PeakProcessMemoryUsed);
    }

    public void Dispose() => _handle.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CpuRateControlInformation
    {
        public uint ControlFlags;
        public uint CpuRate;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref ExtendedLimitInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int infoClass, ref CpuRateControlInformation info, int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int infoClass, out ExtendedLimitInformation info, int length, IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicAccountingInformation
    {
        public long TotalUserTime;
        public long TotalKernelTime;
        public long ThisPeriodTotalUserTime;
        public long ThisPeriodTotalKernelTime;
        public uint TotalPageFaultCount;
        public uint TotalProcesses;
        public uint ActiveProcesses;
        public uint TotalTerminatedProcesses;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr securityAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(
        SafeFileHandle job,
        int infoClass,
        out BasicAccountingInformation info,
        int length,
        IntPtr returnLength);
}
