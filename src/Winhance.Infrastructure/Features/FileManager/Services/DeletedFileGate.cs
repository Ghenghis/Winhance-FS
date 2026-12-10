using System;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// One deleted-file operation at a time (the engine has one cancel switch for all of them), where the user comes
/// first: a background check enters only when nothing runs and nobody waits, and a user's scan or recovery that
/// arrives meanwhile stops it and takes over as soon as it has stopped.
/// </summary>
internal sealed class DeletedFileGate
{
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly object _lock = new();
    private int _userWaiting;
    private CancellationTokenSource? _background;

    /// <summary>For the user's own scan or recovery: stops a background check holding the gate, then waits for it.</summary>
    public async Task<IDisposable> EnterAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            _userWaiting++;
            _background?.Cancel();
        }

        try
        {
            await _one.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                _userWaiting--;
            }
        }

        return new Lease(this, null);
    }

    /// <summary>
    /// For a background check: the lease when the gate is free and no user operation waits, otherwise null (never
    /// waits). The lease's <see cref="BackgroundLease.Yield"/> token is cancelled when a user operation arrives.
    /// </summary>
    public BackgroundLease? TryEnterBackground()
    {
        if (!_one.Wait(0))
        {
            return null;
        }

        lock (_lock)
        {
            if (_userWaiting > 0)
            {
                _one.Release();
                return null;
            }

            _background = new CancellationTokenSource();
            return new BackgroundLease(this, _background);
        }
    }

    /// <summary>True while an operation holds the gate (tests).</summary>
    public bool Busy => _one.CurrentCount == 0;

    private void Exit(CancellationTokenSource? background)
    {
        if (background != null)
        {
            lock (_lock)
            {
                if (ReferenceEquals(_background, background))
                {
                    _background = null;
                }
            }

            background.Dispose();
        }

        _one.Release();
    }

    internal class Lease(DeletedFileGate gate, CancellationTokenSource? background) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                gate.Exit(background);
            }
        }
    }

    /// <summary>The gate held by a background check.</summary>
    internal sealed class BackgroundLease : Lease
    {
        internal BackgroundLease(DeletedFileGate gate, CancellationTokenSource background)
            : base(gate, background) => Yield = background.Token;

        /// <summary>Gets a token that is cancelled when the user's own scan or recovery wants the gate.</summary>
        public CancellationToken Yield { get; }
    }
}
