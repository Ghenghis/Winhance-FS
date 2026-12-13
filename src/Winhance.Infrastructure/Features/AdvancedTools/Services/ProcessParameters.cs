using System;
using System.Runtime.InteropServices;
using System.Text;
using static Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryNative;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// How a process was started: its command line and its working folder, read from Windows (plan G10's Restart). Kept
/// apart from Autopilot's actuator so the Memory Cleaner (also compiled into the MCP server) does not need Autopilot.
/// </summary>
internal static class ProcessParameters
{
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessVmRead = 0x0010;
    private const int ProcessCommandLineInformation = 60;

    /// <summary>The arguments of a command line: everything after the program (quoted or not) and its spaces.</summary>
    public static string ArgumentsOf(string commandLine)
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
    public static string? CommandLine(int pid)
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

    /// <summary>
    /// The working folder of a process (its current directory, read from its process parameters), or null when it
    /// cannot be read: another bitness than Winhance, no access, or it is gone.
    /// </summary>
    public static string? WorkingFolder(int pid)
    {
        var h = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, pid);
        if (h == IntPtr.Zero)
        {
            return null;
        }

        try
        {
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
