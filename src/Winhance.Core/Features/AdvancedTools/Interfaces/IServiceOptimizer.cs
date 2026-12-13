using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>How Windows starts a service.</summary>
public enum ServiceStartKind
{
    Unknown,
    Boot,
    System,
    Automatic,
    AutomaticDelayed,

    /// <summary>"Start only when needed": Windows or a program starts it when it is used (demand start).</summary>
    Manual,
    Disabled,
}

/// <summary>A service as the optimizer reads it.</summary>
/// <param name="AloneInProcess">It is the only service in its process, so that process's CPU time is its own.</param>
/// <param name="HostCpuTime">CPU time of its process so far (null when unknown or not running).</param>
public sealed record ServiceConfigInfo(
    string Name,
    string DisplayName,
    ServiceState State,
    ServiceStartKind StartKind,
    bool IsDriver,
    int ProcessId,
    bool AloneInProcess,
    TimeSpan? HostCpuTime,
    string? Description = null);

/// <summary>
/// Reads services and changes how they start (plan G8). There is deliberately no way to disable a service through it:
/// implementations refuse <see cref="ServiceStartKind.Disabled"/>, <see cref="ServiceStartKind.Boot"/> and
/// <see cref="ServiceStartKind.System"/>. Tests use a fake; the app uses the Windows service manager.
/// </summary>
public interface IServiceStartController
{
    Task<IReadOnlyList<ServiceConfigInfo>> ReadServicesAsync(CancellationToken cancellationToken = default);

    /// <summary>Sets how a service starts (Automatic, Automatic (delayed) or Manual only).</summary>
    Task SetStartKindAsync(string name, ServiceStartKind kind, CancellationToken cancellationToken = default);
}

public enum RestorePointOutcome
{
    Created,

    /// <summary>Windows made none because one was made in the last 24 hours (that one covers this change).</summary>
    RecentExists,

    /// <summary>System Restore is turned off on this PC: no restore point can be made.</summary>
    SystemRestoreOff,

    Failed,
}

public sealed record RestorePointResult(RestorePointOutcome Outcome, string Message)
{
    /// <summary>Gets whether a restore point covers the change.</summary>
    public bool Covered => Outcome is RestorePointOutcome.Created or RestorePointOutcome.RecentExists;
}

/// <summary>Makes a System Restore point (tests use a fake that makes none).</summary>
public interface IRestorePointMaker
{
    Task<RestorePointResult> CreateAsync(string description, CancellationToken cancellationToken = default);
}

/// <summary>What the optimizer has seen of a service since it started watching.</summary>
/// <param name="LastWorkedUtc">The last time it was seen doing something: started, or used CPU in a process of its own.</param>
public sealed record ServiceUsage(string Name, DateTime FirstSeenUtc, DateTime? LastRunningUtc, DateTime? LastWorkedUtc);

/// <summary>A service proposed to start only when needed, with why, explained from the knowledge base (plan G2).</summary>
/// <param name="Recommended">The knowledge base says stopping it is safe (only those are ticked at first).</param>
public sealed record ServiceProposal(
    string Name,
    string DisplayName,
    ServiceStartKind Current,
    int IdleDays,
    string Reason,
    KnowledgeEntry Knowledge,
    bool Recommended);

/// <summary>A start type the optimizer changed, with the original, kept until it is reverted.</summary>
public sealed record ServiceStartChange(string Name, string DisplayName, ServiceStartKind Original, ServiceStartKind Applied, DateTime ChangedUtc);

/// <summary>One service's outcome.</summary>
public sealed record ServiceChangeOutcome(string Name, bool Succeeded, string Message);

public sealed record ServiceOptimizeResult(
    bool Applied,
    RestorePointResult? RestorePoint,
    IReadOnlyList<ServiceChangeOutcome> Outcomes,
    string Message)
{
    /// <summary>Gets whether nothing was changed because no restore point could be made and the caller has not
    /// agreed to go on without one (ask, then call again with consent).</summary>
    public bool NeedsConsentWithoutRestorePoint { get; init; }
}

/// <summary>
/// Plan G8: the service optimizer. Every hour while memory history is on it notes, without a window, which services
/// ran and whether they did any work. Services that start with Windows but did nothing for weeks are proposed to start
/// only when needed (Manual: Windows still starts them when something uses them), never disabled. Services Windows
/// needs, drivers, and services the knowledge base says must not be stopped are never proposed or changed. Before a
/// change a restore point is made (or the caller is told System Restore is off and asked), and every original start
/// type is recorded so <see cref="RevertAllAsync"/> puts back each one.
/// </summary>
public interface IServiceOptimizer
{
    bool IsWatching { get; }

    /// <summary>Starts noting service use every hour in the background. Calling it again does nothing.</summary>
    void Start();

    void Stop();

    /// <summary>Notes service use now (the background timer does this every hour).</summary>
    Task SampleAsync(CancellationToken cancellationToken = default);

    /// <summary>Gets since when services have been watched (null before the first look).</summary>
    DateTime? WatchedSinceUtc { get; }

    IReadOnlyList<ServiceUsage> Usage { get; }

    /// <summary>Services that start automatically and did no work for at least <paramref name="idleFor"/>.</summary>
    Task<IReadOnlyList<ServiceProposal>> ProposeAsync(TimeSpan idleFor, CancellationToken cancellationToken = default);

    /// <summary>Gets the changes made and not reverted yet, with the original start types.</summary>
    IReadOnlyList<ServiceStartChange> Changes { get; }

    /// <summary>Makes a restore point, records the originals, then sets each chosen service to start when needed.</summary>
    Task<ServiceOptimizeResult> ApplyAsync(IReadOnlyList<ServiceProposal> chosen, bool continueWithoutRestorePoint, CancellationToken cancellationToken = default);

    /// <summary>Puts back the original start type of every service changed (those that fail stay recorded).</summary>
    Task<IReadOnlyList<ServiceChangeOutcome>> RevertAllAsync(CancellationToken cancellationToken = default);
}
