using System;
using System.Collections.Generic;
using System.Diagnostics;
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
internal sealed record LockLook(IReadOnlyList<LockOwner> Owners, bool Complete)
{
    /// <summary>Gets a value indicating whether a program works in one of the folders (it is its current folder).</summary>
    public bool FolderInUse { get; init; }

    /// <summary>Gets what was not looked at, as a sentence; null when everything was.</summary>
    public string? Missed { get; init; }
}

/// <summary>Finds the programs that have files open (agent contract WF-12; a fake in some tests).</summary>
internal interface ILockOwners
{
    /// <summary>The programs holding any of these files now. Nothing else is looked at.</summary>
    /// <param name="whichFiles">How long it may take to work out which of the files each program holds; zero to leave that out.</param>
    LockLook Of(IReadOnlyList<string> files, TimeSpan whichFiles, CancellationToken cancellationToken = default);

    /// <summary>When the program with this number started; null when none runs with it, or Windows does not say.</summary>
    long? StartOf(int processId);
}

/// <summary>Looks for the programs that hold an item, or something in a folder.</summary>
internal static class LockScope
{
    /// <summary>Windows is asked about this many items at a time: a question takes about as long for one file as for thousands.</summary>
    internal const int PartSize = 5000;

    /// <summary>How long a folder is gone through. What was not reached by then is said.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(8);

    /// <summary>The programs holding the file, or a file in the folder, nearest first; links are not followed.</summary>
    /// <param name="whichFiles">How long it may take to work out which files each program holds; zero to leave that out.</param>
    /// <param name="inUse">Whether a program works in a folder; asked while no program is found by its files.</param>
    public static LockLook Look(ILockOwners owners, string path, TimeSpan patience, TimeSpan whichFiles, CancellationToken cancellationToken = default, Func<string, bool>? inUse = null)
    {
        if (!Directory.Exists(path))
        {
            return owners.Of(new[] { path }, whichFiles, cancellationToken);
        }

        var clock = Stopwatch.StartNew();
        var found = new Dictionary<(int, long), LockOwner>();
        var held = new List<IReadOnlyList<string>>();
        var files = new List<string>();
        var folders = new List<string>();
        var (looked, unreadable, complete, folderInUse) = (0, false, true, false);

        void Ask()
        {
            var look = owners.Of(files, TimeSpan.Zero, cancellationToken);
            complete &= look.Complete;
            looked += files.Count + folders.Count;
            Add(look);
            if (look.Owners.Count > 0)
            {
                held.Add(files);
            }

            folderInUse = folderInUse || (found.Count == 0 && inUse != null && folders.Exists(f => inUse(f)));
            files = new List<string>();
            folders = new List<string>();
        }

        void Add(LockLook look)
        {
            foreach (var owner in look.Owners)
            {
                var key = (owner.ProcessId, owner.Started);
                found[key] = found.TryGetValue(key, out var known) ? known with { Files = known.Files.Concat(owner.Files).ToList() } : owner;
            }
        }

        LockLook Result(string? missed)
        {
            var since = Stopwatch.StartNew();
            foreach (var part in held.TakeWhile(_ => since.Elapsed < whichFiles))
            {
                Add(owners.Of(part, whichFiles - since.Elapsed, cancellationToken));
            }

            return new LockLook(found.Values.ToList(), complete) { FolderInUse = folderInUse, Missed = missed };
        }

        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        var pending = new Queue<string>();
        pending.Enqueue(path);
        while (pending.TryDequeue(out var folder))
        {
            try
            {
                foreach (var item in new DirectoryInfo(ExactPath.ForNative(folder)).EnumerateFileSystemInfos("*", options))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (files.Count + folders.Count >= PartSize)
                    {
                        Ask();
                    }

                    if (clock.Elapsed >= patience)
                    {
                        Ask();
                        return Result($"Only the first {looked:N0} items of the folder were looked at. A file open further in does not show here.");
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
            catch (DirectoryNotFoundException)
            {
                // Gone meanwhile: nothing in it can be open.
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                unreadable = true; // the other folders still count
            }
        }

        Ask();
        return Result(unreadable ? "A folder in it does not let itself be listed, so a file open in there does not show here." : null);
    }
}

/// <summary>Asks the Windows Restart Manager (see <see cref="ILockOwners"/>). It is only asked who holds the files, never to shut anything down.</summary>
internal sealed partial class LockOwners : ILockOwners
{
    private const int MoreData = 234;

    public LockLook Of(IReadOnlyList<string> files, TimeSpan whichFiles, CancellationToken cancellationToken = default)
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
        if (found.Count > 0 && whichFiles > TimeSpan.Zero)
        {
            Narrow(files, found, held, whichFiles, Stopwatch.StartNew(), cancellationToken);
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

    /// <summary>Halves the files until each program's own are known, or the time is up.</summary>
    private static void Narrow(IReadOnlyList<string> files, IReadOnlyList<RmProcessInfo> holders, Dictionary<(int, long), List<string>> held, TimeSpan patience, Stopwatch clock, CancellationToken cancellationToken)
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

        IReadOnlyList<RmProcessInfo>? before = null;
        foreach (var part in new[] { files.Take(files.Count / 2).ToList(), files.Skip(files.Count / 2).ToList() })
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (clock.Elapsed >= patience)
            {
                return;
            }

            // When nobody holds the first half, it is all in the second: no need to ask.
            before = before is { Count: 0 } ? holders : Ask(part);
            if (before is { Count: > 0 })
            {
                Narrow(part, before, held, patience, clock, cancellationToken);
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
        var windows = own ? Array.Empty<string>() : WindowsOf(pid).Select(Title).ToArray();
        var kind = own ? LockOwnerKind.System : info.ApplicationType switch
        {
            1 or 2 when windows.Length > 0 => LockOwnerKind.App,
            3 => LockOwnerKind.Service,
            4 => LockOwnerKind.Explorer,
            5 => LockOwnerKind.Console,
            1000 => LockOwnerKind.System,
            _ => LockOwnerKind.Background,
        };
        var owner = new LockOwner(pid, info.Started, info.AppName is { Length: > 0 } name ? OutsideText.Short(name) : program ?? $"Process {pid}")
        {
            Program = program,
            Kind = kind,
            Service = info.ServiceShortName is { Length: > 0 } service ? service : null,
            SameUser = IsSameUser(pid),
            SameSession = info.Session == OwnSession,
            Windows = windows.Length,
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

    /// <summary>The windows a program shows the user: each of them is asked when the program is asked to close.</summary>
    internal static IReadOnlyList<IntPtr> WindowsOf(int pid)
    {
        var windows = new List<IntPtr>();
        MemoryNative.EnumWindows(
            (window, _) =>
            {
                MemoryNative.GetWindowThreadProcessId(window, out var owner);
                if (owner == pid && MemoryNative.IsAppWindow(window))
                {
                    windows.Add(window);
                }

                return true;
            },
            IntPtr.Zero);
        return windows;
    }

    /// <summary>A window's title, only to see whether it shows unsaved work. It is never passed on.</summary>
    private static string Title(IntPtr window)
    {
        var text = new StringBuilder(512);
        MemoryNative.GetWindowText(window, text, text.Capacity);
        return text.ToString();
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
