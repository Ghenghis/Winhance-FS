using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>Something the app is doing by itself, shown in the status strip (plan C11).</summary>
/// <param name="Title">What is running, in a few words ("Updating the inside-files index").</param>
/// <param name="Progress">0 to 1, or null when it cannot be measured.</param>
/// <param name="Detail">A short extra line ("120 of 400 files"), or null.</param>
public sealed record BackgroundJob(long Id, string Title, double? Progress, string? Detail);

/// <summary>A running job; dispose it when the work ends.</summary>
public interface IBackgroundJobHandle : IDisposable
{
    /// <summary>Gets a token that is cancelled when the user pauses background work.</summary>
    CancellationToken Paused { get; }

    void Report(double? progress, string? detail = null);
}

/// <summary>
/// What runs in the background (index updates, repairs, automatic cleaning), so the user always knows why the disk
/// or CPU is busy, with one switch to pause it all (plan C11). Pausing stops jobs that are running (they watch
/// <see cref="IBackgroundJobHandle.Paused"/>) and holds new ones until resumed; it lasts until Resume or the next
/// start of the app.
/// </summary>
public interface IBackgroundWork
{
    IReadOnlyList<BackgroundJob> Running { get; }

    /// <summary>Gets whether background work waits: the user paused it, or the app holds it (<see cref="HeldFor"/>).</summary>
    bool IsPaused { get; }

    /// <summary>Gets whether the user paused background work (a hold by the app is not counted).</summary>
    bool IsPausedByUser { get; }

    /// <summary>Gets what the app holds background work for (2.2, Z11: the game or heavy program in front), or null
    /// when it holds nothing. A hold pauses work like the user's Pause, and ends with <see cref="Release"/> or the
    /// user's Resume; it never ends a pause the user made.</summary>
    string? HeldFor { get; }

    /// <summary>Raised on any change: a job starts, reports, ends, or pause changes. May come from any thread.</summary>
    event EventHandler? Changed;

    IBackgroundJobHandle Begin(string title);

    /// <summary>Pauses background work until the user resumes it or the app restarts.</summary>
    void Pause();

    /// <summary>Resumes background work: ends the user's pause and any hold by the app.</summary>
    void Resume();

    /// <summary>Holds background work for <paramref name="reason"/> (a program's name) until <see cref="Release"/>;
    /// called again, it only changes the reason.</summary>
    void Hold(string reason);

    /// <summary>Ends the app's hold; work stays paused when the user paused it.</summary>
    void Release();

    /// <summary>Completes at once when not paused, otherwise when resumed.</summary>
    Task WaitWhilePausedAsync(CancellationToken ct = default);

    /// <summary>Gets a task that completes once the main window is on screen. Jobs that start by themselves wait
    /// for it, so start-up stays quick and the status strip can show them.</summary>
    Task AppShown { get; }

    /// <summary>Called by the app when its main window is shown.</summary>
    void MarkAppShown();
}
