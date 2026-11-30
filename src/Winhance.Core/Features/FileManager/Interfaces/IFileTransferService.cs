using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>
/// Copies, moves and recycles files and folders for the File Browser: off the UI thread, with progress, pause,
/// cancel and a choice when a name already exists. Folders are never copied through junctions or links, folders
/// moved to another drive are verified before the original is removed, and nothing is ever overwritten in place:
/// a replaced item goes to the Recycle Bin first. Every run returns an <see cref="UndoEntry"/> for what it did.
/// </summary>
public interface IFileTransferService
{
    /// <summary>Copies or moves <see cref="TransferRequest.Sources"/> into <see cref="TransferRequest.Destination"/>.</summary>
    /// <param name="request">What to transfer and where.</param>
    /// <param name="resolveConflict">
    /// Called when an item of the same name already exists in the destination (except when copying into the folder
    /// the item comes from, which always keeps both, like Explorer). Returning <see cref="ConflictChoice.Cancel"/>
    /// stops the transfer.
    /// </param>
    /// <param name="progress">Receives progress after each file (and during large files).</param>
    /// <param name="pause">Optional gate: while paused, the transfer waits between and inside files.</param>
    /// <param name="cancellationToken">Stops the transfer; items already transferred stay.</param>
    Task<TransferResult> TransferAsync(
        TransferRequest request,
        Func<TransferConflict, Task<ConflictChoice>> resolveConflict,
        IProgress<TransferProgress>? progress = null,
        PauseGate? pause = null,
        CancellationToken cancellationToken = default);

    /// <summary>Sends files and folders to the Recycle Bin.</summary>
    Task<RecycleResult> RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken = default);
}

/// <summary>Copy or move.</summary>
public enum TransferKind
{
    Copy,
    Move,
}

/// <summary>What to do when the destination already has an item of the same name.</summary>
public enum ConflictChoice
{
    /// <summary>Send the existing item to the Recycle Bin, then transfer (files only).</summary>
    Replace,

    /// <summary>Leave both as they are; the source is not transferred.</summary>
    Skip,

    /// <summary>Transfer under a new name: "name (1).ext".</summary>
    KeepBoth,

    /// <summary>Stop the whole transfer.</summary>
    Cancel,
}

/// <summary>What a transfer did with one item.</summary>
public enum TransferOutcome
{
    Done,
    Skipped,
    Failed,
}

/// <summary>A copy or move of some items into a folder.</summary>
public sealed record TransferRequest(TransferKind Kind, IReadOnlyList<string> Sources, string Destination);

/// <summary>An item that already exists in the destination.</summary>
public sealed record TransferConflict(
    string SourcePath,
    string DestinationPath,
    bool IsDirectory,
    long SourceSize,
    DateTime SourceModified,
    long DestinationSize,
    DateTime DestinationModified)
{
    /// <summary>Gets a value indicating whether <see cref="ConflictChoice.Replace"/> is offered (files only).</summary>
    public bool CanReplace => !IsDirectory;
}

/// <summary>Progress of a transfer.</summary>
public sealed record TransferProgress(
    int ItemsDone,
    int ItemsTotal,
    long BytesDone,
    long BytesTotal,
    string CurrentItem,
    double BytesPerSecond)
{
    /// <summary>Gets the share done, 0 to 100.</summary>
    public double Percent => BytesTotal > 0 ? Math.Min(100, BytesDone * 100.0 / BytesTotal) : (ItemsTotal > 0 ? ItemsDone * 100.0 / ItemsTotal : 0);

    /// <summary>Gets the estimated time left, when the speed is known.</summary>
    public TimeSpan? Remaining => BytesPerSecond > 0 && BytesTotal >= BytesDone ? TimeSpan.FromSeconds((BytesTotal - BytesDone) / BytesPerSecond) : null;
}

/// <summary>One item of a transfer.</summary>
public sealed record TransferItemResult(string Source, string? Destination, TransferOutcome Outcome, string? Error);

/// <summary>What a transfer did.</summary>
public sealed record TransferResult(
    TransferKind Kind,
    IReadOnlyList<TransferItemResult> Items,
    int SkippedLinks,
    bool Cancelled,
    UndoEntry? Undo)
{
    /// <summary>Gets the number of items transferred.</summary>
    public int Done => Count(TransferOutcome.Done);

    /// <summary>Gets the number of items skipped.</summary>
    public int Skipped => Count(TransferOutcome.Skipped);

    /// <summary>Gets the number of items that failed.</summary>
    public int Failed => Count(TransferOutcome.Failed);

    private int Count(TransferOutcome outcome)
    {
        var n = 0;
        foreach (var item in Items)
        {
            if (item.Outcome == outcome)
            {
                n++;
            }
        }

        return n;
    }
}

/// <summary>What a recycle did.</summary>
public sealed record RecycleResult(IReadOnlyList<string> Recycled, IReadOnlyList<string> Errors, UndoEntry? Undo);

/// <summary>
/// A pause switch shared by the UI and a running transfer: <see cref="Pause"/> makes the transfer wait at the next
/// safe point (between files, or between chunks of a large file) until <see cref="Resume"/>.
/// </summary>
public sealed class PauseGate
{
    private readonly object _lock = new();
    private TaskCompletionSource _resumed = CompletedSource();

    /// <summary>Raised when the gate is paused or resumed.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether the gate is paused.</summary>
    public bool IsPaused
    {
        get
        {
            lock (_lock)
            {
                return !_resumed.Task.IsCompleted;
            }
        }
    }

    /// <summary>Pauses at the next safe point.</summary>
    public void Pause()
    {
        lock (_lock)
        {
            if (_resumed.Task.IsCompleted)
            {
                _resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Lets a paused transfer continue.</summary>
    public void Resume()
    {
        lock (_lock)
        {
            _resumed.TrySetResult();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Waits while paused (returns at once when not paused).</summary>
    public Task WaitAsync(CancellationToken cancellationToken)
    {
        Task task;
        lock (_lock)
        {
            task = _resumed.Task;
        }

        return task.IsCompleted ? Task.CompletedTask : task.WaitAsync(cancellationToken);
    }

    /// <summary>Blocks the calling thread while paused (for synchronous copy loops).</summary>
    public void Wait(CancellationToken cancellationToken)
    {
        Task task;
        lock (_lock)
        {
            task = _resumed.Task;
        }

        if (!task.IsCompleted)
        {
            task.Wait(cancellationToken);
        }
    }

    private static TaskCompletionSource CompletedSource()
    {
        var source = new TaskCompletionSource();
        source.SetResult();
        return source;
    }
}
