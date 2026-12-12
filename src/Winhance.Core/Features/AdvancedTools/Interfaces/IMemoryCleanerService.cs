using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>
/// Memory Cleaner: the memory map of Windows (the lists RAMMap shows), operations that release memory, and the
/// processes and services that hold it. Every operation is something Windows itself offers to administrators;
/// processes Windows marks as critical are never ended (doing so stops Windows with a blue screen).
/// </summary>
public interface IMemoryCleanerService
{
    /// <summary>Whether the app runs as Administrator (purging needs it; reading mostly does not).</summary>
    bool IsElevated { get; }

    /// <summary>The memory map now.</summary>
    MemorySnapshot GetSnapshot();

    /// <summary>Runs operations in a sensible order (trim, flush, purge, combine) and measures the memory freed.</summary>
    Task<MemoryCleanResult> CleanAsync(IReadOnlyCollection<MemoryOperation> operations, CancellationToken cancellationToken = default);

    /// <summary>Every process, with CPU measured over <paramref name="sample"/> (default half a second).</summary>
    Task<IReadOnlyList<ProcessEntry>> GetProcessesAsync(TimeSpan? sample = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a process's memory out of RAM (it reads pages back as it needs them). With <paramref name="createTime"/>
    /// (<see cref="ProcessEntry.CreateTime"/>), a different process that reused the ID is left alone.
    /// </summary>
    ProcessActionResult TrimProcess(int processId, long createTime = 0);

    /// <summary>
    /// Ends a process (and its child processes with <paramref name="tree"/>), waiting up to 5 seconds for each to
    /// exit. With <paramref name="createTime"/>, a different process that reused the ID is left alone.
    /// </summary>
    Task<ProcessActionResult> EndProcessAsync(int processId, bool tree = false, long createTime = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Efficiency mode, as in Task Manager: lowest priority and power throttling. Turning it off restores the priority
    /// the process had before it was turned on here.
    /// </summary>
    ProcessActionResult SetEfficiencyMode(int processId, bool on, long createTime = 0);

    /// <summary>Restarts Windows Explorer (taskbar, desktop and folder windows).</summary>
    Task<ProcessActionResult> RestartExplorerAsync(CancellationToken cancellationToken = default);

    /// <summary>Every Win32 service, with the memory of the process hosting it.</summary>
    Task<IReadOnlyList<ServiceEntry>> GetServicesAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops a service. With <paramref name="force"/>, a service that does not stop in time (or is stuck starting or
    /// stopping) has its host process ended, when that process hosts no other service.
    /// </summary>
    Task<ProcessActionResult> StopServiceAsync(string serviceName, bool force = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Force stop for a suggestion made earlier: sends nothing unless the service is still stuck (same pending state
    /// with no progress), checked on the service handle right before the stop request. A service that recovered since
    /// is left running.
    /// </summary>
    Task<ProcessActionResult> ForceStopIfStuckAsync(string serviceName, CancellationToken cancellationToken = default);

    Task<ProcessActionResult> RestartServiceAsync(string serviceName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Plan G10: ends a program and starts it again with the same command line, in the same folder and with the same
    /// rights it had (a program Winhance did not start elevated comes back without administrator rights). Refused
    /// before anything is ended when that cannot be done exactly (its command line or rights cannot be read, it runs
    /// in another session, Windows needs it). With <paramref name="createTime"/>, a different process that reused the
    /// ID is left alone.
    /// </summary>
    Task<ProcessActionResult> RestartProcessAsync(int processId, long createTime = 0, CancellationToken cancellationToken = default);

    /// <summary>What is worth cleaning now, biggest first: hung or suspended apps, idle background processes holding
    /// a lot of memory, stuck services, a large standby or modified list.</summary>
    IReadOnlyList<MemorySuggestion> Suggest(MemorySnapshot snapshot, IReadOnlyList<ProcessEntry> processes, IReadOnlyList<ServiceEntry> services);
}

public enum SuggestionKind
{
    /// <summary>A window that has not responded for 5 seconds or more: end it.</summary>
    EndNotResponding,

    /// <summary>A suspended (background Store) app holding memory: end it.</summary>
    EndSuspended,

    /// <summary>A background process with no window that used no CPU while measured: trim its memory.</summary>
    TrimIdle,

    /// <summary>Many copies of one program (browser helpers, WebView2): trim them all.</summary>
    TrimGroup,

    /// <summary>A service stuck starting or stopping: force it to stop.</summary>
    ForceStopService,

    /// <summary>Changed pages waiting to be written: flush them.</summary>
    FlushModified,

    /// <summary>A large cache of standby pages while little memory is free: purge it.</summary>
    PurgeStandby,
}

public sealed record MemorySuggestion(
    SuggestionKind Kind,
    string Title,
    string Detail,
    ulong Bytes,
    IReadOnlyList<int> ProcessIds,
    string? ServiceName = null)
{
    /// <summary>
    /// The start time (FILETIME) of each process in <see cref="ProcessIds"/> when the suggestion was made. Actions
    /// pass it on so a process ID reused since then is never touched; a process without one is not acted on.
    /// </summary>
    public IReadOnlyList<long>? ProcessCreateTimes { get; init; }
}

/// <summary>Operations that release memory, in the order they run.</summary>
public enum MemoryOperation
{
    /// <summary>Moves every process's pages out of RAM to the standby or modified list.</summary>
    TrimWorkingSets,

    /// <summary>Releases the system file cache's working set.</summary>
    FlushFileCache,

    /// <summary>Writes changed pages to disk so they become standby pages.</summary>
    FlushModifiedList,

    /// <summary>Frees cached pages of low priority (prefetched, rarely used).</summary>
    PurgeLowPriorityStandby,

    /// <summary>Frees every cached page (apps start a little slower until the cache fills again).</summary>
    PurgeStandby,

    /// <summary>Shares identical pages between processes (memory combining).</summary>
    CombinePages,

    /// <summary>Writes the registry's changes to disk and releases its cache.</summary>
    FlushRegistryCache,
}

public sealed record MemorySnapshot(
    DateTime Taken,
    ulong TotalPhysical,
    ulong AvailablePhysical,
    ulong CommitTotal,
    ulong CommitLimit,
    ulong SystemCache,
    ulong KernelPaged,
    ulong KernelNonPaged,
    ulong Compressed,
    int ProcessCount,
    int ThreadCount,
    int HandleCount,
    MemoryLists? Lists)
{
    public ulong InUse => TotalPhysical - AvailablePhysical;

    public double LoadPercent => TotalPhysical == 0 ? 0 : 100.0 * InUse / TotalPhysical;

    public double AvailablePercent => TotalPhysical == 0 ? 0 : 100.0 * AvailablePhysical / TotalPhysical;
}

/// <summary>The kernel's page lists (needs Administrator).</summary>
public sealed record MemoryLists(
    ulong Zero,
    ulong Free,
    ulong Modified,
    ulong ModifiedNoWrite,
    IReadOnlyList<ulong> StandbyByPriority)
{
    public ulong Standby
    {
        get
        {
            ulong sum = 0;
            foreach (var s in StandbyByPriority)
            {
                sum += s;
            }

            return sum;
        }
    }

    /// <summary>Standby pages of priority 0 to 4: what "purge low-priority standby" frees.</summary>
    public ulong StandbyLowPriority
    {
        get
        {
            ulong sum = 0;
            for (var i = 0; i < StandbyByPriority.Count && i < 5; i++)
            {
                sum += StandbyByPriority[i];
            }

            return sum;
        }
    }
}

public sealed record MemoryOperationResult(MemoryOperation Operation, bool Succeeded, string? Error, TimeSpan Took, ulong Count = 0);

public sealed record MemoryCleanResult(MemorySnapshot Before, MemorySnapshot After, IReadOnlyList<MemoryOperationResult> Steps)
{
    /// <summary>
    /// Memory that became available to programs (negative when something else took memory meanwhile). Windows counts
    /// the standby cache as available, so purging it shows up in <see cref="EmptyGained"/>, not here.
    /// </summary>
    public long AvailableGained => (long)After.AvailablePhysical - (long)Before.AvailablePhysical;

    /// <summary>Memory that became empty (free and zeroed pages), or null when the page lists could not be read.</summary>
    public long? EmptyGained => Before.Lists is { } b && After.Lists is { } a
        ? (long)(a.Zero + a.Free) - (long)(b.Zero + b.Free)
        : null;
}

public sealed record ProcessEntry(
    int Id,
    int ParentId,
    string Name,
    string? Path,
    string? Description,
    int SessionId,
    ulong PrivateBytes,
    ulong WorkingSet,
    double CpuPercent,
    TimeSpan CpuTime,
    DateTime? Started,
    int Threads,
    int Handles,
    string? WindowTitle,
    bool NotResponding,
    bool Suspended,
    bool Critical,
    bool EfficiencyMode,
    IReadOnlyList<string> Services)
{
    public bool HasWindow => WindowTitle != null;

    /// <summary>Whether ending it is allowed: not critical, not the System process, not this app.</summary>
    public bool CanEnd => !Critical && Id > 4 && Id != Environment.ProcessId;

    /// <summary>When the process started (FILETIME): with the ID it identifies the process, as IDs are reused.</summary>
    public long CreateTime { get; init; }

    /// <summary>Whether <see cref="CpuPercent"/> was measured (the process existed for the whole sample).</summary>
    public bool CpuMeasured { get; init; }

    /// <summary>Measured and its CPU time did not grow at all (decided before <see cref="CpuPercent"/> is rounded).</summary>
    public bool NoCpuUsed { get; init; }

    /// <summary>Plan G10: dedicated graphics memory it holds (bytes, all adapters), as Task Manager shows it; 0 when
    /// none or when the graphics counters cannot be read.</summary>
    public ulong GpuMemory { get; init; }

    /// <summary>It has app windows and every one of them is minimized.</summary>
    public bool Minimized { get; init; }
}

public enum ServiceState
{
    Stopped = 1,
    StartPending = 2,
    StopPending = 3,
    Running = 4,
    ContinuePending = 5,
    PausePending = 6,
    Paused = 7,
}

public sealed record ServiceEntry(
    string Name,
    string DisplayName,
    ServiceState State,
    string StartType,
    int ProcessId,
    bool SharedProcess,
    ulong HostMemory,
    bool CanStop,
    string? Description)
{
    /// <summary>Starting, stopping, pausing or continuing.</summary>
    public bool Pending => State is ServiceState.StartPending or ServiceState.StopPending or ServiceState.ContinuePending or ServiceState.PausePending;

    /// <summary>
    /// Pending without progress: the same state and checkpoint seen for longer than the service's own wait hint (and at
    /// least 15 seconds). A service that has only just started or begun stopping is pending, not stuck.
    /// </summary>
    public bool Stuck { get; init; }

    /// <summary>
    /// Runs alone in a process of its own (an own-process service, not sharing it): only then can Force Stop end its
    /// process, so only then does stopping it release that process's memory.
    /// </summary>
    public bool OwnProcess { get; init; }

    /// <summary>
    /// Its process was seen while it ran (Windows' process ID is reliable only then) and is still the same process:
    /// the one association Force Stop accepts. A service stuck starting that never ran has none.
    /// </summary>
    public bool HostKnown { get; init; }
}

public sealed record ProcessActionResult(bool Succeeded, string Message, ulong FreedBytes = 0)
{
    /// <summary>The process had already ended (its ID free, or reused by another program, which was left alone):
    /// nothing was ended.</summary>
    public bool AlreadyGone { get; init; }
}
