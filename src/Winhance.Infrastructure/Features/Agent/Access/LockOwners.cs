using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Who holds some files.</summary>
/// <param name="Complete">False when Windows could not say.</param>
internal sealed record LockLook(IReadOnlyList<LockOwner> Owners, bool Complete);

/// <summary>Finds the programs that have files open (agent contract WF-12; a fake in some tests).</summary>
internal interface ILockOwners
{
    /// <summary>The programs holding any of these files now. Nothing else is looked at.</summary>
    LockLook Of(IReadOnlyList<string> files, CancellationToken cancellationToken = default);

    /// <summary>When the program with this number started; null when none runs with it, or Windows does not say.</summary>
    long? StartOf(int processId);
}

/// <summary>The files a lock on an item can be about.</summary>
internal static class LockScope
{
    public const int MaxItems = 500;

    /// <summary>The file itself, or the files in a folder, nearest first; links are not followed.</summary>
    /// <returns>The folders below it too, and whether that is all of them.</returns>
    public static (IReadOnlyList<string> Files, IReadOnlyList<string> Folders, bool Complete) Of(string path, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(path))
        {
            return (new[] { path }, Array.Empty<string>(), true);
        }

        var options = new EnumerationOptions { AttributesToSkip = 0 };
        var files = new List<string>();
        var folders = new List<string>();
        var pending = new Queue<string>();
        pending.Enqueue(path);
        while (pending.TryDequeue(out var folder))
        {
            try
            {
                foreach (var item in new DirectoryInfo(ExactPath.ForNative(folder)).EnumerateFileSystemInfos("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (files.Count + folders.Count >= MaxItems)
                    {
                        return (files, folders, false);
                    }

                    var name = Path.Combine(folder, item.Name);
                    if (!item.Attributes.HasFlag(FileAttributes.Directory))
                    {
                        files.Add(name);
                    }
                    else if (!ExactPath.IsLink(item))
                    {
                        folders.Add(name);
                        pending.Enqueue(name);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Gone or unreadable: the other folders still count.
            }
        }

        return (files, folders, true);
    }
}

/// <summary>Asks the Windows Restart Manager (see <see cref="ILockOwners"/>). It is only asked who holds the files, never to shut anything down.</summary>
internal sealed partial class LockOwners : ILockOwners
{
    private const int MoreData = 234;

    /// <summary>Most questions asked to work out which program holds which file of a folder.</summary>
    private const int MaxQuestions = 64;

    public LockLook Of(IReadOnlyList<string> files, CancellationToken cancellationToken = default)
    {
        if (files.Count == 0)
        {
            return new LockLook(Array.Empty<LockOwner>(), true);
        }

        if (Ask(files) is not { } found)
        {
            return new LockLook(Array.Empty<LockOwner>(), false);
        }

        var held = found.ToDictionary(p => (p.Process.ProcessId, p.Started), _ => new List<string>());
        if (found.Count > 0)
        {
            var questions = MaxQuestions;
            Narrow(files, found, held, ref questions, cancellationToken);
        }

        return new LockLook(found.Select(p => Describe(p) with { Files = held[(p.Process.ProcessId, p.Started)] }).ToList(), true);
    }

    public long? StartOf(int processId)
    {
        var process = MemoryNative.OpenProcess(MemoryNative.ProcessQueryLimitedInformation, false, processId);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            // An ended program is still listed while something holds on to it; it then has an end time.
            return MemoryNative.GetProcessTimes(process, out var started, out var ended, out _, out _) && ended == 0 ? started : null;
        }
        finally
        {
            MemoryNative.CloseHandle(process);
        }
    }

    /// <summary>Whether a window title shows unsaved work: the star or dot editors put there.</summary>
    internal static bool ShowsUnsaved(string title) => title.TrimStart() is { Length: > 0 } t && (t[0] is '*' or '●' or '•' || StarPattern().IsMatch(t));

    /// <summary>Halves the files until each program's own are known, or the questions run out.</summary>
    private static void Narrow(IReadOnlyList<string> files, IReadOnlyList<RmProcessInfo> holders, Dictionary<(int, long), List<string>> held, ref int questions, CancellationToken cancellationToken)
    {
        if (files.Count == 1)
        {
            foreach (var holder in holders)
            {
                if (held.TryGetValue((holder.Process.ProcessId, holder.Started), out var list))
                {
                    list.Add(files[0]);
                }
            }

            return;
        }

        var half = files.Count / 2;
        foreach (var part in new[] { files.Take(half).ToList(), files.Skip(half).ToList() })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (questions-- <= 0)
            {
                return;
            }

            if (Ask(part) is { Count: > 0 } some)
            {
                Narrow(part, some, held, ref questions, cancellationToken);
            }
        }
    }

    private static IReadOnlyList<RmProcessInfo>? Ask(IReadOnlyList<string> files)
    {
        if (RmStartSession(out var session, 0, new StringBuilder(33)) != 0)
        {
            return null;
        }

        try
        {
            if (RmRegisterResources(session, (uint)files.Count, files.Select(ExactPath.ForNative).ToArray(), 0, IntPtr.Zero, 0, null) != 0)
            {
                return null;
            }

            uint room = 16;
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var processes = new RmProcessInfo[room];
                var count = room;
                uint reasons = 0;
                var result = RmGetList(session, out var needed, ref count, processes, ref reasons);
                if (result == 0)
                {
                    return processes.Take((int)count).DistinctBy(p => (p.Process.ProcessId, p.Started)).ToList();
                }

                if (result != MoreData)
                {
                    return null;
                }

                room = needed + 8; // programs come and go between two questions
            }

            return null;
        }
        finally
        {
            RmEndSession(session);
        }
    }

    private static LockOwner Describe(RmProcessInfo info)
    {
        var pid = info.Process.ProcessId;
        var program = ProgramOf(pid);
        var own = pid == Environment.ProcessId;
        var windows = own ? Array.Empty<string>() : Titles(pid);
        var kind = own ? LockOwnerKind.System : info.ApplicationType switch
        {
            1 or 2 when windows.Count > 0 => LockOwnerKind.App,
            3 => LockOwnerKind.Service,
            4 => LockOwnerKind.Explorer,
            5 => LockOwnerKind.Console,
            1000 => LockOwnerKind.System,
            _ => LockOwnerKind.Background,
        };
        var owner = new LockOwner(pid, info.Started, info.AppName is { Length: > 0 } name ? name : program ?? $"Process {pid}")
        {
            Program = program,
            Kind = kind,
            Service = info.ServiceShortName is { Length: > 0 } service ? service : null,
            SameUser = IsSameUser(pid),
            SameSession = info.Session == OwnSession,
            ShowsUnsavedWork = windows.Any(ShowsUnsaved),
        };
        var why = own ? "It is Winhance-FS itself. Wait until it is done."
            : kind switch
            {
                LockOwnerKind.System => "It is a part of Windows that has to keep running.",
                LockOwnerKind.Explorer => "It is Windows Explorer. Close the window or preview that shows the file.",
                LockOwnerKind.Service => WhyNotRestart(owner.Service),
                _ when !owner.SameSession => "It runs for another user or in the background of Windows.",
                _ when owner.SameUser == false => "It runs under another account.",
                LockOwnerKind.Console => "It runs in a command window. End it there.",
                LockOwnerKind.Background => "It has no window to close. End it from its own menu or its icon by the clock.",
                _ => null,
            };
        return owner with { WhyNot = why, CanClose = why == null && kind == LockOwnerKind.App, CanRestart = why == null && kind == LockOwnerKind.Service };
    }

    private static readonly int OwnSession = System.Diagnostics.Process.GetCurrentProcess().SessionId;

    private static string? ProgramOf(int pid)
    {
        var process = MemoryNative.OpenProcess(MemoryNative.ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var size = 1024u;
            var name = new StringBuilder((int)size);
            return MemoryNative.QueryFullProcessImageName(process, 0, name, ref size) ? Path.GetFileName(name.ToString()) : null;
        }
        finally
        {
            MemoryNative.CloseHandle(process);
        }
    }

    private static bool? IsSameUser(int pid)
    {
        var process = MemoryNative.OpenProcess(MemoryNative.ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            if (!MemoryNative.OpenProcessToken(process, 0x8 /* TOKEN_QUERY */, out var token))
            {
                return null;
            }

            try
            {
                using var identity = new WindowsIdentity(token);
                using var own = WindowsIdentity.GetCurrent();
                return identity.User == own.User;
            }
            finally
            {
                MemoryNative.CloseHandle(token);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return null;
        }
        finally
        {
            MemoryNative.CloseHandle(process);
        }
    }

    /// <summary>The titles of a program's windows, to see whether it has any and shows unsaved work. They are never passed on.</summary>
    private static IReadOnlyList<string> Titles(int pid)
    {
        var titles = new List<string>();
        MemoryNative.EnumWindows(
            (window, _) =>
            {
                MemoryNative.GetWindowThreadProcessId(window, out var owner);
                if (owner == pid && MemoryNative.IsAppWindow(window))
                {
                    var text = new StringBuilder(512);
                    MemoryNative.GetWindowText(window, text, text.Capacity);
                    titles.Add(text.ToString());
                }

                return true;
            },
            IntPtr.Zero);
        return titles;
    }

    /// <summary>Why a service is not stopped and started again; null when it can be. Its state is read, nothing else.</summary>
    private static string? WhyNotRestart(string? service)
    {
        const string unknown = "Windows does not say whether this service can be restarted.";
        var manager = MemoryNative.OpenSCManager(null, null, 0x1 /* SC_MANAGER_CONNECT */);
        if (manager == IntPtr.Zero || service == null)
        {
            return unknown;
        }

        try
        {
            var handle = MemoryNative.OpenService(manager, service, 0x4 | 0x8 /* SERVICE_QUERY_STATUS, SERVICE_ENUMERATE_DEPENDENTS */);
            if (handle == IntPtr.Zero)
            {
                return unknown;
            }

            try
            {
                if (!MemoryNative.QueryServiceStatusEx(handle, 0, out var status, Marshal.SizeOf<MemoryNative.ServiceStatusProcess>(), out _))
                {
                    return unknown;
                }

                if ((status.ControlsAccepted & 0x1 /* SERVICE_ACCEPT_STOP */) == 0)
                {
                    return "This service does not let itself be stopped.";
                }

                EnumDependentServices(handle, 1 /* SERVICE_ACTIVE */, IntPtr.Zero, 0, out var needed, out _);
                return needed > 0 ? "Other running services depend on this service." : null;
            }
            finally
            {
                MemoryNative.CloseServiceHandle(handle);
            }
        }
        finally
        {
            MemoryNative.CloseServiceHandle(manager);
        }
    }

    [GeneratedRegex(@"\*(\s|$)")]
    private static partial Regex StarPattern();

    [StructLayout(LayoutKind.Sequential)]
    private struct RmUniqueProcess
    {
        public int ProcessId;
        public uint StartLow;
        public uint StartHigh;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public RmUniqueProcess Process;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string AppName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string ServiceShortName;

        public int ApplicationType;
        public uint AppStatus;
        public int Session;

        [MarshalAs(UnmanagedType.Bool)]
        public bool Restartable;

        public readonly long Started => ((long)Process.StartHigh << 32) | Process.StartLow;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder sessionKey);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint fileCount, string[] files, uint applicationCount, IntPtr applications, uint serviceCount, string[]? services);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcessInfo[] processes, ref uint rebootReasons);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, EntryPoint = "EnumDependentServicesW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDependentServices(IntPtr service, int state, IntPtr buffer, int size, out int needed, out int returned);
}
