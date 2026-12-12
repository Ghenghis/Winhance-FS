using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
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

    /// <summary>Disk priority before a balance (-1: not known, then not changed).</summary>
    public int IoPriorityBefore { get; init; } = -1;

    /// <summary>Memory priority before a balance (0: not known, then not changed).</summary>
    public uint MemoryPriorityBefore { get; init; }

    /// <summary>The program file, arguments and folder of an ended program (for starting it again).</summary>
    public string? ProgramPath { get; init; }

    public string? Arguments { get; init; }

    public string? WorkingFolder { get; init; }
}

/// <summary>A running process of a program, as the five-minute check and per-program limits see it.</summary>
internal sealed record AutopilotRunning(int Id, long CreateTime, ulong WorkingSet, ulong PrivateBytes);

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

    /// <summary>Ends a program without a window (plan G5); the result carries its program file, arguments and folder.</summary>
    Task<AutopilotStepResult> EndAsync(int pid, long createTime, CancellationToken ct);

    /// <summary>Starts a program again (the undo of an end, plan G7).</summary>
    AutopilotStepResult Start(string path, string? arguments, string? folder);

    /// <summary>Caps memory (<paramref name="value"/> in bytes) or limits CPU (percent) with a job object (plan G12).</summary>
    AutopilotStepResult Limit(int pid, long createTime, AutopilotActionKind kind, double value);

    /// <summary>Lifts a memory cap or CPU limit (only possible while Winhance holds the job it is in).</summary>
    AutopilotStepResult Unlimit(int pid, long createTime, AutopilotActionKind kind);

    /// <summary>Lowers CPU, disk and memory priority while a game is in front (plan G9).</summary>
    AutopilotStepResult Balance(int pid, long createTime);

    /// <summary>Puts back what <see cref="Balance"/> lowered, unless something else changed it since.</summary>
    AutopilotStepResult RestoreBalance(int pid, long createTime, uint priorityBefore, int ioPriorityBefore, uint memoryPriorityBefore);

    /// <summary>The running processes of a program by file name.</summary>
    IReadOnlyList<AutopilotRunning> Running(string name);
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
    private const int ProcessIoPriorityClass = 33;
    private const int ProcessMemoryPriorityClass = 0;

    /// <summary>Disk priority Low (Windows: 0 very low, 1 low, 2 normal, 3 high).</summary>
    public const int IoPriorityLow = 1;

    /// <summary>Memory priority Low (Windows: 1 very low, 2 low, 3 medium, 4 below normal, 5 normal).</summary>
    public const uint MemoryPriorityLow = 2;

    // Job objects Winhance holds for caps and limits, per process: a limit can be lifted only through its job.
    private readonly Dictionary<(int, long), (ProcessJob Job, ulong? Memory, double? Cpu)> _jobs = new();
    private readonly object _jobsGate = new();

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

    public Task<AutopilotStepResult> RestartAsync(int pid, long createTime, CancellationToken ct) => EndCoreAsync(pid, createTime, restart: true, ct);

    public Task<AutopilotStepResult> EndAsync(int pid, long createTime, CancellationToken ct) => EndCoreAsync(pid, createTime, restart: false, ct);

    public AutopilotStepResult Start(string path, string? arguments, string? folder)
    {
        if (!File.Exists(path))
        {
            return new AutopilotStepResult(false, $"Not started: {path} is not there any more");
        }

        var workingFolder = folder is { Length: > 0 } && Directory.Exists(folder) ? folder : Path.GetDirectoryName(path) ?? string.Empty;
        try
        {
            var started = _start(path, arguments ?? string.Empty, workingFolder);
            return new AutopilotStepResult(true, $"Started again (new process {started})");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new AutopilotStepResult(false, $"Could not start it again: {ex.Message}. Start it yourself from {path}");
        }
    }

    /// <summary>
    /// Ends a process after every check a restart needs: same process, not critical or protected, its program file
    /// known, this sign-in, the same rights as Winhance, no window open. A restart also needs its command line and
    /// folder and starts it again at once; an end keeps them (when they can be read) for Undo.
    /// </summary>
    private async Task<AutopilotStepResult> EndCoreAsync(int pid, long createTime, bool restart, CancellationToken ct)
    {
        string path;
        string? arguments;
        string? folder;
        var what = restart ? "restarted" : "ended";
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
                return new AutopilotStepResult(false, $"Not {what}: its program file is not known");
            }

            path = sb.ToString();

            // A restart starts it again exactly as it was, or does not end it at all: without its command line or its
            // working folder it could come back without its settings or open other files.
            var commandLine = _commandLine(pid);
            if (restart && commandLine == null)
            {
                return new AutopilotStepResult(false, "Not restarted: its command line could not be read");
            }

            arguments = commandLine == null ? null : ArgumentsOf(commandLine);
            var workingFolder = WorkingFolder(pid);
            if (restart && (workingFolder == null || !Directory.Exists(workingFolder)))
            {
                return new AutopilotStepResult(false, "Not restarted: the folder it runs in could not be read");
            }

            folder = workingFolder;
            if (!ProcessIdToSessionId(pid, out var session) || !ProcessIdToSessionId(Environment.ProcessId, out var own) || session != own)
            {
                return new AutopilotStepResult(false, $"Not {what}: it runs outside this sign-in (a service or another user)");
            }

            if (Elevated(h) is not { } elevated || elevated != Environment.IsPrivilegedProcess)
            {
                return new AutopilotStepResult(false, $"Not {what}: it runs with different rights than Winhance, so it would come back with the wrong ones");
            }

            if (HasVisibleWindow(pid))
            {
                return new AutopilotStepResult(false, $"Not {what}: it has a window open, where unsaved work could be lost");
            }

            // Last point to stop: once it is ended, a restart always starts it again (that attempt is short and bounded).
            if (ct.IsCancellationRequested)
            {
                return new AutopilotStepResult(false, $"Not {what}: Winhance is stopping");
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

            if (!restart)
            {
                var known = arguments == null ? "; its arguments could not be read, so Undo starts it without them" : string.Empty;
                return new AutopilotStepResult(true, $"Ended ({MemoryAdvisor.Format(memory)} in RAM){known}")
                {
                    MemoryBefore = memory,
                    ProgramPath = path,
                    Arguments = arguments,
                    WorkingFolder = folder,
                };
            }

            try
            {
                var started = await Task.Run(() => _start(path, arguments!, folder!), CancellationToken.None).ConfigureAwait(false);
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

    public AutopilotStepResult Limit(int pid, long createTime, AutopilotActionKind kind, double value) =>
        WithProcess(pid, createTime, ProcessSetQuota | ProcessTerminate | ProcessQueryLimitedInformation, h =>
        {
            var before = WorkingSetOf(h);
            var committed = PrivateOf(h);
            if (kind == AutopilotActionKind.MemoryCap && committed >= value)
            {
                return new AutopilotStepResult(false, $"Not capped: it uses {MemoryAdvisor.Format(committed)} already, more than the cap of {MemoryAdvisor.Format((ulong)value)}; a cap now would make it fail at once")
                {
                    MemoryBefore = before,
                };
            }

            lock (_jobsGate)
            {
                Prune();
                var key = (pid, createTime);
                var fresh = !_jobs.TryGetValue(key, out var held);
                if (fresh)
                {
                    var job = ProcessJob.Create(out var createError);
                    if (job == null)
                    {
                        return new AutopilotStepResult(false, $"Windows did not make a job object: {new Win32Exception(createError).Message}") { MemoryBefore = before };
                    }

                    if (!job.Assign(h, out var assignError))
                    {
                        job.Dispose();
                        return new AutopilotStepResult(false, $"Windows did not let it be limited (it may be in a job of its own already): {new Win32Exception(assignError).Message}") { MemoryBefore = before };
                    }

                    held = (job, null, null);
                }

                var memory = kind == AutopilotActionKind.MemoryCap ? (ulong?)value : held.Memory;
                var cpu = kind == AutopilotActionKind.CpuLimit ? (double?)value : held.Cpu;
                if (!held.Job.SetLimits(memory, cpu, out var error))
                {
                    // A process stays in its job; a job without limits changes nothing, so it is kept to try again.
                    _jobs[key] = held;
                    return new AutopilotStepResult(false, $"Windows did not set the limit: {new Win32Exception(error).Message}") { MemoryBefore = before };
                }

                _jobs[key] = (held.Job, memory, cpu);
            }

            return new AutopilotStepResult(true, kind == AutopilotActionKind.MemoryCap
                ? $"Memory capped at {MemoryAdvisor.Format((ulong)value)} (it uses {MemoryAdvisor.Format(committed)})"
                : $"CPU limited to {value:0.#} % of the PC")
            {
                MemoryBefore = before,
                MemoryAfter = before,
            };
        });

    public AutopilotStepResult Unlimit(int pid, long createTime, AutopilotActionKind kind)
    {
        var what = kind == AutopilotActionKind.MemoryCap ? "cap" : "limit";
        lock (_jobsGate)
        {
            if (!_jobs.TryGetValue((pid, createTime), out var held))
            {
                return Look(pid, createTime) == null
                    ? new AutopilotStepResult(true, "The program has ended; its " + what + " ended with it")
                    : new AutopilotStepResult(false, $"Winhance no longer holds the job this {what} is in (it was restarted since), and Windows never takes a program out of a job. The {what} ends when the program closes: close it and start it again to lift it now");
            }

            if (held.Job.ActiveProcessCount() == 0)
            {
                held.Job.Dispose();
                _jobs.Remove((pid, createTime));
                return new AutopilotStepResult(true, "The program has ended; its " + what + " ended with it");
            }

            var memory = kind == AutopilotActionKind.MemoryCap ? null : held.Memory;
            var cpu = kind == AutopilotActionKind.CpuLimit ? null : held.Cpu;
            if (!held.Job.SetLimits(memory, cpu, out var error))
            {
                return new AutopilotStepResult(false, $"Windows did not lift the {what}: {new Win32Exception(error).Message}");
            }

            // The process stays in the job (Windows never takes it out); the job keeps no limit it does not need.
            _jobs[(pid, createTime)] = (held.Job, memory, cpu);
            return new AutopilotStepResult(true, kind == AutopilotActionKind.MemoryCap ? "Memory cap lifted" : "CPU limit lifted");
        }
    }

    /// <summary>The memory cap in force and the most memory the process committed, for a process Winhance caps (tests).</summary>
    internal (ulong Cap, ulong PeakProcessMemory)? JobMemory(int pid, long createTime)
    {
        lock (_jobsGate)
        {
            return _jobs.TryGetValue((pid, createTime), out var held) ? held.Job.MemoryLimit() : null;
        }
    }

    /// <summary>Forgets the jobs Winhance holds (tests: as after a restart of Winhance). The limits stay in force.</summary>
    internal void ForgetJobs()
    {
        lock (_jobsGate)
        {
            foreach (var held in _jobs.Values)
            {
                held.Job.Dispose();
            }

            _jobs.Clear();
        }
    }

    /// <summary>Drops jobs whose processes have all ended. Called under the jobs lock.</summary>
    private void Prune()
    {
        foreach (var key in _jobs.Where(j => j.Value.Job.ActiveProcessCount() == 0).Select(j => j.Key).ToList())
        {
            _jobs[key].Job.Dispose();
            _jobs.Remove(key);
        }
    }

    public AutopilotStepResult Balance(int pid, long createTime) => WithProcess(pid, createTime, ProcessSetInformation | ProcessQueryLimitedInformation, h =>
    {
        var priority = GetPriorityClass(h);
        var io = IoPriority(h);
        var memory = MemoryPriority(h);
        if (!SetPriorityClass(h, BelowNormalPriorityClass))
        {
            return new AutopilotStepResult(false, $"Could not lower its priority: {Error()}") { PriorityBefore = priority };
        }

        var done = new List<string> { "CPU priority Below normal" };
        if (io > IoPriorityLow)
        {
            done.Add(SetIoPriority(h, IoPriorityLow) ? "disk priority Low" : "disk priority left as it is (Windows refused)");
        }

        if (memory > MemoryPriorityLow)
        {
            done.Add(SetMemoryPriority(h, MemoryPriorityLow) ? "memory priority Low" : "memory priority left as it is (Windows refused)");
        }

        return new AutopilotStepResult(true, "Lowered: " + string.Join(", ", done))
        {
            PriorityBefore = priority,
            PriorityAfter = GetPriorityClass(h),
            IoPriorityBefore = io,
            MemoryPriorityBefore = memory,
        };
    });

    public AutopilotStepResult RestoreBalance(int pid, long createTime, uint priorityBefore, int ioPriorityBefore, uint memoryPriorityBefore)
    {
        var h = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            return error == 87
                ? new AutopilotStepResult(true, "The program has ended; nothing to put back")
                : new AutopilotStepResult(false, $"Could not open it: {new Win32Exception(error).Message}");
        }

        try
        {
            if (!SameProcess(h, createTime))
            {
                return new AutopilotStepResult(true, "The program has ended; nothing to put back");
            }

            var priority = GetPriorityClass(h);
            if (priority == 0)
            {
                return new AutopilotStepResult(false, $"Could not read its priority: {Error()}. Nothing was changed");
            }

            var restored = new List<string>();
            var leftAlone = new List<string>();
            if (priority != BelowNormalPriorityClass)
            {
                leftAlone.Add($"its priority was changed since ({PriorityName(priority)}) and was left as it is");
            }
            else if (priorityBefore != 0 && priorityBefore != BelowNormalPriorityClass)
            {
                if (!SetPriorityClass(h, priorityBefore))
                {
                    return new AutopilotStepResult(false, $"Could not restore its priority: {Error()}");
                }

                restored.Add(PriorityName(priorityBefore));
            }

            // Disk priority goes back only up to Normal (High needs a privilege) and only from what Winhance set.
            if (ioPriorityBefore > IoPriorityLow && IoPriority(h) == IoPriorityLow)
            {
                restored.Add(SetIoPriority(h, Math.Min(ioPriorityBefore, 2)) ? "disk priority" : "not the disk priority (Windows refused)");
            }

            if (memoryPriorityBefore > MemoryPriorityLow && MemoryPriority(h) == MemoryPriorityLow)
            {
                restored.Add(SetMemoryPriority(h, memoryPriorityBefore) ? "memory priority" : "not the memory priority (Windows refused)");
            }

            var text = restored.Count > 0 ? "Put back: " + string.Join(", ", restored) : "Nothing to put back";
            if (leftAlone.Count > 0)
            {
                text += "; " + string.Join("; ", leftAlone);
            }

            return new AutopilotStepResult(true, text) { PriorityBefore = priority, PriorityAfter = GetPriorityClass(h) };
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public IReadOnlyList<AutopilotRunning> Running(string name) => MemoryNative.ReadProcesses()
        .Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
        .Select(p => new AutopilotRunning(p.Id, p.CreateTime, p.WorkingSet, p.PrivateBytes))
        .ToList();

    /// <summary>Disk priority (0 very low to 3 high), or -1 when Windows does not say.</summary>
    private static int IoPriority(IntPtr h) =>
        NtQueryInformationProcess(h, ProcessIoPriorityClass, out int value, sizeof(int), out _) == 0 ? value : -1;

    private static bool SetIoPriority(IntPtr h, int value) =>
        NtSetInformationProcess(h, ProcessIoPriorityClass, ref value, sizeof(int)) == 0;

    /// <summary>Memory priority (1 very low to 5 normal), or 0 when Windows does not say.</summary>
    private static uint MemoryPriority(IntPtr h) =>
        GetProcessInformation(h, ProcessMemoryPriorityClass, out uint value, sizeof(uint)) ? value : 0;

    private static bool SetMemoryPriority(IntPtr h, uint value) =>
        SetProcessInformationValue(h, ProcessMemoryPriorityClass, ref value, sizeof(uint));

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

    /// <summary>Private memory committed (what a job's memory cap counts).</summary>
    private static ulong PrivateOf(IntPtr h) =>
        GetProcessMemoryInfo(h, out var counters, (uint)Marshal.SizeOf<ProcessMemoryCounters>()) ? (ulong)counters.PagefileUsage : 0;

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
    private static extern uint NtQueryInformationProcess(IntPtr process, int infoClass, out int buffer, int length, out int returnLength);

    [DllImport("ntdll.dll")]
    private static extern uint NtSetInformationProcess(IntPtr process, int infoClass, ref int buffer, int length);

    [DllImport("kernel32.dll", EntryPoint = "SetProcessInformation", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformationValue(IntPtr process, int infoClass, ref uint information, uint size);

    [DllImport("ntdll.dll")]
    private static extern uint NtQueryInformationProcess(IntPtr process, int infoClass, [Out] IntPtr[] buffer, int length, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, [Out] byte[] buffer, int size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);
}
