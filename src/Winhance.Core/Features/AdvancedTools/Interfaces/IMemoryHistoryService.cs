using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>
/// Memory history (plan G3) and leak detection by measurement (G4): every 30 seconds, hidden and silent (G0), the
/// memory, CPU, handles, threads and GPU memory of the processes that hold real memory, plus the system's memory and
/// kernel pools, kept for 7 days in small daily files. Nothing is shown or asked while it records.
/// </summary>
public interface IMemoryHistoryService
{
    /// <summary>How often a sample is taken.</summary>
    TimeSpan Interval { get; }

    /// <summary>Starts recording in the background (no window, no console). Calling it again does nothing.</summary>
    void Start();

    /// <summary>Stops recording; samples kept in memory (on battery) are written first.</summary>
    void Stop();

    bool IsRecording { get; }

    /// <summary>Raised on a background thread after each sample.</summary>
    event EventHandler? Sampled;

    MemoryHistoryStatus GetStatus();

    /// <summary>Everything recorded between two times (files and samples not yet written).</summary>
    Task<MemoryHistoryRange> ReadAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default);

    /// <summary>Programs, handle counts and kernel pools that grew steadily over the range.</summary>
    IReadOnlyList<LeakSuspect> FindLeaks(MemoryHistoryRange range);
}

public sealed record MemoryHistoryStatus(
    bool Recording,
    DateTime? Oldest,
    DateTime? Newest,
    int SamplesToday,
    long FileBytes,
    bool HeldForBattery,
    string? LastError);

/// <summary>A process as history knows it: its ID and start time identify it (IDs are reused).</summary>
public sealed record HistoryProcess(string Name, int Id, long CreateTime);

public sealed record SystemPoint(DateTime Time, ulong Available, ulong Commit, ulong KernelPaged, ulong KernelNonPaged)
{
    public ulong KernelPools => KernelPaged + KernelNonPaged;
}

public sealed record ProcessPoint(DateTime Time, ulong PrivateBytes, ulong WorkingSet, double CpuPercent, int Handles, int Threads, ulong GpuMemory);

public sealed record ProcessHistory(HistoryProcess Process, IReadOnlyList<ProcessPoint> Points)
{
    public ulong Now => Points.Count == 0 ? 0 : Points[^1].PrivateBytes;

    public ulong Peak => Points.Count == 0 ? 0 : Points.Max(p => p.PrivateBytes);

    /// <summary>Change in private memory from the first point to the last, per hour.</summary>
    public double GrowthPerHour
    {
        get
        {
            if (Points.Count < 2)
            {
                return 0;
            }

            var hours = (Points[^1].Time - Points[0].Time).TotalHours;
            return hours <= 0 ? 0 : ((double)Points[^1].PrivateBytes - Points[0].PrivateBytes) / hours;
        }
    }
}

public sealed record MemoryHistoryRange(DateTime From, DateTime To, IReadOnlyList<SystemPoint> System, IReadOnlyList<ProcessHistory> Processes)
{
    public static MemoryHistoryRange Empty(DateTime from, DateTime to) => new(from, to, Array.Empty<SystemPoint>(), Array.Empty<ProcessHistory>());
}

public enum LeakKind
{
    /// <summary>A program's private memory grew steadily.</summary>
    Memory,

    /// <summary>A program's open handles grew steadily (a handle leak).</summary>
    Handles,

    /// <summary>The kernel's paged and non-paged pools grew steadily (usually a driver leak).</summary>
    KernelPool,
}

/// <summary>
/// A steady growth found by measurement. <see cref="Steadiness"/> is 0 to 1: how closely the growth follows a straight
/// line without drops (a program in normal use rises and falls).
/// </summary>
public sealed record LeakSuspect(
    LeakKind Kind,
    HistoryProcess? Process,
    string Title,
    string Detail,
    double GrowthPerHour,
    double TotalGrowth,
    TimeSpan Duration,
    double Steadiness,
    DateTime Since);
