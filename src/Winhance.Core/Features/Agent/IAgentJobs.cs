using System;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Agent;

public enum AgentJobState
{
    Queued,
    Running,
    Done,
    Failed,
    Cancelled,
}

/// <summary>What a job tells about its progress.</summary>
public interface IAgentJobProgress
{
    /// <param name="total">0 when it is not known.</param>
    /// <param name="unit">"files", "bytes", "folders"...</param>
    void Report(long completed, long total, string unit);
}

/// <summary>A place in a job's audience: leaving it does not stop the job while others wait for it.</summary>
/// <param name="Joined">Whether the same work was already running (nothing new was started).</param>
public sealed record AgentJobTicket(string JobId, string SubscriptionId, bool Joined);

/// <summary>Where a job is.</summary>
/// <param name="ResultJson">The finished tool result (camelCase JSON object); only when <see cref="AgentJobState.Done"/>.</param>
public sealed record AgentJobStatus(string JobId, string Kind, AgentJobState State, long Completed, long Total, string Unit, int Subscribers)
{
    public string? ResultJson { get; init; }

    /// <summary>Gets why it failed, as a code (<c>source_removed</c>, <c>access_denied</c>...).</summary>
    public string? ReasonCode { get; init; }

    public string? Error { get; init; }

    public string? CheckpointRef { get; init; }

    public DateTime StartedUtc { get; init; }

    public DateTime? EndedUtc { get; init; }
}

/// <summary>Work that takes longer than a tool call. The same work asked for twice runs once.</summary>
public interface IAgentJobs
{
    /// <summary>
    /// Starts work, or joins it when a job with the same kind and key is queued or running.
    /// </summary>
    /// <param name="kind">The tool, e.g. <c>project_inventory</c>.</param>
    /// <param name="key">Everything the result depends on: normalised arguments, volume ids and generations, versions.</param>
    /// <param name="work">Returns the tool's <c>data</c> object. Must stop promptly when cancelled.</param>
    AgentJobTicket Start(string kind, string key, Func<IAgentJobProgress, CancellationToken, Task<object>> work);

    /// <summary>The job, or null when no job has that id (or it was cleared long after it ended).</summary>
    AgentJobStatus? Status(string jobId);

    /// <summary>Leaves a job; it is cancelled when nobody else waits for it.</summary>
    /// <returns>Null when the job or subscription does not exist.</returns>
    (bool Detached, bool JobContinues)? Unsubscribe(string jobId, string subscriptionId);
}
