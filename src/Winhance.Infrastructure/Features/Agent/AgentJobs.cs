using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Jobs of this process (see <see cref="IAgentJobs"/>).</summary>
public sealed class AgentJobs : IAgentJobs
{
    private const int KeepEnded = 200;

    private readonly object _gate = new();
    private readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);

    public AgentJobTicket Start(string kind, string key, Func<IAgentJobProgress, CancellationToken, Task<object>> work)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentNullException.ThrowIfNull(work);
        var subscription = "sub-" + Guid.NewGuid().ToString("N");
        lock (_gate)
        {
            var same = _jobs.Values.FirstOrDefault(j => j.Active && j.Kind == kind && j.Key == key);
            if (same != null)
            {
                same.Subscribers.Add(subscription);
                return new AgentJobTicket(same.Id, subscription, true);
            }

            foreach (var old in _jobs.Values.Where(j => !j.Active).OrderByDescending(j => j.Ended).Skip(KeepEnded).ToList())
            {
                _jobs.Remove(old.Id);
            }

            var job = new Job("job-" + Guid.NewGuid().ToString("N"), kind, key);
            job.Subscribers.Add(subscription);
            _jobs[job.Id] = job;
            _ = Task.Run(() => RunAsync(job, work));
            return new AgentJobTicket(job.Id, subscription, false);
        }
    }

    public AgentJobStatus? Status(string jobId)
    {
        lock (_gate)
        {
            return _jobs.TryGetValue(jobId, out var j)
                ? new AgentJobStatus(j.Id, j.Kind, j.State, j.Completed, j.Total, j.Unit, j.Subscribers.Count)
                {
                    ResultJson = j.Result,
                    ReasonCode = j.Reason,
                    Error = j.Error,
                    StartedUtc = j.Started,
                    EndedUtc = j.Ended,
                }
                : null;
        }
    }

    public (bool Detached, bool JobContinues)? Unsubscribe(string jobId, string subscriptionId)
    {
        lock (_gate)
        {
            if (!_jobs.TryGetValue(jobId, out var job) || !job.Subscribers.Remove(subscriptionId))
            {
                return null;
            }

            if (job.Active && job.Subscribers.Count == 0)
            {
                job.Cancel.Cancel();
                return (true, false);
            }

            return (true, job.Active);
        }
    }

    private async Task RunAsync(Job job, Func<IAgentJobProgress, CancellationToken, Task<object>> work)
    {
        lock (_gate)
        {
            job.State = AgentJobState.Running;
        }

        string? result = null, reason = null, error = null;
        AgentJobState state;
        try
        {
            result = JsonSerializer.Serialize(await work(new Progress(this, job), job.Cancel.Token).ConfigureAwait(false), AgentFiles.Results);
            state = AgentJobState.Done;
        }
        catch (OperationCanceledException)
        {
            (state, reason) = (AgentJobState.Cancelled, "cancelled");
        }
        catch (Exception ex)
        {
            state = AgentJobState.Failed;
            error = ex.Message;
            reason = ex switch
            {
                UnauthorizedAccessException => "access_denied",
                DirectoryNotFoundException or DriveNotFoundException => "source_removed",
                IOException => "io_error",
                _ => "failed",
            };
        }

        lock (_gate)
        {
            (job.State, job.Result, job.Reason, job.Error, job.Ended) = (state, result, reason, error, DateTime.UtcNow);
        }
    }

    private sealed class Job(string id, string kind, string key)
    {
        public string Id { get; } = id;

        public string Kind { get; } = kind;

        public string Key { get; } = key;

        public HashSet<string> Subscribers { get; } = new(StringComparer.Ordinal);

        public CancellationTokenSource Cancel { get; } = new();

        public AgentJobState State { get; set; }

        public long Completed { get; set; }

        public long Total { get; set; }

        public string Unit { get; set; } = string.Empty;

        public string? Result { get; set; }

        public string? Reason { get; set; }

        public string? Error { get; set; }

        public DateTime Started { get; } = DateTime.UtcNow;

        public DateTime? Ended { get; set; }

        public bool Active => State is AgentJobState.Queued or AgentJobState.Running;
    }

    private sealed class Progress(AgentJobs owner, Job job) : IAgentJobProgress
    {
        public void Report(long completed, long total, string unit)
        {
            lock (owner._gate)
            {
                (job.Completed, job.Total, job.Unit) = (completed, total, unit);
            }
        }
    }
}
