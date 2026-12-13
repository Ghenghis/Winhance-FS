using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using static Winhance.Infrastructure.Features.AdvancedTools.Services.MemoryNative;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Memory Cleaner: reads the memory map and the process list from the kernel, releases memory with the system calls
/// RAMMap and Task Manager use, and ends or stops what the user picks. Never ends a process Windows marks critical.
/// </summary>
public sealed class MemoryCleanerService : IMemoryCleanerService
{
    private static readonly object PrivilegeLock = new();
    private static bool _privilegesEnabled;
    private readonly ConcurrentDictionary<string, string?> _descriptions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gpuLock = new();
    private readonly ProgramRestarter _restarter = new();
    private GpuMemoryReader? _gpu;

    public bool IsElevated
    {
        get
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
    }

    private static void EnsurePrivileges()
    {
        lock (PrivilegeLock)
        {
            if (_privilegesEnabled)
            {
                return;
            }

            // Purging page lists, flushing the file cache, and opening other users' processes.
            EnablePrivilege("SeProfileSingleProcessPrivilege");
            EnablePrivilege("SeIncreaseQuotaPrivilege");
            EnablePrivilege("SeDebugPrivilege");
            _privilegesEnabled = true;
        }
    }

    public MemorySnapshot GetSnapshot()
    {
        EnsurePrivileges();
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status) || status.TotalPhys == 0)
        {
            // Zeros would read as "no memory available" and could start an automatic clean.
            throw new InvalidOperationException($"Physical memory could not be read: {LastError()}");
        }

        GetPerformanceInfo(out var perf, (uint)Marshal.SizeOf<PerformanceInformation>());
        var page = (ulong)perf.PageSize;
        if (page == 0)
        {
            page = 4096;
        }

        ulong compressed = 0;
        try
        {
            compressed = ReadProcesses().FirstOrDefault(p => p.Name == "Memory Compression")?.WorkingSet ?? 0;
        }
        catch (InvalidOperationException)
        {
            // The rest of the snapshot is still right.
        }

        return new MemorySnapshot(
            DateTime.Now,
            status.TotalPhys,
            status.AvailPhys,
            (ulong)perf.CommitTotal * page,
            (ulong)perf.CommitLimit * page,
            (ulong)perf.SystemCache * page,
            (ulong)perf.KernelPaged * page,
            (ulong)perf.KernelNonpaged * page,
            compressed,
            (int)perf.ProcessCount,
            (int)perf.ThreadCount,
            (int)perf.HandleCount,
            ReadLists(page));
    }

    /// <summary>SYSTEM_MEMORY_LIST_INFORMATION: zero, free, modified, bad, standby by priority (needs Administrator).</summary>
    private static MemoryLists? ReadLists(ulong page)
    {
        var words = 5 + 8 + 8 + 1;
        var size = words * IntPtr.Size;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (NtQuerySystemInformation(SystemMemoryListInformation, buffer, size, out _) != 0)
            {
                return null;
            }

            ulong Word(int i) => (IntPtr.Size == 8 ? (ulong)Marshal.ReadInt64(buffer, i * 8) : (uint)Marshal.ReadInt32(buffer, i * 4)) * page;
            var standby = Enumerable.Range(5, 8).Select(Word).ToArray();
            return new MemoryLists(Word(0), Word(1), Word(2), Word(3), standby);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public Task<MemoryCleanResult> CleanAsync(IReadOnlyCollection<MemoryOperation> operations, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        EnsurePrivileges();
        var before = GetSnapshot();
        var steps = new List<MemoryOperationResult>();
        foreach (var op in operations.Distinct().OrderBy(o => o))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var watch = Stopwatch.StartNew();
            var (ok, error, count) = Run(op);
            steps.Add(new MemoryOperationResult(op, ok, error, watch.Elapsed, count));
        }

        return new MemoryCleanResult(before, GetSnapshot(), steps);
    }, cancellationToken);

    private static (bool Ok, string? Error, ulong Count) Run(MemoryOperation op)
    {
        switch (op)
        {
            case MemoryOperation.TrimWorkingSets:
                return Command(MemoryEmptyWorkingSets);
            case MemoryOperation.FlushModifiedList:
                return Command(MemoryFlushModifiedList);
            case MemoryOperation.PurgeLowPriorityStandby:
                return Command(MemoryPurgeLowPriorityStandbyList);
            case MemoryOperation.PurgeStandby:
                return Command(MemoryPurgeStandbyList);
            case MemoryOperation.FlushFileCache:
                // SIZE_T -1 for both: release the file cache's working set.
                return SetSystemFileCacheSize(new IntPtr(-1), new IntPtr(-1), 0)
                    ? (true, null, 0UL)
                    : (false, new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message, 0UL);
            case MemoryOperation.CombinePages:
                return CombinePages();
            case MemoryOperation.FlushRegistryCache:
                var status = NtSetSystemInformation(SystemRegistryReconciliationInformation, IntPtr.Zero, 0);
                return status == 0 ? (true, null, 0UL) : (false, StatusText(status), 0UL);
            default:
                return (false, "unknown operation", 0);
        }
    }

    private static (bool, string?, ulong) Command(int command)
    {
        var buffer = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(buffer, command);
            var status = NtSetSystemInformation(SystemMemoryListInformation, buffer, 4);
            return status == 0 ? (true, null, 0UL) : (false, StatusText(status), 0UL);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>MEMORY_COMBINE_INFORMATION_EX { HANDLE; ULONG_PTR PagesCombined; ULONG Flags }.</summary>
    private static (bool, string?, ulong) CombinePages()
    {
        var size = IntPtr.Size * 3;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            for (var i = 0; i < size; i++)
            {
                Marshal.WriteByte(buffer, i, 0);
            }

            var status = NtSetSystemInformation(SystemCombinePhysicalMemoryInformation, buffer, size);
            var pages = IntPtr.Size == 8 ? (ulong)Marshal.ReadInt64(buffer, 8) : (uint)Marshal.ReadInt32(buffer, 4);
            return status == 0 ? (true, null, pages) : (false, StatusText(status), 0);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public async Task<IReadOnlyList<ProcessEntry>> GetProcessesAsync(TimeSpan? sample = null, CancellationToken cancellationToken = default)
    {
        EnsurePrivileges();
        var wait = sample ?? TimeSpan.FromMilliseconds(500);
        var first = await Task.Run(ReadProcesses, cancellationToken).ConfigureAwait(false);
        var started = Stopwatch.GetTimestamp();
        if (wait > TimeSpan.Zero)
        {
            await Task.Delay(wait, cancellationToken).ConfigureAwait(false);
        }

        return await Task.Run(() =>
        {
            var second = ReadProcesses();
            var elapsed = Stopwatch.GetElapsedTime(started).Ticks; // 100 ns units, like CPU times
            var before = first.ToDictionary(p => (p.Id, p.CreateTime), p => p.CpuTime);
            var windows = TopWindows();
            var services = ServicesByProcess();
            var gpu = ReadGpuMemory();
            var cores = Environment.ProcessorCount;
            var list = new List<ProcessEntry>(second.Count);
            foreach (var p in second)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var measured = wait > TimeSpan.Zero && elapsed > 0 && before.TryGetValue((p.Id, p.CreateTime), out var t0);
                var cpu = measured ? Math.Clamp(100.0 * (p.CpuTime - before[(p.Id, p.CreateTime)]) / elapsed / cores, 0, 100) : 0;
                var (path, critical, efficiency) = Inspect(p.Id);
                windows.TryGetValue(p.Id, out var window);
                list.Add(new ProcessEntry(
                    p.Id,
                    p.ParentId,
                    p.Name,
                    path,
                    path == null ? null : Describe(path),
                    p.SessionId,
                    p.PrivateBytes,
                    p.WorkingSet,
                    Math.Round(cpu, 1),
                    TimeSpan.FromTicks(p.CpuTime),
                    p.CreateTime > 0 ? DateTime.FromFileTime(p.CreateTime) : null,
                    p.Threads,
                    p.Handles,
                    window.Title,
                    window.Hung,
                    p.Suspended,
                    critical || CoreSystemProcesses.Contains(p.Name),
                    efficiency,
                    services.TryGetValue(p.Id, out var names) ? names : Array.Empty<string>())
                {
                    CreateTime = p.CreateTime,
                    CpuMeasured = measured,
                    NoCpuUsed = measured && p.CpuTime == before[(p.Id, p.CreateTime)],
                    GpuMemory = gpu.TryGetValue(p.Id, out var vram) ? vram : 0,
                    Minimized = window.Minimized,
                });
            }

            return (IReadOnlyList<ProcessEntry>)list;
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Path, critical flag and Efficiency mode of a process. A process that cannot be opened, or that Windows
    /// protects, counts as critical.</summary>
    private static (string? Path, bool Critical, bool Efficiency) Inspect(int pid)
    {
        if (pid <= 4)
        {
            return (null, true, false);
        }

        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return (null, true, false);
        }

        try
        {
            var sb = new StringBuilder(1024);
            var len = (uint)sb.Capacity;
            var path = QueryFullProcessImageName(h, 0, sb, ref len) ? sb.ToString() : null;
            // Protected processes (anti-malware, parts of Windows) count as critical too: they cannot be ended or changed.
            var critical = !IsProcessCritical(h, out var c) || c
                || (GetProcessInformation(h, ProcessProtectionLevelInfo, out var level, sizeof(uint)) && level != ProtectionLevelNone);
            var state = new PowerThrottlingState { Version = 1 };
            var efficiency = GetProcessInformation(h, ProcessPowerThrottling, ref state, (uint)Marshal.SizeOf<PowerThrottlingState>())
                && (state.ControlMask & ThrottleExecutionSpeed) != 0 && (state.StateMask & ThrottleExecutionSpeed) != 0;
            return (path, critical, efficiency);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private string? Describe(string path) => _descriptions.GetOrAdd(path, p =>
    {
        try
        {
            var d = FileVersionInfo.GetVersionInfo(p).FileDescription;
            return string.IsNullOrWhiteSpace(d) ? null : d.Trim();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    });

    /// <summary>
    /// Dedicated graphics memory per process (plan G10), from the counters Task Manager reads; empty without them. The
    /// reader is made once and kept (its first read primes the counters).
    /// </summary>
    private Dictionary<int, ulong> ReadGpuMemory()
    {
        lock (_gpuLock)
        {
            try
            {
                _gpu ??= new GpuMemoryReader();
                return _gpu.Read();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
            {
                return new Dictionary<int, ulong>();
            }
        }
    }

    /// <summary>
    /// The first app window of each process (as Alt+Tab lists them), whether it stopped responding, and whether every
    /// app window of the process is minimized. Internal windows of Windows itself (the window manager's, for one) are
    /// not app windows and never count as hung.
    /// </summary>
    internal static Dictionary<int, (string? Title, bool Hung, bool Minimized)> TopWindows()
    {
        var map = new Dictionary<int, (string? Title, bool Hung, bool Minimized)>();
        EnumWindowsProc callback = (hwnd, _) =>
        {
            if (!IsAppWindow(hwnd))
            {
                return true;
            }

            var length = GetWindowTextLength(hwnd);

            GetWindowThreadProcessId(hwnd, out var pid);
            var hung = IsHungAppWindow(hwnd);
            var minimized = IsIconic(hwnd);
            if (map.TryGetValue(pid, out var known))
            {
                map[pid] = (known.Title, known.Hung || hung, known.Minimized && minimized);
                return true;
            }

            var text = new StringBuilder(length + 1);
            GetWindowText(hwnd, text, text.Capacity);
            map[pid] = (text.ToString(), hung, minimized);
            return true;
        };
        EnumWindows(callback, IntPtr.Zero);
        GC.KeepAlive(callback);
        return map;
    }

    internal const string Replaced = "it has ended and its process ID now belongs to another program, which was left alone";

    public ProcessActionResult TrimProcess(int processId, long createTime = 0)
    {
        EnsurePrivileges();
        if (IsWindowsProtected(processId))
        {
            return new ProcessActionResult(false, $"Process {processId}: {ProtectedReason(string.Empty, false, true)}");
        }

        var h = OpenProcess(ProcessSetQuota | ProcessQueryLimitedInformation, false, processId);
        if (h == IntPtr.Zero)
        {
            return new ProcessActionResult(false, $"Process {processId} could not be opened: {LastError()}");
        }

        try
        {
            if (!SameProcess(h, createTime))
            {
                return new ProcessActionResult(false, $"Process {processId}: {Replaced}");
            }

            var before = WorkingSetOf(h);
            if (!EmptyWorkingSet(h))
            {
                return new ProcessActionResult(false, $"Could not trim process {processId}: {LastError()}");
            }

            var after = WorkingSetOf(h);
            var freed = before > after ? before - after : 0;
            return new ProcessActionResult(true, $"Trimmed {Format(freed)}", freed);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static ulong WorkingSetOf(IntPtr h) =>
        GetProcessMemoryInfo(h, out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) ? (ulong)counters.WorkingSetSize : 0;

    public Task<ProcessActionResult> RestartProcessAsync(int processId, long createTime = 0, CancellationToken cancellationToken = default)
    {
        EnsurePrivileges();
        return _restarter.RestartAsync(processId, createTime, cancellationToken);
    }

    public async Task<ProcessActionResult> EndProcessAsync(int processId, bool tree = false, long createTime = 0, CancellationToken cancellationToken = default)
    {
        EnsurePrivileges();
        var all = await Task.Run(ReadProcesses, cancellationToken).ConfigureAwait(false);
        var target = all.FirstOrDefault(p => p.Id == processId);
        if (target == null)
        {
            return new ProcessActionResult(true, $"Process {processId} has already ended") { AlreadyGone = true };
        }

        if (createTime != 0 && target.CreateTime != createTime)
        {
            return new ProcessActionResult(true, $"Process {processId} has already ended; its ID now belongs to {target.Name}, which was left alone") { AlreadyGone = true };
        }

        var victims = new List<RawProcess> { target };
        if (tree)
        {
            // Children started after their parent (process IDs are reused), deepest first.
            var queue = new Queue<RawProcess>(victims);
            while (queue.Count > 0)
            {
                var parent = queue.Dequeue();
                foreach (var child in all.Where(c => c.ParentId == parent.Id && c.CreateTime >= parent.CreateTime && c.Id != parent.Id && !victims.Contains(c)))
                {
                    victims.Add(child);
                    queue.Enqueue(child);
                }
            }

            victims.Reverse();
        }

        ulong freed = 0;
        var ended = 0;
        var failures = new List<string>();
        foreach (var v in victims)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (ok, message) = await Task.Run(() => Terminate(v.Id, v.CreateTime), cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                ended++;
                freed += v.PrivateBytes;
            }
            else
            {
                failures.Add($"{v.Name} ({v.Id}): {message}");
            }
        }

        var what = victims.Count == 1 ? target.Name : $"{ended} of {victims.Count} processes";
        // Only a complete success is a success; a partly ended tree reports what ended and what did not. A single
        // process that ended and whose ID was reused before it could be opened had already gone, as above.
        return failures.Count == 0
            ? new ProcessActionResult(true, $"Ended {what}; {Format(freed)} released", freed)
            : new ProcessActionResult(false, (ended > 0 ? $"Ended only {what} ({Format(freed)} released). Not ended: " : string.Empty) + string.Join("; ", failures), freed)
            {
                AlreadyGone = victims.Count == 1 && failures[0].EndsWith(Replaced, StringComparison.Ordinal),
            };
    }

    /// <summary>
    /// Processes Windows cannot run without (most are also marked critical, checked separately; the names are a
    /// second guard so a failed check can never end one), and parts of the desktop that ending never helps.
    /// </summary>
    public static readonly IReadOnlySet<string> CoreSystemProcesses = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Secure System", "Memory Compression", "smss.exe", "csrss.exe", "wininit.exe",
        "winlogon.exe", "services.exe", "lsass.exe", "LsaIso.exe",

        // Windows restarts these, but ending them blanks the screen or the session for a moment and frees nothing.
        "dwm.exe", "fontdrvhost.exe", "sihost.exe",

        // Hosts of Windows services: ending one stops every service inside it (some stop Windows). Services are
        // stopped one at a time from the Services list instead.
        "svchost.exe",

        // Anti-malware and Windows security (2.0, plan B5). Most are also protected by Windows, checked separately.
        "MsMpEng.exe", "NisSrv.exe", "MpDefenderCoreService.exe", "MsSense.exe", "SecurityHealthService.exe",
        "SgrmBroker.exe", "smartscreen.exe",

        // Device and user-mode driver hosts: ending one can stop a device (display, input, storage) mid-use.
        "WUDFHost.exe", "dasHost.exe",
    };

    /// <summary>
    /// Services Windows needs (2.0, plan B5): stopping one stops Windows, the network, sign-in or its protection.
    /// Stop, Force Stop and Restart refuse them; Windows itself refuses some of them anyway. Checked against Windows 11
    /// 23H2 and 24H2.
    /// </summary>
    public static readonly IReadOnlySet<string> EssentialServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        // The core: without these Windows stops or restarts.
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "BrokerInfrastructure", "SystemEventsBroker", "Power",
        "PlugPlay", "SamSs", "KeyIso", "CoreMessagingRegistrar", "ProfSvc", "UserManager", "gpsvc", "Schedule",
        "EventLog", "Winmgmt", "StateRepository", "TimeBrokerSvc", "CryptSvc", "Appinfo",

        // Network: name lookups, addresses and the firewall's engine.
        "Dhcp", "Dnscache", "nsi", "BFE", "mpssvc",

        // Protection: Microsoft Defender, Windows Security, System Guard.
        "WinDefend", "WdNisSvc", "Sense", "SecurityHealthService", "wscsvc", "SgrmBroker", "MDCoreSvc",
    };

    /// <summary>Why a process may not be ended or changed, or null when it may. Covers the names above, processes
    /// Windows marks critical and processes Windows protects (anti-malware, DRM, parts of Windows).</summary>
    internal static string? ProtectedReason(string name, bool critical, bool windowsProtected) =>
        name.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase)
            ? "it hosts Windows services; stop a service from the Services list instead"
            : CoreSystemProcesses.Contains(name)
                ? "Windows needs it; ending it could stop Windows with a blue screen, stop a device or leave the PC unprotected"
                : critical
                    ? "Windows marks it critical; ending it would stop Windows with a blue screen"
                    : windowsProtected
                        ? "Windows protects it (anti-malware or a protected part of Windows); it cannot be ended or changed"
                        : null;

    /// <summary>Why a service may not be stopped or restarted, or null when it may.</summary>
    internal static string? ServiceProtectedReason(string name) =>
        EssentialServices.Contains(name) ? "Windows needs this service; stopping it could stop Windows, the network or its protection" : null;

    /// <summary>Whether Windows protects the process (a protected process or protected process light).</summary>
    internal static bool IsWindowsProtected(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return GetProcessInformation(h, ProcessProtectionLevelInfo, out var level, sizeof(uint)) && level != ProtectionLevelNone;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static (bool Ok, string Message) Terminate(int pid, long createTime = 0)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return (false, "this process cannot be ended");
        }

        try
        {
            var current = ReadProcesses().FirstOrDefault(p => p.Id == pid);
            if (current == null)
            {
                return (true, "already ended");
            }

            if (ProtectedReason(current.Name, false, IsWindowsProtected(pid)) is { } why)
            {
                return (false, why);
            }
        }
        catch (InvalidOperationException)
        {
            return (false, "the process list could not be read to check it");
        }

        var h = OpenProcess(ProcessTerminate | Synchronize | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return error == 87 ? (true, "already ended") : (false, LastError(error));
        }

        try
        {
            // The identity is checked on the handle that ends it: an ID reused after the list was read is never ended.
            if (!SameProcess(h, createTime))
            {
                return (false, Replaced);
            }

            if (IsProcessCritical(h, out var critical) && critical)
            {
                return (false, "Windows marks it critical; ending it would stop Windows with a blue screen");
            }

            if (!TerminateProcess(h, 1))
            {
                var error = Marshal.GetLastWin32Error();
                // It ended by itself meanwhile (a parent whose last child was just ended, for one).
                return WaitForSingleObject(h, 1000) == 0 ? (true, "ended") : (false, LastError(error));
            }

            return WaitForSingleObject(h, 5000) == 0 ? (true, "ended") : (false, "did not end within 5 seconds");
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>Priority a process had before Efficiency mode was turned on here, by process ID and start time.</summary>
    private static readonly ConcurrentDictionary<(int, long), uint> PriorPriority = new();

    public ProcessActionResult SetEfficiencyMode(int processId, bool on, long createTime = 0)
    {
        EnsurePrivileges();
        if (IsWindowsProtected(processId))
        {
            return new ProcessActionResult(false, $"Process {processId}: {ProtectedReason(string.Empty, false, true)}");
        }

        var h = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, processId);
        if (h == IntPtr.Zero)
        {
            return new ProcessActionResult(false, $"Process {processId} could not be opened: {LastError()}");
        }

        try
        {
            if (!SameProcess(h, createTime))
            {
                return new ProcessActionResult(false, $"Process {processId}: {Replaced}");
            }

            if (IsProcessCritical(h, out var critical) && critical)
            {
                return new ProcessActionResult(false, "Windows marks it critical; its priority stays as Windows set it");
            }

            GetProcessTimes(h, out var started, out _, out _, out _);
            var key = (processId, started);
            var prior = GetPriorityClass(h);
            if (!Throttle(h, on))
            {
                return new ProcessActionResult(false, $"Could not change it: {LastError()}");
            }

            // Priority goes with throttling: on, to idle (remembering the priority it had); off, back to that priority.
            // The saved priority is only read here; it is forgotten once turning off has fully succeeded.
            var priority = on ? IdlePriorityClass : PriorPriority.TryGetValue(key, out var saved) ? saved : NormalPriorityClass;
            if (!on && prior != IdlePriorityClass)
            {
                priority = prior; // changed since by someone else: leave it
            }

            if (!SetPriorityClass(h, priority))
            {
                var error = LastError();
                Throttle(h, !on); // all or nothing
                return new ProcessActionResult(false, $"Could not change its priority: {error}");
            }

            if (on && prior != 0)
            {
                // The first priority seen is the original one (Idle included); turning it on twice keeps it.
                PriorPriority.TryAdd(key, prior);
            }
            else if (!on)
            {
                PriorPriority.TryRemove(key, out _);
            }

            return new ProcessActionResult(true, on ? "Efficiency mode on" : "Efficiency mode off");
        }
        finally
        {
            CloseHandle(h);
        }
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

    /// <summary>
    /// The process that owns the desktop (taskbar and desktop window) with its start time, or (0, 0) when there is
    /// none. The start time is read while the desktop window still belongs to that process, so the restart ends that
    /// process and no other that might reuse its ID.
    /// </summary>
    private static (int Pid, long Created) ShellProcess()
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero)
        {
            return (0, 0);
        }

        GetWindowThreadProcessId(shell, out var pid);
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            return (0, 0);
        }

        try
        {
            if (!GetProcessTimes(h, out var created, out _, out _, out _))
            {
                return (0, 0);
            }

            // Still the shell after the handle was opened: the start time belongs to it.
            GetWindowThreadProcessId(GetShellWindow(), out var again);
            return again == pid ? (pid, created) : (0, 0);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>
    /// Whether the old shell is gone after trying to end it: ended now, or already exited with its process ID
    /// reused by another program (which was left alone). Any other refusal stops the restart.
    /// </summary>
    internal static bool ShellEnded(bool ok, string message) => ok || message == Replaced;

    public async Task<ProcessActionResult> RestartExplorerAsync(CancellationToken cancellationToken = default)
    {
        // The desktop shell, not any Explorer folder window, is what is restarted and then looked for.
        var old = ShellProcess();
        if (old.Pid != 0)
        {
            var (ok, message) = await Task.Run(() => Terminate(old.Pid, old.Created), cancellationToken).ConfigureAwait(false);
            if (!ShellEnded(ok, message))
            {
                return new ProcessActionResult(false, $"Explorer could not be ended: {message}");
            }
        }

        async Task<bool> ShellBackAsync()
        {
            for (var i = 0; i < 40; i++)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                var now = ShellProcess();
                if (now.Pid != 0 && now != old)
                {
                    return true;
                }
            }

            return false;
        }

        // Windows restarts its shell by itself (AutoRestartShell); start it only when it did not.
        if (await ShellBackAsync().ConfigureAwait(false))
        {
            return new ProcessActionResult(true, "Explorer restarted");
        }

        Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
        return await ShellBackAsync().ConfigureAwait(false)
            ? new ProcessActionResult(true, "Explorer started again")
            : new ProcessActionResult(false, "Explorer did not come back; start it from Task Manager (File > Run new task > explorer)");
    }

    // ---------------- Services ----------------

    private const uint ScManagerConnect = 0x0001, ScManagerEnumerate = 0x0004;
    private const uint ServiceQueryConfig = 0x0001, ServiceQueryStatus = 0x0004, ServiceStart = 0x0010, ServiceStop = 0x0020;

    private sealed record RawService(string Name, string DisplayName, ServiceStatusProcess Status);

    private static List<RawService> EnumServices(IntPtr scm)
    {
        var list = new List<RawService>();
        var resume = 0;
        EnumServicesStatusEx(scm, 0, 0x30 /* SERVICE_WIN32 */, 3 /* all */, IntPtr.Zero, 0, out var needed, out _, ref resume, null);
        var size = Math.Max(needed, 64 << 10) + 4096;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            resume = 0;
            while (true)
            {
                var ok = EnumServicesStatusEx(scm, 0, 0x30, 3, buffer, size, out needed, out var count, ref resume, null);
                var more = !ok && Marshal.GetLastWin32Error() == 234; // ERROR_MORE_DATA
                if (!ok && !more)
                {
                    throw new InvalidOperationException($"The service list could not be read: {LastError()}");
                }

                var step = Marshal.SizeOf<EnumServiceStatusProcess>();
                for (var i = 0; i < count; i++)
                {
                    var e = Marshal.PtrToStructure<EnumServiceStatusProcess>(buffer + i * step);
                    list.Add(new RawService(Marshal.PtrToStringUni(e.ServiceName) ?? string.Empty, Marshal.PtrToStringUni(e.DisplayName) ?? string.Empty, e.Status));
                }

                if (!more)
                {
                    break;
                }
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return list;
    }

    private static Dictionary<int, IReadOnlyList<string>> ServicesByProcess()
    {
        var scm = OpenSCManager(null, null, ScManagerConnect | ScManagerEnumerate);
        if (scm == IntPtr.Zero)
        {
            return new Dictionary<int, IReadOnlyList<string>>();
        }

        try
        {
            return EnumServices(scm)
                .Where(s => s.Status.ProcessId != 0)
                .GroupBy(s => (int)s.Status.ProcessId)
                .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(s => s.Name).ToList());
        }
        catch (InvalidOperationException)
        {
            return new Dictionary<int, IReadOnlyList<string>>();
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    public Task<IReadOnlyList<ServiceEntry>> GetServicesAsync(CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        EnsurePrivileges();
        var processes = ReadProcesses();
        var memory = processes.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().PrivateBytes);
        var started = processes.GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().CreateTime);
        var scm = OpenSCManager(null, null, ScManagerConnect | ScManagerEnumerate);
        if (scm == IntPtr.Zero)
        {
            throw new InvalidOperationException($"The service manager could not be opened: {LastError()}");
        }

        try
        {
            var raw = EnumServices(scm);
            var now = DateTime.UtcNow;
            foreach (var gone in Progress.Keys.Where(k => raw.All(r => r.Name != k || !IsPending(r.Status))).ToList())
            {
                Progress.TryRemove(gone, out _);
            }

            foreach (var s in raw)
            {
                Observe(s.Name, s.Status, started);
            }

            var perProcess = raw.Where(s => s.Status.ProcessId != 0).GroupBy(s => s.Status.ProcessId).ToDictionary(g => g.Key, g => g.Count());
            var list = new List<ServiceEntry>(raw.Count);
            foreach (var s in raw)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (startType, description) = Config(scm, s.Name);
                var pid = (int)s.Status.ProcessId;
                var state = (ServiceState)s.Status.CurrentState;
                var known = KnownHost(s.Name, s.Status, started);
                var hostPid = known?.Pid ?? pid; // the verified host when there is one (a pending service may report 0)
                list.Add(new ServiceEntry(
                    s.Name,
                    s.DisplayName,
                    state,
                    startType,
                    pid,
                    pid != 0 && perProcess.TryGetValue(s.Status.ProcessId, out var n) && n > 1,
                    hostPid != 0 && memory.TryGetValue(hostPid, out var bytes) ? bytes : 0,
                    (s.Status.ControlsAccepted & 1) != 0 && state is ServiceState.Running or ServiceState.Paused,
                    description)
                {
                    Stuck = IsPending(s.Status) && StuckFor(s.Name, s.Status, now),
                    OwnProcess = (s.Status.ServiceType & 0x10) != 0 && (s.Status.ServiceType & 0x20) == 0,
                    HostKnown = known != null,
                });
            }

            return (IReadOnlyList<ServiceEntry>)list.OrderBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }, cancellationToken);

    /// <summary>
    /// The process each service ran in, as Windows reported it while the service was running (the process ID is reliable
    /// only then), with that process's start time. Force Stop ends a service's process only through this association.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (int Pid, long Created)> RunningHosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Records the host of a running service; forgets it once the service has stopped.</summary>
    private static void Observe(string name, ServiceStatusProcess status, IReadOnlyDictionary<int, long> started)
    {
        var state = (ServiceState)status.CurrentState;
        if (state == ServiceState.Stopped)
        {
            RunningHosts.TryRemove(name, out _);
        }
        else if (state is ServiceState.Running or ServiceState.Paused && status.ProcessId != 0
            && started.TryGetValue((int)status.ProcessId, out var created) && created != 0)
        {
            RunningHosts[name] = ((int)status.ProcessId, created);
        }
    }

    /// <summary>
    /// The host recorded while the service ran, when it is still consistent: Windows reports no process or the same one,
    /// and that process still has the recorded start time. Null otherwise: no host can be tied to the service.
    /// </summary>
    private static (int Pid, long Created)? KnownHost(string name, ServiceStatusProcess status, IReadOnlyDictionary<int, long> started)
    {
        if (!RunningHosts.TryGetValue(name, out var host))
        {
            return null;
        }

        var reported = (int)status.ProcessId;
        if (reported != 0 && reported != host.Pid)
        {
            return null;
        }

        return started.TryGetValue(host.Pid, out var created) && created == host.Created ? host : null;
    }

    private static IReadOnlyDictionary<int, long> StartTimes() =>
        ReadProcesses().GroupBy(p => p.Id).ToDictionary(g => g.Key, g => g.First().CreateTime);

    /// <summary>A fresh status read: still pending without progress (stuck). Gives the state read, or why none was.</summary>
    private static bool StillStuck(IntPtr svc, string name, out string state, out ServiceStatusProcess status)
    {
        if (!ReadStatus(svc, name, out status))
        {
            state = "its state could not be read";
            return false;
        }

        state = ((ServiceState)status.CurrentState).ToString();
        return IsPending(status) && StuckFor(name, status, DateTime.UtcNow);
    }

    /// <summary>Last state and checkpoint seen for each pending service, and since when (to tell stuck from slow).</summary>
    private static readonly ConcurrentDictionary<string, (uint State, uint CheckPoint, DateTime Since)> Progress = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>How long a pending service must show no progress before it counts as stuck (or its wait hint, if longer).</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromSeconds(15);

    private static bool IsPending(ServiceStatusProcess s) => s.CurrentState is 2 or 3 or 5 or 6;

    /// <summary>
    /// Every successful status read of a service that is not pending ends its pending episode: the next episode starts
    /// its own timer even when it reports the same state and checkpoint as the last one.
    /// </summary>
    internal static void NoteStatus(string name, ServiceStatusProcess s)
    {
        if (!IsPending(s))
        {
            Progress.TryRemove(name, out _);
        }
    }

    /// <summary>A status read that also ends a pending episode when the service is not pending.</summary>
    private static bool ReadStatus(IntPtr svc, string name, out ServiceStatusProcess status)
    {
        if (!Status(svc, out status))
        {
            return false;
        }

        NoteStatus(name, status);
        return true;
    }

    internal static bool StuckFor(string name, ServiceStatusProcess s, DateTime now)
    {
        var seen = Progress.AddOrUpdate(name, (s.CurrentState, s.CheckPoint, now), (_, old) =>
            old.State == s.CurrentState && old.CheckPoint == s.CheckPoint ? old : (s.CurrentState, s.CheckPoint, now));
        var limit = TimeSpan.FromMilliseconds(Math.Max(StuckAfter.TotalMilliseconds, s.WaitHint));
        return now - seen.Since >= limit;
    }

    private static (string StartType, string? Description) Config(IntPtr scm, string name)
    {
        var svc = OpenService(scm, name, ServiceQueryConfig);
        if (svc == IntPtr.Zero)
        {
            return ("Unknown", null);
        }

        try
        {
            var type = "Unknown";
            QueryServiceConfig(svc, IntPtr.Zero, 0, out var needed);
            if (needed > 0)
            {
                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (QueryServiceConfig(svc, buffer, needed, out _))
                    {
                        type = Marshal.ReadInt32(buffer, 4) switch
                        {
                            0 => "Boot",
                            1 => "System",
                            2 => DelayedStart(svc) ? "Automatic (delayed)" : "Automatic",
                            3 => "Manual",
                            4 => "Disabled",
                            _ => "Unknown",
                        };
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            string? description = null;
            QueryServiceConfig2(svc, 1 /* SERVICE_CONFIG_DESCRIPTION */, IntPtr.Zero, 0, out needed);
            if (needed > 0)
            {
                var buffer = Marshal.AllocHGlobal(needed);
                try
                {
                    if (QueryServiceConfig2(svc, 1, buffer, needed, out _))
                    {
                        var text = Marshal.ReadIntPtr(buffer);
                        description = text == IntPtr.Zero ? null : Marshal.PtrToStringUni(text);
                        if (description != null && description.StartsWith('@'))
                        {
                            description = null; // an unresolved resource reference
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }

            return (type, description);
        }
        finally
        {
            CloseServiceHandle(svc);
        }
    }

    private static bool DelayedStart(IntPtr svc)
    {
        var buffer = Marshal.AllocHGlobal(16);
        try
        {
            return QueryServiceConfig2(svc, 3 /* SERVICE_CONFIG_DELAYED_AUTO_START_INFO */, buffer, 16, out _) && Marshal.ReadInt32(buffer) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public Task<ProcessActionResult> ForceStopIfStuckAsync(string serviceName, CancellationToken cancellationToken = default) =>
        Task.Run(() => StopService(serviceName, force: true, cancellationToken, onlyIfStuck: true), cancellationToken);

    public Task<ProcessActionResult> StopServiceAsync(string serviceName, bool force = false, CancellationToken cancellationToken = default) =>
        Task.Run(() => StopService(serviceName, force, cancellationToken), cancellationToken);

    private static ProcessActionResult StopService(string name, bool force, CancellationToken ct, bool onlyIfStuck = false)
    {
        if (ServiceProtectedReason(name) is { } why)
        {
            return new ProcessActionResult(false, $"{name} was not stopped: {why}");
        }

        EnsurePrivileges();
        var scm = OpenSCManager(null, null, ScManagerConnect | ScManagerEnumerate);
        if (scm == IntPtr.Zero)
        {
            return new ProcessActionResult(false, $"The service manager could not be opened: {LastError()}");
        }

        var svc = OpenService(scm, name, ServiceStop | ServiceQueryStatus);
        if (svc == IntPtr.Zero)
        {
            var error = LastError();
            CloseServiceHandle(scm);
            return new ProcessActionResult(false, $"{name} could not be opened: {error}");
        }

        try
        {
            if (!ReadStatus(svc, name, out var status))
            {
                return new ProcessActionResult(false, $"{name}: {LastError()}");
            }

            if ((ServiceState)status.CurrentState == ServiceState.Stopped)
            {
                return new ProcessActionResult(true, $"{name} is already stopped");
            }

            var pending = (ServiceState)status.CurrentState is ServiceState.StartPending or ServiceState.StopPending or ServiceState.ContinuePending or ServiceState.PausePending;

            if (onlyIfStuck && !(pending && StuckFor(name, status, DateTime.UtcNow)))
            {
                // Checked on this handle right before anything is sent: a service that recovered keeps running.
                return new ProcessActionResult(false, $"{name} is no longer stuck ({(ServiceState)status.CurrentState}); nothing was sent to it");
            }

            // Bind this operation to its host before anything is sent: the host Windows reports while the service runs
            // (its process ID is reliable only then), or the one recorded while it ran. The process list is read only
            // when the status can tie a process to the service; if that read fails, Stop is still sent, but force stop
            // then ends nothing. The host chosen here is the only one this operation may end.
            (int Pid, long Created)? host = null;
            var runningWithId = (ServiceState)status.CurrentState is ServiceState.Running or ServiceState.Paused && status.ProcessId != 0;
            if (force && (runningWithId || RunningHosts.ContainsKey(name)))
            {
                try
                {
                    var times = StartTimes();
                    Observe(name, status, times);
                    host = KnownHost(name, status, times);
                }
                catch (InvalidOperationException)
                {
                    host = null;
                }
            }

            // A suggestion re-checks that the service is still stuck after the process list was read (which takes time),
            // right before Stop is sent. This narrows the window; a status check and an action cannot be one atomic step.
            if (onlyIfStuck && !StillStuck(svc, name, out var recheck, out status))
            {
                return new ProcessActionResult(false, $"{name} is no longer stuck ({recheck}); nothing was sent to it");
            }

            var originalState = status.CurrentState;
            var checkPoint = status.CheckPoint;
            var accepted = false;
            if ((ServiceState)status.CurrentState != ServiceState.StopPending)
            {
                accepted = ControlService(svc, 1 /* SERVICE_CONTROL_STOP */, out _);
                if (!accepted)
                {
                    var error = Marshal.GetLastWin32Error();
                    // 1051: other running services depend on it. 1061: it cannot accept a stop request right now.
                    if (error == 1051)
                    {
                        return new ProcessActionResult(false, $"{name}: other running services depend on it; stop them first");
                    }

                    if (!(force && (error == 1061 || pending)))
                    {
                        return new ProcessActionResult(false, $"{name}: {LastError(error)}");
                    }
                }
            }

            // A pending service gets its own wait hint (3 to 10 seconds) to make progress before it is forced.
            var wait = force && pending
                ? TimeSpan.FromMilliseconds(Math.Clamp(status.WaitHint, 3000, 10000))
                : TimeSpan.FromSeconds(20);
            if (WaitFor(svc, ServiceState.Stopped, wait, ct, name))
            {
                return new ProcessActionResult(true, $"Stopped {name}");
            }

            if (!force)
            {
                return new ProcessActionResult(false, $"{name} did not stop within 20 seconds (Force stop ends its process)");
            }

            // Force: end the process hosting it, only after a fresh status read shows it still not stopped, and only
            // when that process provably hosts nothing else.
            if (!ReadStatus(svc, name, out status))
            {
                return new ProcessActionResult(false, $"{name}: its state could not be read again ({LastError()}); nothing was ended");
            }

            if ((ServiceState)status.CurrentState == ServiceState.Stopped)
            {
                return new ProcessActionResult(true, $"Stopped {name}");
            }

            if (pending && status.CurrentState == (uint)ServiceState.StartPending && status.CheckPoint != checkPoint)
            {
                return new ProcessActionResult(false, $"{name} is still making progress starting; nothing was ended (try again if it stays stuck)");
            }

            // A suggestion was made for a stuck service: when Stop was not accepted and the service has since finished
            // its transition (resuming became running, for one) or made progress, it recovered and is left alone.
            if (onlyIfStuck && !accepted && (status.CurrentState != originalState || status.CheckPoint != checkPoint))
            {
                return new ProcessActionResult(false, $"{name} recovered while waiting (now {(ServiceState)status.CurrentState}); nothing was ended");
            }

            // Own-process services run alone in their process; a shared-process service's host may run services this
            // account cannot even see, so it is never ended.
            if ((status.ServiceType & 0x10) == 0 || (status.ServiceType & 0x20) != 0)
            {
                return new ProcessActionResult(false, $"{name} runs in a process that can host other services; ending it could stop those too, so nothing was ended");
            }

            // Only the host bound above counts: a process ID reported while a service starts or stops may not be valid,
            // and nothing else ties a process to a service with certainty. A service stuck starting that never ran is
            // left to Windows, whose service manager gives up on a service that does not start in time.
            if (host is not { } target)
            {
                return new ProcessActionResult(false, $"{name}: its process was not seen while the service ran, so it cannot be tied to the service with certainty; nothing was ended (Stop still asks it to stop)");
            }

            // The association may only be confirmed now, never replaced: a service that restarted in another process
            // meanwhile was not the one asked to stop.
            var reportedNow = (int)status.ProcessId;
            if ((reportedNow != 0 && reportedNow != target.Pid) || (RunningHosts.TryGetValue(name, out var recorded) && recorded != target))
            {
                return new ProcessActionResult(false, $"{name} now runs in another process than the one asked to stop; nothing was ended");
            }

            var pid = target.Pid;
            var sharing = EnumServices(scm).Where(s => s.Status.ProcessId == (uint)pid && s.Name != name).Select(s => s.Name).ToList();
            if (sharing.Count > 0)
            {
                return new ProcessActionResult(false, $"{name} shares its process with {string.Join(", ", sharing.Take(5))}; ending it would stop those too");
            }

            // And once more right before its process is ended.
            if (onlyIfStuck && !StillStuck(svc, name, out var last, out _))
            {
                return new ProcessActionResult(false, $"{name} recovered before its process was ended (now {last}); nothing was ended");
            }

            var (ok, message) = Terminate(pid, target.Created);
            if (!ok)
            {
                return new ProcessActionResult(false, $"{name}: its process could not be ended ({message})");
            }

            return WaitFor(svc, ServiceState.Stopped, TimeSpan.FromSeconds(10), ct, name)
                ? new ProcessActionResult(true, $"Force-stopped {name} (ended its process {pid})")
                : new ProcessActionResult(true, $"Ended the process of {name} ({pid}); Windows still reports it stopping");
        }
        finally
        {
            CloseServiceHandle(svc);
            CloseServiceHandle(scm);
        }
    }

    public Task<ProcessActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var stop = StopService(serviceName, force: false, cancellationToken);
        if (!stop.Succeeded)
        {
            return stop;
        }

        var scm = OpenSCManager(null, null, ScManagerConnect);
        var svc = scm == IntPtr.Zero ? IntPtr.Zero : OpenService(scm, serviceName, ServiceStart | ServiceQueryStatus);
        try
        {
            if (svc == IntPtr.Zero)
            {
                return new ProcessActionResult(false, $"{serviceName} could not be opened to start it: {LastError()}");
            }

            if (!StartService(svc, 0, IntPtr.Zero))
            {
                return new ProcessActionResult(false, $"Stopped {serviceName}, but it did not start again: {LastError()}");
            }

            return WaitFor(svc, ServiceState.Running, TimeSpan.FromSeconds(30), cancellationToken, serviceName)
                ? new ProcessActionResult(true, $"Restarted {serviceName}")
                : new ProcessActionResult(false, $"{serviceName} is still starting");
        }
        finally
        {
            if (svc != IntPtr.Zero)
            {
                CloseServiceHandle(svc);
            }

            if (scm != IntPtr.Zero)
            {
                CloseServiceHandle(scm);
            }
        }
    }, cancellationToken);

    private static bool Status(IntPtr svc, out ServiceStatusProcess status) =>
        QueryServiceStatusEx(svc, 0, out status, Marshal.SizeOf<ServiceStatusProcess>(), out _);

    private static bool WaitFor(IntPtr svc, ServiceState state, TimeSpan timeout, CancellationToken ct, string? name = null)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < timeout)
        {
            if (Status(svc, out var s))
            {
                if (name != null)
                {
                    NoteStatus(name, s);
                }

                if ((ServiceState)s.CurrentState == state)
                {
                    return true;
                }
            }

            if (ct.WaitHandle.WaitOne(250))
            {
                ct.ThrowIfCancellationRequested();
            }
        }

        if (!Status(svc, out var last))
        {
            return false;
        }

        if (name != null)
        {
            NoteStatus(name, last);
        }

        return (ServiceState)last.CurrentState == state;
    }

    // ---------------- Suggestions ----------------

    public IReadOnlyList<MemorySuggestion> Suggest(MemorySnapshot snapshot, IReadOnlyList<ProcessEntry> processes, IReadOnlyList<ServiceEntry> services) =>
        MemoryAdvisor.Suggest(snapshot, processes, services);

    private static string LastError() => LastError(Marshal.GetLastWin32Error());

    private static string LastError(int error) => new System.ComponentModel.Win32Exception(error).Message;

    internal static string Format(ulong bytes) => MemoryAdvisor.Format(bytes);
}

/// <summary>What is worth cleaning, from one look at memory, processes and services. Pure, so it is tested directly.</summary>
public static class MemoryAdvisor
{
    private const ulong MB = 1024 * 1024;
    private const ulong GB = 1024 * MB;

    /// <summary>Background programs whose memory is worth trimming when idle.</summary>
    public const ulong IdleTrimThreshold = 200 * MB;

    public static IReadOnlyList<MemorySuggestion> Suggest(MemorySnapshot snapshot, IReadOnlyList<ProcessEntry> processes, IReadOnlyList<ServiceEntry> services)
    {
        var list = new List<MemorySuggestion>();
        foreach (var p in processes.Where(p => p.NotResponding && p.CanEnd))
        {
            list.Add(new MemorySuggestion(SuggestionKind.EndNotResponding, $"End {Label(p)} (not responding)",
                $"\"{p.WindowTitle}\" has not responded for 5 seconds or more; it holds {Format(p.PrivateBytes)}.", p.PrivateBytes, new[] { p.Id })
            {
                ProcessCreateTimes = new[] { p.CreateTime },
            });
        }

        foreach (var p in processes.Where(p => p.Suspended && p.CanEnd && p.SessionId > 0 && p.PrivateBytes >= 50 * MB))
        {
            list.Add(new MemorySuggestion(SuggestionKind.EndSuspended, $"End {Label(p)} (suspended in the background)",
                $"Windows suspended it; it still holds {Format(p.PrivateBytes)} and starts again when you open it.", p.PrivateBytes, new[] { p.Id })
            {
                ProcessCreateTimes = new[] { p.CreateTime },
            });
        }

        var idle = processes
            .Where(p => !p.HasWindow && p.SessionId > 0 && !p.Critical && !p.Suspended && p.NoCpuUsed && p.Services.Count == 0 && p.WorkingSet >= IdleTrimThreshold)
            .ToList();
        foreach (var p in idle)
        {
            list.Add(new MemorySuggestion(SuggestionKind.TrimIdle, $"Trim {Label(p)} (idle in the background)",
                $"No window and no CPU use while measured, with {Format(p.WorkingSet)} in RAM. Trimming moves it out until it is needed.", p.WorkingSet, new[] { p.Id })
            {
                ProcessCreateTimes = new[] { p.CreateTime },
            });
        }

        // Groups leave out processes already suggested alone, so no memory is counted twice.
        var alone = idle.Select(p => p.Id).ToHashSet();
        foreach (var g in processes.Where(p => p.SessionId > 0 && !p.Critical && !alone.Contains(p.Id)).GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            var count = g.Count();
            var ws = (ulong)g.Sum(p => (long)p.WorkingSet);
            if (count >= 8 && ws >= 500 * MB)
            {
                list.Add(new MemorySuggestion(SuggestionKind.TrimGroup, $"Trim all {count} copies of {g.Key}",
                    $"{count} processes of {g.Key} hold {Format(ws)} in RAM.", ws, g.Select(p => p.Id).ToList())
                {
                    ProcessCreateTimes = g.Select(p => p.CreateTime).ToList(),
                });
            }
        }

        // Force Stop can end only an own-process service's host, recorded while it ran; any other stuck service is not
        // suggested, since no memory would be released.
        foreach (var s in services.Where(s => s.Stuck && s.OwnProcess && !s.SharedProcess && s.HostKnown && !MemoryCleanerService.EssentialServices.Contains(s.Name)))
        {
            list.Add(new MemorySuggestion(SuggestionKind.ForceStopService, $"Force stop {s.DisplayName} ({StateText(s.State)})",
                s.SharedProcess ? "It shares its process with other services, so only a normal stop is tried." : $"Its process holds {Format(s.HostMemory)}.",
                s.HostMemory, s.ProcessId == 0 ? Array.Empty<int>() : new[] { s.ProcessId }, s.Name));
        }

        if (snapshot.Lists is { } lists)
        {
            if (lists.Modified >= 512 * MB)
            {
                list.Add(new MemorySuggestion(SuggestionKind.FlushModified, "Flush the modified list",
                    $"{Format(lists.Modified)} of changed pages wait to be written to disk before they can be reused.", lists.Modified, Array.Empty<int>()));
            }

            var empty = lists.Zero + lists.Free;
            if (empty < snapshot.TotalPhysical / 20 && lists.StandbyLowPriority >= 1 * GB)
            {
                list.Add(new MemorySuggestion(SuggestionKind.PurgeStandby, "Purge the low-priority standby cache",
                    $"Only {Format(empty)} is empty; {Format(lists.StandbyLowPriority)} of rarely used cache can be emptied for programs that need a lot of memory at once.",
                    lists.StandbyLowPriority, Array.Empty<int>()));
            }
        }

        return list.OrderByDescending(s => s.Kind is SuggestionKind.EndNotResponding or SuggestionKind.ForceStopService).ThenByDescending(s => s.Bytes).ToList();
    }

    private static string Label(ProcessEntry p) => string.IsNullOrEmpty(p.Description) ? p.Name : $"{p.Description} ({p.Name})";

    private static string StateText(ServiceState s) => s switch
    {
        ServiceState.StartPending => "stuck starting",
        ServiceState.StopPending => "stuck stopping",
        ServiceState.PausePending => "stuck pausing",
        ServiceState.ContinuePending => "stuck resuming",
        _ => s.ToString(),
    };

    public static string Format(ulong bytes) => bytes >= GB
        ? $"{bytes / (double)GB:0.0} GB"
        : bytes >= MB ? $"{bytes / (double)MB:0} MB" : $"{bytes / 1024.0:0} KB";
}
