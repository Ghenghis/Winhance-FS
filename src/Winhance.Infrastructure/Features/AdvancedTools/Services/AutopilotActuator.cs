using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using static Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryNative;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>What a process looks like before Autopilot touches it.</summary>
internal sealed record AutopilotProcessLook(uint Priority, bool Efficiency, ulong WorkingSet);

/// <summary>What an action (or its undo) did, with the values before and after.</summary>
internal sealed record AutopilotStepResult(bool Ok, string Message)
{
    public uint PriorityBefore { get; init; }

    public uint PriorityAfter { get; init; }

    public bool EfficiencyBefore { get; init; }

    public bool EfficiencyAfter { get; init; }

    public ulong MemoryBefore { get; init; }

    public ulong MemoryAfter { get; init; }

    /// <summary>It failed half way and left a change behind that Undo takes back (Efficiency mode still on).</summary>
    public bool PartlyDone { get; init; }
}

/// <summary>The process operations Autopilot uses (the engine's tests replace them).</summary>
internal interface IAutopilotActuator
{
    /// <summary>Priority, Efficiency mode and memory in RAM, or null when the process is gone or cannot be read.</summary>
    AutopilotProcessLook? Look(int pid, long createTime);

    /// <summary>The ID of the process that owns the window in front (0 when none).</summary>
    int ForegroundProcessId();

    /// <summary>The file name of a process ("chrome.exe"), or null when it cannot be read.</summary>
    string? ProcessName(int pid);

    AutopilotStepResult Trim(int pid, long createTime);

    AutopilotStepResult SetEfficiency(int pid, long createTime);

    AutopilotStepResult LowerPriority(int pid, long createTime);

    /// <summary>Puts priority and Efficiency mode back as they were, unless something else changed them since.</summary>
    AutopilotStepResult Restore(int pid, long createTime, AutopilotActionKind action, uint priorityBefore, bool efficiencyBefore);

    Task<AutopilotStepResult> RestartAsync(int pid, long createTime, CancellationToken ct);
}

/// <summary>
/// Autopilot's process operations on the real system (plan G5, G7). Every operation opens the process and checks on
/// that handle that it is the same process (IDs are reused), not marked critical and not protected by Windows; it
/// never touches Winhance itself. Efficiency mode is what Task Manager sets: power throttling and Idle priority.
/// </summary>
internal sealed class AutopilotActuator : IAutopilotActuator
{
    public const uint BelowNormalPriorityClass = 0x4000;
    public const uint AboveNormalPriorityClass = 0x8000;
    public const uint HighPriorityClass = 0x80;
    public const uint RealtimePriorityClass = 0x100;

    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;
    private const int ProcessCommandLineInformation = 60;

    private readonly Func<string, string, string, int> _start;
    private readonly Func<int, string?> _commandLine;

    /// <param name="start">Starts a program file with its arguments in a working folder and returns the new process ID (tests record it).</param>
    /// <param name="commandLine">Reads a process's command line, null when it cannot be read (tests replace it).</param>
    public AutopilotActuator(Func<string, string, string, int>? start = null, Func<int, string?>? commandLine = null)
    {
        _start = start ?? StartProgram;
        _commandLine = commandLine ?? CommandLine;
    }

    /// <summary>Priority classes from lowest to highest (Windows' values are not in order).</summary>
    public static int Rank(uint priority) => priority switch
    {
        IdlePriorityClass => 0,
        BelowNormalPriorityClass => 1,
        NormalPriorityClass => 2,
        AboveNormalPriorityClass => 3,
        HighPriorityClass => 4,
        RealtimePriorityClass => 5,
        _ => 2,
    };

    public static string PriorityName(uint priority) => priority switch
    {
        IdlePriorityClass => "Low priority",
        BelowNormalPriorityClass => "Below normal priority",
        NormalPriorityClass => "Normal priority",
        AboveNormalPriorityClass => "Above normal priority",
        HighPriorityClass => "High priority",
        RealtimePriorityClass => "Realtime priority",
        _ => "Unknown priority",
    };

    public AutopilotProcessLook? Look(int pid, long createTime)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (!SameProcess(h, createTime))
            {
                return null;
            }

            var priority = GetPriorityClass(h);
            return priority == 0 ? null : new AutopilotProcessLook(priority, Throttled(h), WorkingSetOf(h));
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public int ForegroundProcessId()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
        {
            return 0;
        }

        GetWindowThreadProcessId(window, out var pid);
        return pid;
    }

    public string? ProcessName(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(1024);
            var len = (uint)sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref len) ? Path.GetFileName(sb.ToString()) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public AutopilotStepResult Trim(int pid, long createTime) => WithProcess(pid, createTime, ProcessSetQuota | ProcessQueryLimitedInformation, h =>
    {
        var before = WorkingSetOf(h);
        if (!EmptyWorkingSet(h))
        {
            return new AutopilotStepResult(false, $"Could not trim it: {Error()}") { MemoryBefore = before };
        }

        var after = WorkingSetOf(h);
        return new AutopilotStepResult(true, $"Trimmed {MemoryAdvisor.Format(before > after ? before - after : 0)}") { MemoryBefore = before, MemoryAfter = after };
    });

    public AutopilotStepResult SetEfficiency(int pid, long createTime) => WithProcess(pid, createTime, ProcessSetInformation | ProcessQueryLimitedInformation, h =>
    {
        var priority = GetPriorityClass(h);
        var throttled = Throttled(h);
        if (!Throttle(h, true))
        {
            return new AutopilotStepResult(false, $"Could not turn on Efficiency mode: {Error()}") { PriorityBefore = priority, EfficiencyBefore = throttled };
        }

        if (!SetPriorityClass(h, IdlePriorityClass))
        {
            var error = Error();
            if (!Throttle(h, throttled)) // all or nothing
            {
                // The rollback failed too: say so, and keep it undoable so the user can take it back.
                return new AutopilotStepResult(false, $"Could not lower its priority: {error}. Efficiency mode is still on; Undo turns it off")
                {
                    PriorityBefore = priority,
                    EfficiencyBefore = throttled,
                    PriorityAfter = GetPriorityClass(h),
                    EfficiencyAfter = true,
                    PartlyDone = true,
                };
            }

            return new AutopilotStepResult(false, $"Could not lower its priority: {error}") { PriorityBefore = priority, EfficiencyBefore = throttled };
        }

        return new AutopilotStepResult(true, "Efficiency mode on")
        {
            PriorityBefore = priority,
            EfficiencyBefore = throttled,
            PriorityAfter = GetPriorityClass(h),
            EfficiencyAfter = Throttled(h),
        };
    });

    public AutopilotStepResult LowerPriority(int pid, long createTime) => WithProcess(pid, createTime, ProcessSetInformation | ProcessQueryLimitedInformation, h =>
    {
        var priority = GetPriorityClass(h);
        if (!SetPriorityClass(h, BelowNormalPriorityClass))
        {
            return new AutopilotStepResult(false, $"Could not lower its priority: {Error()}") { PriorityBefore = priority };
        }

        return new AutopilotStepResult(true, "Priority lowered to Below normal") { PriorityBefore = priority, PriorityAfter = GetPriorityClass(h) };
    });

    public AutopilotStepResult Restore(int pid, long createTime, AutopilotActionKind action, uint priorityBefore, bool efficiencyBefore)
    {
        var h = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return error == 87
                ? new AutopilotStepResult(true, "The program has ended; nothing to undo")
                : new AutopilotStepResult(false, $"Could not open it: {new Win32Exception(error).Message}");
        }

        try
        {
            if (!SameProcess(h, createTime))
            {
                return new AutopilotStepResult(true, "The program has ended; nothing to undo");
            }

            var priority = GetPriorityClass(h);
            if (priority == 0)
            {
                // Not known is not "changed by someone else": nothing is touched and Undo stays to try again.
                return new AutopilotStepResult(false, $"Could not read its priority: {Error()}. Nothing was changed; try Undo again");
            }

            var throttled = Throttled(h);
            var restored = new List<string>();
            var leftAlone = new List<string>();
            if (action == AutopilotActionKind.EfficiencyMode && !efficiencyBefore)
            {
                if (!throttled)
                {
                    leftAlone.Add("Efficiency mode was already off");
                }
                else if (!Throttle(h, false))
                {
                    return new AutopilotStepResult(false, $"Could not turn off Efficiency mode: {Error()}");
                }
                else
                {
                    restored.Add("Efficiency mode off");
                }
            }

            // Autopilot set Idle (Efficiency mode) or Below normal; a different priority now was set by someone else.
            var set = action == AutopilotActionKind.EfficiencyMode ? IdlePriorityClass : BelowNormalPriorityClass;
            if (priority != set)
            {
                leftAlone.Add($"its priority was changed since ({PriorityName(priority)}) and was left as it is");
            }
            else if (priority != priorityBefore)
            {
                if (!SetPriorityClass(h, priorityBefore))
                {
                    return new AutopilotStepResult(false, $"Could not restore its priority: {Error()}");
                }

                restored.Add(PriorityName(priorityBefore) + " again");
            }

            var text = restored.Count > 0 ? "Restored: " + string.Join(", ", restored) : "Nothing to restore";
            if (leftAlone.Count > 0)
            {
                text += "; " + string.Join("; ", leftAlone);
            }

            return new AutopilotStepResult(true, text)
            {
                PriorityBefore = priority,
                EfficiencyBefore = throttled,
                PriorityAfter = GetPriorityClass(h),
                EfficiencyAfter = Throttled(h),
            };
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public async Task<AutopilotStepResult> RestartAsync(int pid, long createTime, CancellationToken ct)
    {
        string path;
        string arguments;
        string folder;
        var h = OpenProcess(ProcessTerminate | Synchronize | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return new AutopilotStepResult(false, $"Could not open it: {Error()}");
        }

        try
        {
            if (Refusal(h, pid, createTime) is { } refused)
            {
                return refused;
            }

            var sb = new StringBuilder(1024);
            var len = (uint)sb.Capacity;
            if (!QueryFullProcessImageName(h, 0, sb, ref len))
            {
                return new AutopilotStepResult(false, "Not restarted: its program file is not known");
            }

            path = sb.ToString();

            // Started again exactly as it was, or not ended at all: without its command line or its working folder
            // it could come back without its settings or open other files.
            if (_commandLine(pid) is not { } commandLine)
            {
                return new AutopilotStepResult(false, "Not restarted: its command line could not be read");
            }

            arguments = ArgumentsOf(commandLine);
            if (WorkingFolder(pid) is not { } workingFolder || !Directory.Exists(workingFolder))
            {
                return new AutopilotStepResult(false, "Not restarted: the folder it runs in could not be read");
            }

            folder = workingFolder;
            if (!ProcessIdToSessionId(pid, out var session) || !ProcessIdToSessionId(Environment.ProcessId, out var own) || session != own)
            {
                return new AutopilotStepResult(false, "Not restarted: it runs outside this sign-in (a service or another user)");
            }

            if (Elevated(h) is not { } elevated || elevated != Environment.IsPrivilegedProcess)
            {
                return new AutopilotStepResult(false, "Not restarted: it runs with different rights than Winhance, so it would come back with the wrong ones");
            }

            if (HasVisibleWindow(pid))
            {
                return new AutopilotStepResult(false, "Not restarted: it has a window open, where unsaved work could be lost");
            }

            // Last point to stop: once it is ended, it is always started again (that attempt is short and bounded).
            if (ct.IsCancellationRequested)
            {
                return new AutopilotStepResult(false, "Not restarted: Winhance is stopping");
            }

            var memory = WorkingSetOf(h);
            if (!TerminateProcess(h, 1))
            {
                return new AutopilotStepResult(false, $"Could not end it: {Error()}");
            }

            if (WaitForSingleObject(h, 5000) != 0)
            {
                return new AutopilotStepResult(false, "It did not end within 5 seconds") { MemoryBefore = memory };
            }

            try
            {
                var started = await Task.Run(() => _start(path, arguments, folder), CancellationToken.None).ConfigureAwait(false);
                return new AutopilotStepResult(true, $"Restarted (new process {started})") { MemoryBefore = memory };
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return new AutopilotStepResult(false, $"It was ended but could not be started again: {ex.Message}. Start it yourself from {path}") { MemoryBefore = memory };
            }
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>The arguments of a command line: everything after the program (quoted or not) and its spaces.</summary>
    internal static string ArgumentsOf(string commandLine)
    {
        var s = commandLine.TrimStart();
        if (s.Length == 0)
        {
            return string.Empty;
        }

        int end;
        if (s[0] == '"')
        {
            end = s.IndexOf('"', 1);
            end = end < 0 ? s.Length : end + 1;
        }
        else
        {
            end = s.IndexOfAny(new[] { ' ', '\t' });
            end = end < 0 ? s.Length : end;
        }

        return s[end..].Trim();
    }

    /// <summary>The command line a process was started with, or null when it cannot be read.</summary>
    internal static string? CommandLine(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var size = 4096;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    var status = NtQueryInformationProcess(h, ProcessCommandLineInformation, buffer, size, out var needed);
                    if (status == StatusInfoLengthMismatch || status == StatusBufferTooSmall || status == 0x80000005 /* buffer overflow */)
                    {
                        size = Math.Max(needed, size * 2);
                        continue;
                    }

                    if (status != 0)
                    {
                        return null;
                    }

                    var length = (ushort)Marshal.ReadInt16(buffer);
                    var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                    return text == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(text, length / 2);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static int StartProgram(string path, string arguments, string folder)
    {
        var info = new ProcessStartInfo(path, arguments)
        {
            UseShellExecute = false,
            WorkingDirectory = folder,
        };
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows did not start it");
        return process.Id;
    }

    /// <summary>Opens the process, refuses what Autopilot never touches, and runs the operation on the handle.</summary>
    private static AutopilotStepResult WithProcess(int pid, long createTime, uint access, Func<IntPtr, AutopilotStepResult> operation)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return new AutopilotStepResult(false, "Left alone: Windows itself or Winhance");
        }

        var h = OpenProcess(access, false, pid);
        if (h == IntPtr.Zero)
        {
            return new AutopilotStepResult(false, $"Could not open it: {Error()}");
        }

        try
        {
            return Refusal(h, pid, createTime) ?? operation(h);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static AutopilotStepResult? Refusal(IntPtr h, int pid, long createTime)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return new AutopilotStepResult(false, "Left alone: Windows itself or Winhance");
        }

        if (!SameProcess(h, createTime))
        {
            return new AutopilotStepResult(false, $"Left alone: {MemoryCleanerService.Replaced}");
        }

        if (IsProcessCritical(h, out var critical) && critical)
        {
            return new AutopilotStepResult(false, "Left alone: Windows marks it critical");
        }

        if (GetProcessInformation(h, ProcessProtectionLevelInfo, out var level, sizeof(uint)) && level != ProtectionLevelNone)
        {
            return new AutopilotStepResult(false, "Left alone: Windows protects it");
        }

        return null;
    }

    private static bool Throttled(IntPtr h)
    {
        var state = new PowerThrottlingState { Version = 1 };
        return GetProcessInformation(h, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>())
            && (state.ControlMask & ThrottleExecutionSpeed) != 0 && (state.StateMask & ThrottleExecutionSpeed) != 0;
    }

    private static bool Throttle(IntPtr h, bool on)
    {
        var state = new PowerThrottlingState
        {
            Version = 1,
            ControlMask = on ? ThrottleExecutionSpeed : 0,
            StateMask = on ? ThrottleExecutionSpeed : 0,
        };
        return SetProcessInformation(h, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>());
    }

    private static ulong WorkingSetOf(IntPtr h) =>
        GetProcessMemoryInfo(h, out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) ? (ulong)counters.WorkingSetSize : 0;

    /// <summary>Whether the process runs elevated, or null when its token cannot be read.</summary>
    private static bool? Elevated(IntPtr h)
    {
        if (!OpenProcessToken(h, 0x0008 /* TOKEN_QUERY */, out var token))
        {
            return null;
        }

        try
        {
            return GetTokenInformation(token, 20 /* TokenElevation */, out var elevated, sizeof(int), out _) ? elevated != 0 : null;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>
    /// The working folder of a process (its current directory, read from its process parameters), or null when it
    /// cannot be read: another bitness than Winhance, no access, or it is gone.
    /// </summary>
    internal static string? WorkingFolder(int pid)
    {
        var h = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            // The layout read here is Winhance's own; a 32-bit program under 64-bit Windows (or the other way) differs.
            if (!IsWow64Process(h, out var wow) || !IsWow64Process(GetCurrentProcess(), out var ownWow) || wow != ownWow)
            {
                return null;
            }

            var info = new IntPtr[6]; // PROCESS_BASIC_INFORMATION: ExitStatus, PebBaseAddress, ...
            if (NtQueryInformationProcess(h, 0 /* ProcessBasicInformation */, info, IntPtr.Size * info.Length, out _) != 0 || info[1] == IntPtr.Zero)
            {
                return null;
            }

            var is64 = IntPtr.Size == 8;
            if (ReadPointer(h, info[1] + (is64 ? 0x20 : 0x10)) is not { } parameters || parameters == IntPtr.Zero)
            {
                return null; // PEB.ProcessParameters
            }

            // RTL_USER_PROCESS_PARAMETERS.CurrentDirectory.DosPath: a UNICODE_STRING (length, then its buffer).
            var dosPath = parameters + (is64 ? 0x38 : 0x24);
            var lengthBytes = new byte[2];
            if (!ReadProcessMemory(h, dosPath, lengthBytes, 2, out _) || ReadPointer(h, dosPath + IntPtr.Size) is not { } buffer || buffer == IntPtr.Zero)
            {
                return null;
            }

            var length = BitConverter.ToUInt16(lengthBytes, 0);
            if (length == 0)
            {
                return null;
            }

            var text = new byte[length];
            return ReadProcessMemory(h, buffer, text, length, out _) ? Encoding.Unicode.GetString(text) : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static IntPtr? ReadPointer(IntPtr process, IntPtr address)
    {
        var bytes = new byte[IntPtr.Size];
        if (!ReadProcessMemory(process, address, bytes, bytes.Length, out _))
        {
            return null;
        }

        return IntPtr.Size == 8 ? new IntPtr(BitConverter.ToInt64(bytes, 0)) : new IntPtr(BitConverter.ToInt32(bytes, 0));
    }

    /// <summary>
    /// Whether a window keeps a process from being restarted: any visible window with a size that the window manager
    /// does not hide, owned dialogs included (an open dialog may hold unsaved work, even when the program has no
    /// window in the app switcher).
    /// </summary>
    internal static bool BlocksRestart(IntPtr window)
    {
        if (!IsWindowVisible(window))
        {
            return false;
        }

        if (DwmGetWindowAttribute(window, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0)
        {
            return false;
        }

        return GetWindowRect(window, out var r) && r.Right > r.Left && r.Bottom > r.Top;
    }

    private static bool HasVisibleWindow(int pid)
    {
        var found = false;
        EnumWindowsProc callback = (hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner == pid && BlocksRestart(hwnd))
            {
                found = true;
                return false;
            }

            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return found;
    }

    private static string Error() => new Win32Exception(Marshal.GetLastWin32Error()).Message;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(int processId, out int sessionId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int information, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryInformationProcess(IntPtr process, int infoClass, IntPtr buffer, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryInformationProcess(IntPtr process, int infoClass, [Out] IntPtr[] buffer, int length, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, [Out] byte[] buffer, int size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);
}
