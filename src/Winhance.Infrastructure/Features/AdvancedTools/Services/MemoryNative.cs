using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>Windows calls used by the Memory Cleaner (ntdll, kernel32, psapi, user32, advapi32).</summary>
internal static class MemoryNative
{
    public const int SystemProcessInformation = 5;
    public const int SystemMemoryListInformation = 80;
    public const int SystemCombinePhysicalMemoryInformation = 130;
    public const int SystemRegistryReconciliationInformation = 155;

    public const int MemoryEmptyWorkingSets = 2;
    public const int MemoryFlushModifiedList = 3;
    public const int MemoryPurgeStandbyList = 4;
    public const int MemoryPurgeLowPriorityStandbyList = 5;

    public const uint StatusInfoLengthMismatch = 0xC0000004;
    public const uint StatusBufferTooSmall = 0xC0000023;

    public const uint ProcessTerminate = 0x0001;
    public const uint ProcessSetQuota = 0x0100;
    public const uint ProcessSetInformation = 0x0200;
    public const uint ProcessQueryLimitedInformation = 0x1000;
    public const uint Synchronize = 0x00100000;

    [DllImport("ntdll.dll")]
    public static extern uint NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    public static extern uint NtSetSystemInformation(int infoClass, IntPtr buffer, int length);

    [DllImport("ntdll.dll")]
    public static extern int RtlNtStatusToDosError(uint status);

    [StructLayout(LayoutKind.Sequential)]
    public struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx status);

    [StructLayout(LayoutKind.Sequential)]
    public struct PerformanceInformation
    {
        public uint Size;
        public UIntPtr CommitTotal;
        public UIntPtr CommitLimit;
        public UIntPtr CommitPeak;
        public UIntPtr PhysicalTotal;
        public UIntPtr PhysicalAvailable;
        public UIntPtr SystemCache;
        public UIntPtr KernelTotal;
        public UIntPtr KernelPaged;
        public UIntPtr KernelNonpaged;
        public UIntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetPerformanceInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetPerformanceInfo(out PerformanceInformation info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll")]
    public static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    /// <summary>Whether the open handle is still the process that started at <paramref name="createTime"/> (0: any).</summary>
    public static bool SameProcess(IntPtr process, long createTime) =>
        createTime == 0 || (GetProcessTimes(process, out var creation, out _, out _, out _) && creation == createTime);

    [DllImport("user32.dll")]
    public static extern IntPtr GetShellWindow();

    /// <summary>ProcessProtectionLevelInfo for GetProcessInformation.</summary>
    public const int ProcessProtectionLevelInfo = 7;

    /// <summary>The protection level of a process that is not protected.</summary>
    public const uint ProtectionLevelNone = 0xFFFFFFFE;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessInformation(IntPtr process, int infoClass, out uint information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsProcessCritical(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool critical);

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EmptyWorkingSet(IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    public struct ProcessMemoryCounters
    {
        public uint Size;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCounters counters, uint size);

    /// <summary>PROCESS_POWER_THROTTLING_STATE (ProcessPowerThrottling = 4).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    public const int ProcessPowerThrottling = 4;
    public const uint ThrottleExecutionSpeed = 1;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetProcessInformation(IntPtr process, int infoClass, ref PowerThrottlingState info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetPriorityClass(IntPtr process, uint priorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint GetPriorityClass(IntPtr process);

    public const uint IdlePriorityClass = 0x40;
    public const uint NormalPriorityClass = 0x20;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetSystemFileCacheSize(IntPtr minimum, IntPtr maximum, uint flags);

    // --- Windows ---

    public delegate bool EnumWindowsProc(IntPtr window, IntPtr param);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumWindows(EnumWindowsProc callback, IntPtr param);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr window, out int processId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr window, uint command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr window, StringBuilder text, int max);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsHungAppWindow(IntPtr window);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    public static extern int GetWindowLong(IntPtr window, int index);

    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr window, out Rect rect);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);

    /// <summary>
    /// A window the user sees as an app (what Alt+Tab lists): visible, not owned, not a tool window, not cloaked by
    /// the window manager (hidden Store apps, other desktops), with a size and a title.
    /// </summary>
    public static bool IsAppWindow(IntPtr window)
    {
        if (!IsWindowVisible(window) || GetWindow(window, 4 /* GW_OWNER */) != IntPtr.Zero || GetWindowTextLength(window) == 0)
        {
            return false;
        }

        var ex = GetWindowLong(window, -20 /* GWL_EXSTYLE */);
        if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0 && (ex & 0x40000 /* WS_EX_APPWINDOW */) == 0)
        {
            return false;
        }

        if (DwmGetWindowAttribute(window, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0)
        {
            return false;
        }

        return GetWindowRect(window, out var r) && r.Right > r.Left && r.Bottom > r.Top;
    }

    // --- Privileges ---

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct TokenPrivilege
    {
        public uint Count;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AdjustTokenPrivileges(IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool disableAll, ref TokenPrivilege state, uint length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    /// <summary>Turns on a privilege the account has (administrators have these, switched off by default).</summary>
    public static bool EnablePrivilege(string name)
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x0020 | 0x0008, out var token))
        {
            return false;
        }

        try
        {
            if (!LookupPrivilegeValue(null, name, out var luid))
            {
                return false;
            }

            var tp = new TokenPrivilege { Count = 1, Luid = luid, Attributes = 0x2 };
            return AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero) && Marshal.GetLastWin32Error() == 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // --- Services ---

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EnumServicesStatusEx(IntPtr manager, int infoLevel, uint serviceType, uint state, IntPtr buffer, int size, out int needed, out int returned, ref int resume, string? group);

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatusProcess
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
        public uint ProcessId;
        public uint ServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct EnumServiceStatusProcess
    {
        public IntPtr ServiceName;
        public IntPtr DisplayName;
        public ServiceStatusProcess Status;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, out ServiceStatusProcess status, int size, out int needed);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool StartService(IntPtr service, int argCount, IntPtr args);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceConfig(IntPtr service, IntPtr buffer, int size, out int needed);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool QueryServiceConfig2(IntPtr service, uint infoLevel, IntPtr buffer, int size, out int needed);

    /// <summary>One process from the kernel's process list.</summary>
    public sealed class RawProcess
    {
        public int Id;
        public int ParentId;
        public string Name = string.Empty;
        public long CreateTime;
        public long CpuTime;
        public int Threads;
        public int Handles;
        public int SessionId;
        public ulong WorkingSet;
        public ulong PrivateBytes;
        public bool Suspended;

        /// <summary>Bytes written since the process started (all files and devices).</summary>
        public ulong WriteBytes;
    }

    /// <summary>
    /// Every process with its memory, CPU time and thread states, from one call that opens no process.
    /// The layout of SYSTEM_PROCESS_INFORMATION differs between 64-bit and 32-bit processes.
    /// </summary>
    public static List<RawProcess> ReadProcesses()
    {
        var size = 1 << 20;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == StatusInfoLengthMismatch || status == StatusBufferTooSmall)
                {
                    size = Math.Max(size * 2, needed + (64 << 10));
                    continue;
                }

                if (status != 0)
                {
                    throw new InvalidOperationException($"The process list could not be read (0x{status:X8}).");
                }

                return ParseProcesses(buffer, size);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static List<RawProcess> ParseProcesses(IntPtr buffer, int size)
    {
        var x64 = IntPtr.Size == 8;
        int offNameBuffer = x64 ? 64 : 60, offPid = x64 ? 80 : 68, offParent = x64 ? 88 : 72, offHandles = x64 ? 96 : 76;
        int offSession = x64 ? 100 : 80, offWorkingSet = x64 ? 144 : 104, offPrivate = x64 ? 200 : 132;
        int offWriteTransfer = x64 ? 240 : 168; // IO_COUNTERS.WriteTransferCount
        int offThreads = x64 ? 256 : 184, threadSize = x64 ? 80 : 64, offThreadState = x64 ? 68 : 52, offWaitReason = x64 ? 72 : 56;

        ulong Size(IntPtr at) => x64 ? (ulong)Marshal.ReadInt64(at) : (uint)Marshal.ReadInt32(at);

        var list = new List<RawProcess>();
        var offset = 0;
        while (offset < size)
        {
            var p = buffer + offset;
            var next = Marshal.ReadInt32(p);
            var threads = Marshal.ReadInt32(p, 4);
            var nameLength = (ushort)Marshal.ReadInt16(p, 56);
            var nameBuffer = Marshal.ReadIntPtr(p, offNameBuffer);
            var pid = (int)(long)Marshal.ReadIntPtr(p, offPid);
            var raw = new RawProcess
            {
                Id = pid,
                ParentId = (int)(long)Marshal.ReadIntPtr(p, offParent),
                Name = nameBuffer != IntPtr.Zero && nameLength > 0
                    ? Marshal.PtrToStringUni(nameBuffer, nameLength / 2)
                    : pid == 0 ? "System Idle Process" : "System",
                CreateTime = Marshal.ReadInt64(p, 32),
                CpuTime = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                Threads = threads,
                Handles = Marshal.ReadInt32(p, offHandles),
                SessionId = Marshal.ReadInt32(p, offSession),
                WorkingSet = Size(p + offWorkingSet),
                PrivateBytes = Size(p + offPrivate),
                WriteBytes = (ulong)Marshal.ReadInt64(p, offWriteTransfer),
            };

            // Suspended: every thread waits with a suspend reason (state 5 = waiting; see IsSuspendWait).
            if (threads > 0 && pid > 4)
            {
                var all = true;
                for (var t = 0; t < threads && all; t++)
                {
                    var th = p + offThreads + t * threadSize;
                    var reason = Marshal.ReadInt32(th, offWaitReason);
                    all = Marshal.ReadInt32(th, offThreadState) == 5 && IsSuspendWait(reason);
                }

                raw.Suspended = all;
            }

            list.Add(raw);
            if (next == 0)
            {
                break;
            }

            offset += next;
        }

        return list;
    }

    /// <summary>KWAIT_REASON values of a suspended thread: Suspended (5) and WrSuspended (12). WrKernel (26) is not one.</summary>
    public static bool IsSuspendWait(int reason) => reason is 5 or 12;

    public const int SystemPerformanceInformation = 2;

    /// <summary>
    /// Commit and kernel pool sizes from SYSTEM_PERFORMANCE_INFORMATION (pages): cheap, unlike GetPerformanceInfo, which
    /// counts every handle in the system on each call. Offsets: available pages 44, committed 48, paged pool 112,
    /// non-paged pool 116 (the layout is the same in 32-bit and 64-bit processes). Null when it cannot be read.
    /// </summary>
    public static (ulong CommittedPages, ulong PagedPoolPages, ulong NonPagedPoolPages)? ReadPerformance()
    {
        const int size = 1024;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQuerySystemInformation(SystemPerformanceInformation, buffer, size, out var length) != 0 || length < 120)
            {
                return null;
            }

            return ((uint)Marshal.ReadInt32(buffer, 48), (uint)Marshal.ReadInt32(buffer, 112), (uint)Marshal.ReadInt32(buffer, 116));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>A Windows error as text, for NTSTATUS codes too.</summary>
    public static string StatusText(uint status)
    {
        return status switch
        {
            0xC0000061 => "the privilege it needs is not held (run as Administrator)",
            0xC0000022 => "access denied (run as Administrator)",
            0xC0000003 or 0xC0000002 => "not supported on this version of Windows",
            _ => $"{new System.ComponentModel.Win32Exception(RtlNtStatusToDosError(status)).Message} (0x{status:X8})",
        };
    }
}
