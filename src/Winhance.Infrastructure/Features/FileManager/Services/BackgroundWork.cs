using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>The list of background jobs and the pause switch (plan C11). Thread-safe.</summary>
public sealed class BackgroundWork : IBackgroundWork
{
    private readonly object _gate = new();
    private readonly List<Handle> _jobs = new();
    private readonly ILogService? _log;
    private CancellationTokenSource _pause = new();
    private TaskCompletionSource _resumed = Resumed();
    private readonly TaskCompletionSource _shown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _next;

    public BackgroundWork(ILogService? log = null) => _log = log;

    public event EventHandler? Changed;

    public IReadOnlyList<BackgroundJob> Running
    {
        get
        {
            lock (_gate)
            {
                return _jobs.Select(j => j.Job).ToList();
            }
        }
    }

    public bool IsPaused
    {
        get
        {
            lock (_gate)
            {
                return _pause.IsCancellationRequested;
            }
        }
    }

    public Task AppShown => _shown.Task;

    public void MarkAppShown() => _shown.TrySetResult();

    /// <summary>Waits until the main window is shown, at most <paramref name="limit"/> (tests and the MCP server
    /// have no window).</summary>
    internal static async Task WhenAppShownAsync(IBackgroundWork? work, TimeSpan limit, CancellationToken ct)
    {
        if (work == null)
        {
            return;
        }

        try
        {
            await work.AppShown.WaitAsync(limit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // no window: go ahead
        }
    }

    public IBackgroundJobHandle Begin(string title)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        Handle handle;
        lock (_gate)
        {
            handle = new Handle(this, new BackgroundJob(++_next, title, null, null), _pause.Token);
            _jobs.Add(handle);
        }

        Raise();
        return handle;
    }

    public void Pause()
    {
        CancellationTokenSource toCancel;
        lock (_gate)
        {
            if (_pause.IsCancellationRequested)
            {
                return;
            }

            toCancel = _pause;
            _resumed = Resumed();
        }

        _log?.Log(LogLevel.Info, "Background work paused by the user.");
        toCancel.Cancel();
        Raise();
    }

    public void Resume()
    {
        TaskCompletionSource resumed;
        lock (_gate)
        {
            if (!_pause.IsCancellationRequested)
            {
                return;
            }

            _pause.Dispose();
            _pause = new CancellationTokenSource();
            resumed = _resumed;
        }

        _log?.Log(LogLevel.Info, "Background work resumed.");
        resumed.TrySetResult();
        Raise();
    }

    public Task WaitWhilePausedAsync(CancellationToken ct = default)
    {
        Task wait;
        lock (_gate)
        {
            if (!_pause.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            wait = _resumed.Task;
        }

        return wait.WaitAsync(ct);
    }

    private static TaskCompletionSource Resumed() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private void Update(Handle handle, double? progress, string? detail)
    {
        lock (_gate)
        {
            if (!_jobs.Contains(handle))
            {
                return;
            }

            handle.Job = handle.Job with { Progress = progress is { } p ? Math.Clamp(p, 0, 1) : null, Detail = detail };
        }

        Raise();
    }

    private void End(Handle handle)
    {
        bool removed;
        lock (_gate)
        {
            removed = _jobs.Remove(handle);
        }

        if (removed)
        {
            Raise();
        }
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>Shows a content index build's progress on <paramref name="job"/>.</summary>
    internal static IProgress<ContentBuildProgress> ContentProgress(IBackgroundJobHandle job) => new Inline(p => job.Report(
        p.Phase == 1 && p.Total > 0 ? (double)p.Done / p.Total : null,
        p.Phase switch
        {
            0 => $"finding files, {p.Total:N0} so far",
            1 => $"{p.Done:N0} of {p.Total:N0} files",
            _ => "saving",
        }));

    /// <summary>Reports on the calling thread (Progress&lt;T&gt; would post to the UI thread).</summary>
    private sealed class Inline(Action<ContentBuildProgress> report) : IProgress<ContentBuildProgress>
    {
        public void Report(ContentBuildProgress value) => report(value);
    }

    private sealed class Handle(BackgroundWork owner, BackgroundJob job, CancellationToken paused) : IBackgroundJobHandle
    {
        public BackgroundJob Job { get; set; } = job;

        public CancellationToken Paused { get; } = paused;

        public void Report(double? progress, string? detail = null) => owner.Update(this, progress, detail);

        public void Dispose() => owner.End(this);
    }
}
