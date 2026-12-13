using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using static Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryNative;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>How a program is started again: its file, its arguments, its folder, and whether it must run without
/// administrator rights while Winhance has them.</summary>
internal sealed record RestartPlan(string Path, string Arguments, string Folder, bool WithoutAdminRights);

/// <summary>
/// Restart for the Memory Cleaner (plan G10, the user's click after a confirmation): ends a program and starts it
/// again exactly as it ran, its command line, its folder and its rights. Everything needed is read before the program
/// is ended; when something cannot be read, nothing is ended. Winhance runs as administrator, so a program that ran
/// without those rights is started with the rights of the desktop (Explorer's), never elevated.
/// </summary>
internal sealed class ProgramRestarter
{
    private readonly Func<RestartPlan, int> _start;
    private readonly Func<int, string?> _commandLine;

    /// <param name="start">Starts a program and returns its process ID (tests record the plan instead).</param>
    /// <param name="commandLine">Reads a process's command line (tests may replace it).</param>
    public ProgramRestarter(Func<RestartPlan, int>? start = null, Func<int, string?>? commandLine = null)
    {
        _start = start ?? Start;
        _commandLine = commandLine ?? ProcessParameters.CommandLine;
    }

    public async Task<ProcessActionResult> RestartAsync(int pid, long createTime, CancellationToken ct)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return new ProcessActionResult(false, "Not restarted: Windows itself and Winhance are never restarted here");
        }

        var name = SafeName(pid);
        if (name == null)
        {
            return new ProcessActionResult(true, $"Process {pid} has already ended") { AlreadyGone = true };
        }

        if (MemoryCleanerService.ProtectedReason(name, false, MemoryCleanerService.IsWindowsProtected(pid)) is { } why)
        {
            return new ProcessActionResult(false, $"{name} was not restarted: {why}");
        }

        var h = OpenProcess(ProcessTerminate | Synchronize | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return new ProcessActionResult(false, $"{name} could not be opened: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        }

        try
        {
            if (!SameProcess(h, createTime))
            {
                return new ProcessActionResult(true, $"{name} has already ended; its process ID now belongs to another program, which was left alone") { AlreadyGone = true };
            }

            if (IsProcessCritical(h, out var critical) && critical)
            {
                return new ProcessActionResult(false, $"{name} was not restarted: Windows marks it critical");
            }

            var (plan, refusal) = Plan(h, pid);
            if (plan == null)
            {
                return new ProcessActionResult(false, $"{name} was not restarted: {refusal}");
            }

            ct.ThrowIfCancellationRequested();
            var memory = GetProcessMemoryInfo(h, out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) ? (ulong)counters.PagefileUsage : 0;
            if (!TerminateProcess(h, 1))
            {
                return new ProcessActionResult(false, $"{name} could not be ended: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            }

            if (WaitForSingleObject(h, 5000) != 0)
            {
                return new ProcessActionResult(false, $"{name} did not end within 5 seconds; it was not started again");
            }

            try
            {
                var started = await Task.Run(() => _start(plan), CancellationToken.None).ConfigureAwait(false);
                return new ProcessActionResult(true, $"Restarted {name} (new process {started})", memory);
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                return new ProcessActionResult(false, $"{name} was ended but could not be started again: {ex.Message}. Start it yourself from {plan.Path}", memory);
            }
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>Everything needed to start it again, or null with the reason.</summary>
    private (RestartPlan? Plan, string Why) Plan(IntPtr h, int pid)
    {
        var sb = new StringBuilder(1024);
        var len = (uint)sb.Capacity;
        if (!QueryFullProcessImageName(h, 0, sb, ref len))
        {
            return (null, "its program file is not known");
        }

        var path = sb.ToString();
        if (_commandLine(pid) is not { } commandLine)
        {
            return (null, "its command line could not be read, so it could not come back as it was");
        }

        var folder = ProcessParameters.WorkingFolder(pid);
        if (folder == null || !Directory.Exists(folder))
        {
            folder = System.IO.Path.GetDirectoryName(path);
        }

        if (folder == null || !Directory.Exists(folder))
        {
            return (null, "the folder it runs in could not be read");
        }

        if (!ProcessIdToSessionId(pid, out var session) || !ProcessIdToSessionId(Environment.ProcessId, out var own) || session != own)
        {
            return (null, "it runs outside this sign-in (a service or another user)");
        }

        if (Elevated(h) is not { } elevated)
        {
            return (null, "its rights could not be read");
        }

        var ours = Environment.IsPrivilegedProcess;
        if (elevated && !ours)
        {
            return (null, "it runs as administrator and Winhance does not, so it could not come back with the same rights");
        }

        var lower = ours && !elevated;
        if (lower && !CanUseDesktopRights())
        {
            return (null, "the desktop's rights (Explorer's) could not be used, so it could not be started again without administrator rights");
        }

        return (new RestartPlan(path, ProcessParameters.ArgumentsOf(commandLine), folder, lower), string.Empty);
    }

    private static string? SafeName(int pid)
    {
        try
        {
            return ReadProcesses().FirstOrDefault(p => p.Id == pid)?.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Starts the program as planned and returns its process ID.</summary>
    private static int Start(RestartPlan plan)
    {
        if (!plan.WithoutAdminRights)
        {
            var info = new ProcessStartInfo(plan.Path, plan.Arguments) { UseShellExecute = false, WorkingDirectory = plan.Folder };
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows did not start it");
            return process.Id;
        }

        return StartWithDesktopRights(plan);
    }

    /// <summary>The process of the desktop shell (Explorer), whose rights a program started for the user gets.</summary>
    private static int ShellProcessId()
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero)
        {
            return 0;
        }

        GetWindowThreadProcessId(shell, out var pid);
        return pid;
    }

    /// <summary>Whether Explorer's token can be copied (checked before anything is ended).</summary>
    private static bool CanUseDesktopRights()
    {
        var shellPid = ShellProcessId();
        if (shellPid == 0)
        {
            return false;
        }

        var shell = OpenProcess(ProcessQueryLimitedInformation, false, shellPid);
        if (shell == IntPtr.Zero)
        {
            return false;
        }

        IntPtr token = IntPtr.Zero, primary = IntPtr.Zero;
        try
        {
            const uint access = TokenQuery | TokenDuplicate | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId;
            return OpenProcessToken(shell, TokenDuplicate, out token)
                && DuplicateTokenEx(token, access, IntPtr.Zero, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out primary);
        }
        finally
        {
            if (primary != IntPtr.Zero)
            {
                CloseHandle(primary);
            }

            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }

            CloseHandle(shell);
        }
    }

    /// <summary>Starts the program with a copy of Explorer's token: the user's own rights, not Winhance's.</summary>
    private static int StartWithDesktopRights(RestartPlan plan)
    {
        var shellPid = ShellProcessId();
        var shell = OpenProcess(ProcessQueryLimitedInformation, false, shellPid);
        if (shell == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        IntPtr token = IntPtr.Zero, primary = IntPtr.Zero, environment = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(shell, TokenDuplicate, out token))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            const uint access = TokenQuery | TokenDuplicate | TokenAssignPrimary | TokenAdjustDefault | TokenAdjustSessionId;
            if (!DuplicateTokenEx(token, access, IntPtr.Zero, 2 /* SecurityImpersonation */, 1 /* TokenPrimary */, out primary))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            if (!CreateEnvironmentBlock(out environment, primary, false))
            {
                environment = IntPtr.Zero;
            }

            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
            var commandLine = new StringBuilder($"\"{plan.Path}\"" + (plan.Arguments.Length > 0 ? " " + plan.Arguments : string.Empty));
            var flags = environment != IntPtr.Zero ? CreateUnicodeEnvironment : 0u;
            if (!CreateProcessWithTokenW(primary, 0, plan.Path, commandLine, flags, environment, plan.Folder, ref startup, out var info))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            CloseHandle(info.Thread);
            CloseHandle(info.Process);
            return info.ProcessId;
        }
        finally
        {
            if (environment != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(environment);
            }

            if (primary != IntPtr.Zero)
            {
                CloseHandle(primary);
            }

            if (token != IntPtr.Zero)
            {
                CloseHandle(token);
            }

            CloseHandle(shell);
        }
    }

    /// <summary>Whether the process runs elevated, or null when its token cannot be read.</summary>
    private static bool? Elevated(IntPtr h)
    {
        if (!OpenProcessToken(h, TokenQuery, out var token))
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

    private const uint TokenAssignPrimary = 0x0001;
    private const uint TokenDuplicate = 0x0002;
    private const uint TokenQuery = 0x0008;
    private const uint TokenAdjustDefault = 0x0080;
    private const uint TokenAdjustSessionId = 0x0100;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X;
        public int Y;
        public int XSize;
        public int YSize;
        public int XCountChars;
        public int YCountChars;
        public int FillAttribute;
        public int Flags;
        public short ShowWindow;
        public short Reserved2;
        public IntPtr Reserved2Pointer;
        public IntPtr StdInput;
        public IntPtr StdOutput;
        public IntPtr StdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ProcessIdToSessionId(int processId, out int sessionId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int information, int length, out int returnLength);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr attributes, int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithTokenW(
        IntPtr token, uint logonFlags, string? applicationName, StringBuilder commandLine, uint creationFlags,
        IntPtr environment, string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, [MarshalAs(UnmanagedType.Bool)] bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);
}
