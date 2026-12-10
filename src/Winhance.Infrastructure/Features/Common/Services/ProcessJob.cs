using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// A Windows job object holding a started process and every process it starts afterwards, so a run that is stopped
/// (time limit or cancel) can end its descendants even after the root process has exited. No limits are set; in
/// particular not JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, because a command may intentionally start a long-lived program
/// (for example <c>start</c>). Only <see cref="Terminate"/> stops the members; disposing just closes the handle.
/// </summary>
internal sealed class ProcessJob : IDisposable
{
    private const int JobObjectBasicAccountingInformation = 1;

    private readonly SafeFileHandle _handle;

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
            out var info,
            Marshal.SizeOf<BasicAccountingInformation>(),
            IntPtr.Zero)
            ? (int)info.ActiveProcesses
            : null;
    }

    public void Dispose() => _handle.Dispose();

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
