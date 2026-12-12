using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>A program that has kept graphics memory while all its windows stayed minimized (plan G10).</summary>
/// <param name="ProcessId">Its process ID.</param>
/// <param name="CreateTime">When it started (FILETIME): with the ID it identifies the process, as IDs are reused.</param>
/// <param name="Name">Its file name ("game.exe").</param>
/// <param name="WindowTitle">The title of one of its windows, when it has one.</param>
/// <param name="GpuMemory">Dedicated graphics memory it holds now (bytes).</param>
/// <param name="MinimizedSinceUtc">Since when every window of it has been minimized, as far as the watch saw.</param>
public sealed record MinimizedGpuHolder(
    int ProcessId,
    long CreateTime,
    string Name,
    string? WindowTitle,
    ulong GpuMemory,
    DateTime MinimizedSinceUtc);

/// <summary>
/// Plan G10: notes, every minute and without a window, which programs keep dedicated graphics memory while every
/// window of theirs is minimized, and since when. Nothing is ended or changed by it; the Memory Cleaner lists what it
/// found and offers to close or restart a program, asking first.
/// </summary>
public interface IGpuMemoryWatch
{
    /// <summary>Whether Windows' graphics memory counters can be read on this PC (none without a GPU driver that has them).</summary>
    bool Available { get; }

    bool IsWatching { get; }

    /// <summary>Starts watching in the background (no window). Calling it again does nothing.</summary>
    void Start();

    void Stop();

    /// <summary>Takes one look now (the background timer does the same every minute).</summary>
    void Sample();

    /// <summary>Programs minimized for at least <paramref name="minimizedFor"/> that hold at least
    /// <paramref name="atLeastBytes"/> of graphics memory, most memory first.</summary>
    IReadOnlyList<MinimizedGpuHolder> FindMinimizedHolders(TimeSpan minimizedFor, ulong atLeastBytes);
}

/// <summary>
/// Plan G10: restarts the graphics driver, as Win+Ctrl+Shift+B does. The screen goes black for a moment and flashes;
/// programs keep running and windows stay where they are. It frees graphics memory a driver keeps after programs have
/// let go of it. The Memory Cleaner always asks first. Tests use a fake.
/// </summary>
public interface IGraphicsDriverRestarter
{
    /// <summary>Sends the restart. The result says whether Windows took the key combination.</summary>
    Task<ProcessActionResult> RestartAsync(CancellationToken cancellationToken = default);
}
