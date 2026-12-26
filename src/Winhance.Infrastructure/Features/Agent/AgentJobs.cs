using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Jobs shared by all programs of this PC's user (see <see cref="IAgentJobs"/>, WF-06 and WF-28). Every MCP client has a
/// server process of its own, so a job is a file: who asks for the same work joins it, wherever its worker runs.
/// <para>The worker renews a lease on the job. When its program closes or crashes, a program that joined takes the job
/// over with the next attempt number. Whatever a worker writes is checked against that number while the folder is held,
/// so a worker that was replaced can never publish.</para>
/// </summary>
public sealed class AgentJobs : IAgentJobs, IAgentJobBoard, IDisposable
{
    /// <summary>How long a worker is taken to be alive after its last sign.</summary>
    public static readonly TimeSpan DefaultLease = TimeSpan.FromSeconds(15);

    private const int MaxResultChars = 8 * 1024 * 1024;
    private const int MaxSamples = 12;

    private readonly AgentJobFiles _files;
    private readonly TimeSpan _lease;
    private readonly TimeSpan _tick;
    private readonly Func<DateTime> _clock;
    private readonly bool _ownFolder;
    private readonly object _sync = new();
    private readonly Dictionary<string, Mine> _mine = new(StringComparer.Ordinal);
    private readonly Timer _timer;
    private int _ticking;
    private int _starts;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="AgentJobs"/> class for this instance alone, in a temporary folder.</summary>
    public AgentJobs()
        : this(Path.Combine(Path.GetTempPath(), "winhance-jobs-" + Guid.NewGuid().ToString("N")))
    {
        _ownFolder = true;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Dispose(); // leaves no folder behind
    }

    public AgentJobs(string folder, TimeSpan? lease = null, Func<DateTime>? clock = null)
    {
        _files = new AgentJobFiles(folder);
        _lease = lease ?? DefaultLease;
        _tick = TimeSpan.FromMilliseconds(Math.Clamp(_lease.TotalMilliseconds / 10, 20, 500));
        _clock = clock ?? (() => DateTime.UtcNow);
        _timer = new Timer(_ => Tick());
    }

    /// <summary>Whoever was not seen for this long is not counted any more.</summary>
    private TimeSpan SubscriberLife => _lease * 3;

    /// <inheritdoc/>
    public AgentJobTicket Start(string kind, string key, Func<IAgentJobProgress, CancellationToken, Task<object>> work) => Start(kind, key, work, null);

    /// <inheritdoc/>
    public AgentJobTicket Start(string kind, string key, Func<IAgentJobProgress, CancellationToken, Task<object>> work, Action? published)
    {
        ArgumentException.ThrowIfNullOrEmpty(kind);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(work);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var subscription = "sub-" + Guid.NewGuid().ToString("N");
        var hash = AgentFiles.Hash(kind + "\n" + key);
        Worker? worker = null;
        AgentJobTicket ticket;
        using (_files.Enter())
        {
            var now = _clock();
            if (_starts++ % 100 == 0)
            {
                _files.Purge(now);
            }

            var job = _files.Last(hash);
            if (job == null || !job.Active() || job.Stopping != null || IsLost(job, now))
            {
                job = new JobRecord("job-" + Guid.NewGuid().ToString("N"), kind, hash, 0, now);
            }

            var joined = job.Attempt > 0 && job.LeaseUtc > now;
            job = job with { Subscribers = new Dictionary<string, DateTime>(job.Subscribers) { [subscription] = now } };
            var mine = Remember(job.Id, work, published, subscription);
            if (joined)
            {
                _files.Write(job);
            }
            else
            {
                worker = Take(mine, job, now); // a new job, or one whose program is gone
                _files.Point(hash, job.Id);
            }

            ticket = new AgentJobTicket(job.Id, subscription, joined);
        }

        if (worker != null)
        {
            _ = Task.Run(() => RunAsync(worker));
        }

        _timer.Change(_tick, _tick);
        return ticket;
    }

    /// <inheritdoc/>
    public AgentJobStatus? Status(string jobId) => Find(jobId)?.Status;

    /// <inheritdoc/>
    public AgentJobView? Find(string jobId) => _files.Read(jobId) is { } job ? View(Settle(job), withResult: true) : null;

    /// <inheritdoc/>
    public IReadOnlyList<AgentJobView> Jobs() => _files.All()
        .Select(j => View(Settle(j), withResult: false))
        .OrderByDescending(v => v.Status.EndedUtc == null).ThenByDescending(v => v.Status.EndedUtc ?? v.Status.StartedUtc)
        .ToList();

    /// <inheritdoc/>
    public (bool Detached, bool JobContinues)? Unsubscribe(string jobId, string subscriptionId)
    {
        if (_files.Read(jobId)?.Subscribers.ContainsKey(subscriptionId) != true)
        {
            return null;
        }

        bool continues;
        using (_files.Enter())
        {
            if (_files.Read(jobId) is not { } job || !job.Subscribers.ContainsKey(subscriptionId))
            {
                return null;
            }

            var now = _clock();
            var others = job.Subscribers.Where(s => s.Key != subscriptionId).ToDictionary(s => s.Key, s => s.Value);
            continues = job.Active() && job.Stopping == null && others.Values.Any(seen => now - seen < SubscriberLife);
            if (job.Active())
            {
                _files.Write(job with { Subscribers = others, Stopping = continues ? null : job.Stopping ?? "cancelled" });
            }
        }

        if (!continues)
        {
            CancelHere(jobId);
        }

        return (true, continues);
    }

    /// <inheritdoc/>
    public bool Stop(string jobId)
    {
        if (_files.Read(jobId)?.Active() != true)
        {
            return false;
        }

        using (_files.Enter())
        {
            if (_files.Read(jobId) is not { } job || !job.Active())
            {
                return false;
            }

            _files.Write(job with { Stopping = "stopped_by_user" });
        }

        CancelHere(jobId);
        return true;
    }

    /// <summary>Stops this program's workers and hands their jobs to whoever else waits for them.</summary>
    public void Dispose()
    {
        List<Mine> mine;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            mine = _mine.Values.ToList();
            _mine.Clear();
        }

        _timer.Dispose();
        foreach (var m in mine)
        {
            try
            {
                Leave(m);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Its lease runs out by itself.
            }

            m.Worker?.Cancel();
        }

        if (_ownFolder && Directory.Exists(_files.Folder))
        {
            try
            {
                Directory.Delete(_files.Folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A file is still being read; it is in the temporary folder.
            }
        }
    }

    /// <summary>The speed over the last samples, and how much to trust it.</summary>
    internal static AgentJobPace? Pace(IReadOnlyList<JobSample> samples, long total, DateTime now)
    {
        if (samples.Count < 2)
        {
            return null;
        }

        var (first, last) = (samples[0], samples[^1]);
        var end = now - last.Utc > TimeSpan.FromSeconds(5) ? now : last.Utc; // it stands still: that counts too
        var seconds = (end - first.Utc).TotalSeconds;
        if (seconds <= 0 || last.Completed < first.Completed)
        {
            return null;
        }

        var rate = (last.Completed - first.Completed) / seconds;
        var steps = samples.Zip(samples.Skip(1), (a, b) => (b.Completed - a.Completed) / Math.Max(0.001, (b.Utc - a.Utc).TotalSeconds)).ToList();
        var spread = rate > 0 ? Math.Sqrt(steps.Average(s => (s - rate) * (s - rate))) / rate : double.MaxValue;
        var confidence = samples.Count >= 8 && spread < 0.25 ? "high" : samples.Count >= 4 && spread < 0.6 ? "medium" : "low";
        return new AgentJobPace(rate, total > 0 && rate > 0 ? Math.Max(0, total - last.Completed) / rate : null, confidence);
    }

    /// <summary>The worker's program is gone and nobody took over in time.</summary>
    private bool IsLost(JobRecord job, DateTime now) => job.Active() && now - job.LeaseUtc > _lease;

    /// <summary>Ends a job nobody works on any more, so that everybody reads the same end.</summary>
    private JobRecord Settle(JobRecord job)
    {
        var now = _clock();
        if (!job.Active() || !(IsLost(job, now) || (job.Stopping != null && job.LeaseUtc < now)))
        {
            return job;
        }

        using (_files.Enter())
        {
            if (_files.Read(job.Id) is not { } current || current.Attempt != job.Attempt || current.LeaseUtc != job.LeaseUtc || !current.Active())
            {
                return _files.Read(job.Id) ?? job;
            }

            var ended = current with
            {
                Attempt = current.Attempt + 1,
                State = current.Stopping != null ? AgentJobState.Cancelled : AgentJobState.Failed,
                ReasonCode = current.Stopping ?? "worker_lost",
                Error = current.Stopping != null ? null : "The program that did this work closed. Ask for it again.",
                EndedUtc = now,
            };
            _files.Write(ended);
            return ended;
        }
    }

    private AgentJobView View(JobRecord job, bool withResult)
    {
        Worker? here;
        lock (_sync)
        {
            here = _mine.GetValueOrDefault(job.Id)?.Worker;
        }

        if (job.Active() && here != null && here.Attempt == job.Attempt)
        {
            job = here.Over(job); // newer than what was last written
        }

        var now = _clock();
        var status = new AgentJobStatus(job.Id, job.Kind, job.State, job.Completed, job.Total, job.Unit, job.Subscribers.Values.Count(seen => now - seen < SubscriberLife))
        {
            ResultJson = withResult && job.State == AgentJobState.Done ? _files.Result(job.Id) : null,
            ReasonCode = job.ReasonCode ?? (job.Active() ? job.Stopping : null),
            Error = job.Error,
            CheckpointRef = job.CheckpointRef,
            StartedUtc = job.StartedUtc,
            EndedUtc = job.EndedUtc,
        };
        return new AgentJobView(status, job.Active() ? Pace(job.Samples, job.Total, now) : null, job.Attempt);
    }

    private Mine Remember(string jobId, Func<IAgentJobProgress, CancellationToken, Task<object>> work, Action? published, string subscription)
    {
        lock (_sync)
        {
            if (!_mine.TryGetValue(jobId, out var mine))
            {
                _mine[jobId] = mine = new Mine(jobId, work, published);
            }

            mine.Subscriptions.Add(subscription);
            return mine;
        }
    }

    /// <summary>Makes this program the job's worker. Called while the folder is held.</summary>
    private Worker Take(Mine mine, JobRecord job, DateTime now)
    {
        job = job with { Attempt = job.Attempt + 1, State = AgentJobState.Queued, LeaseUtc = now + _lease, Samples = Array.Empty<JobSample>() };
        _files.Write(job);
        var worker = new Worker(this, mine, job.Attempt, job.CheckpointRef);
        lock (_sync)
        {
            mine.Worker = worker;
        }

        return worker;
    }

    private void CancelHere(string jobId)
    {
        Worker? worker;
        lock (_sync)
        {
            worker = _mine.GetValueOrDefault(jobId)?.Worker;
        }

        worker?.Cancel();
    }

    private async Task RunAsync(Worker worker)
    {
        string? result = null, reason = null, error = null;
        var state = AgentJobState.Done;
        try
        {
            worker.Begin();
            result = JsonSerializer.Serialize(await worker.Mine.Work(worker, worker.Token).ConfigureAwait(false), AgentFiles.Results);
            if (result.Length > MaxResultChars)
            {
                (state, reason, error, result) = (AgentJobState.Failed, "result_too_large", "The result is too large. Ask for less at once.", null);
            }
        }
        catch (OperationCanceledException) when (worker.Token.IsCancellationRequested)
        {
            state = AgentJobState.Cancelled;
        }
        catch (Exception ex)
        {
            (state, error) = (AgentJobState.Failed, ex.Message);
            reason = ex switch
            {
                UnauthorizedAccessException => "access_denied",
                DirectoryNotFoundException or DriveNotFoundException => "source_removed",
                IOException => "io_error",
                _ => "failed",
            };
        }

        try
        {
            Publish(worker, state, result, reason, error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The jobs folder cannot be written; the lease runs out and the job is reported as lost.
        }

        Drop(worker.Mine);
    }

    private void Publish(Worker worker, AgentJobState state, string? result, string? reason, string? error)
    {
        using (_files.Enter())
        {
            if (_disposed || _files.Read(worker.Mine.Id) is not { } job || !job.Active() || job.Attempt != worker.Attempt)
            {
                return; // someone else has the job now, or it was ended: this result does not count
            }

            if (state == AgentJobState.Done)
            {
                try
                {
                    worker.Mine.Published?.Invoke();
                    _files.WriteResult(job.Id, result!);
                }
                catch (Exception ex)
                {
                    (state, reason, error) = (AgentJobState.Failed, "not_saved", ex.Message);
                }
            }

            _files.Write(worker.Over(job) with
            {
                State = state,
                ReasonCode = state == AgentJobState.Cancelled ? job.Stopping ?? "cancelled" : reason,
                Error = error,
                EndedUtc = _clock(),
            });
        }
    }

    private void Drop(Mine mine)
    {
        lock (_sync)
        {
            _mine.Remove(mine.Id);
        }
    }

    private void Tick()
    {
        if (Interlocked.Exchange(ref _ticking, 1) == 1)
        {
            return;
        }

        try
        {
            List<Mine> all;
            lock (_sync)
            {
                all = _mine.Values.ToList();
                if (all.Count == 0 && !_disposed)
                {
                    _timer.Change(Timeout.Infinite, Timeout.Infinite);
                }
            }

            foreach (var mine in all)
            {
                try
                {
                    Tend(mine);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The folder is busy or away; the next tick looks again.
                }
            }
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    /// <summary>Looks after one job of this program: renews its lease, notices that it is to stop, or takes it over.</summary>
    private void Tend(Mine mine)
    {
        var now = _clock();
        var worker = mine.Worker;
        if (_files.Read(mine.Id) is not { } job || !job.Active())
        {
            if (worker == null)
            {
                Drop(mine);
            }

            worker?.Cancel(); // it ended without this worker: a program found its lease run out
            return;
        }

        if (worker != null)
        {
            if (job.Attempt != worker.Attempt || job.Stopping != null)
            {
                worker.Cancel();
            }
            else if (job.LeaseUtc - now < _lease * (2.0 / 3) || worker.IsNews(now))
            {
                Renew(mine, worker, now);
            }

            return;
        }

        if (job.LeaseUtc <= now)
        {
            if (Settle(job).Active() && job.Stopping == null)
            {
                TakeOver(mine, now);
            }
        }
        else if (!mine.Subscriptions.Any(job.Subscribers.ContainsKey))
        {
            Drop(mine);
        }
        else if (mine.Subscriptions.Any(s => job.Subscribers.TryGetValue(s, out var seen) && now - seen > _lease))
        {
            Renew(mine, null, now);
        }
    }

    private void Renew(Mine mine, Worker? worker, DateTime now)
    {
        using (_files.Enter())
        {
            if (_files.Read(mine.Id) is not { } job || !job.Active() || (worker != null && job.Attempt != worker.Attempt))
            {
                return;
            }

            job = job with { Subscribers = job.Subscribers.ToDictionary(s => s.Key, s => mine.Subscriptions.Contains(s.Key) ? now : s.Value) };
            if (worker != null)
            {
                worker.Written(now);
                job = worker.Over(job) with
                {
                    LeaseUtc = now + _lease,
                    Stopping = job.Stopping ?? (job.Subscribers.Values.Any(seen => now - seen < SubscriberLife) ? null : "cancelled"),
                };
            }

            _files.Write(job);
        }
    }

    private void TakeOver(Mine mine, DateTime now)
    {
        Worker worker;
        using (_files.Enter())
        {
            if (_files.Read(mine.Id) is not { } job || !job.Active() || job.LeaseUtc > now || job.Stopping != null || !mine.Subscriptions.Any(job.Subscribers.ContainsKey))
            {
                return;
            }

            worker = Take(mine, job, now);
        }

        _ = Task.Run(() => RunAsync(worker));
    }

    private void Leave(Mine mine)
    {
        using (_files.Enter())
        {
            if (_files.Read(mine.Id) is not { } job || !job.Active())
            {
                return;
            }

            var now = _clock();
            var others = job.Subscribers.Where(s => !mine.Subscriptions.Contains(s.Key)).ToDictionary(s => s.Key, s => s.Value);
            var wanted = others.Values.Any(seen => now - seen < SubscriberLife);
            var working = mine.Worker?.Attempt == job.Attempt;
            job = job with { Subscribers = others, Stopping = wanted ? job.Stopping : job.Stopping ?? "cancelled" };
            if (working)
            {
                job = mine.Worker!.Over(job) with { LeaseUtc = now };
                if (!wanted)
                {
                    job = job with { State = AgentJobState.Cancelled, ReasonCode = "program_closed", EndedUtc = now };
                }
            }

            _files.Write(job);
        }
    }

    /// <summary>A job this program works on or waits for, and how to do the work if it has to take over.</summary>
    private sealed class Mine(string id, Func<IAgentJobProgress, CancellationToken, Task<object>> work, Action? published)
    {
        public string Id { get; } = id;

        public Func<IAgentJobProgress, CancellationToken, Task<object>> Work { get; } = work;

        public Action? Published { get; } = published;

        public System.Collections.Concurrent.ConcurrentBag<string> Subscriptions { get; } = new();

        public Worker? Worker { get; set; }
    }

    /// <summary>One run of a job's work in this program: what it reports is kept here and written now and then.</summary>
    private sealed class Worker(AgentJobs owner, Mine mine, int attempt, string? checkpoint) : IAgentJobProgress, IAgentJobCheckpoints
    {
        private readonly object _lock = new();
        private readonly CancellationTokenSource _cancel = new();
        private readonly List<JobSample> _samples = new();
        private AgentJobState _state = AgentJobState.Queued;
        private (long Completed, long Total, string Unit) _at = (0, 0, string.Empty);
        private string? _checkpoint = checkpoint;
        private bool _news;
        private DateTime _written;

        public Mine Mine { get; } = mine;

        public int Attempt { get; } = attempt;

        public string? Last { get; } = checkpoint;

        public CancellationToken Token => _cancel.Token;

        public void Begin()
        {
            lock (_lock)
            {
                (_state, _news) = (AgentJobState.Running, true);
            }
        }

        public void Report(long completed, long total, string unit)
        {
            var now = owner._clock();
            lock (_lock)
            {
                (_at, _news) = ((completed, total, unit), true);
                if (_samples.Count == 0 || now - _samples[^1].Utc >= TimeSpan.FromSeconds(1))
                {
                    _samples.Add(new JobSample(now, completed));
                    if (_samples.Count > MaxSamples)
                    {
                        _samples.RemoveAt(0);
                    }
                }
            }
        }

        public void Save(string reference)
        {
            lock (_lock)
            {
                (_checkpoint, _news) = (reference, true);
            }
        }

        /// <summary>Whether there is something to write, at most once a second.</summary>
        public bool IsNews(DateTime now)
        {
            lock (_lock)
            {
                return _news && now - _written >= TimeSpan.FromSeconds(1);
            }
        }

        /// <summary>The job with what this worker knows about it.</summary>
        public JobRecord Over(JobRecord job)
        {
            lock (_lock)
            {
                return job with { State = _state, Completed = _at.Completed, Total = _at.Total, Unit = _at.Unit, CheckpointRef = _checkpoint, Samples = _samples.ToList() };
            }
        }

        /// <summary>Notes that what is known is about to be written.</summary>
        public void Written(DateTime now)
        {
            lock (_lock)
            {
                (_news, _written) = (false, now);
            }
        }

        /// <summary>Cancels without running the work's own clean-up on the caller, who may hold the jobs folder.</summary>
        public void Cancel() => _ = _cancel.CancelAsync();
    }
}
