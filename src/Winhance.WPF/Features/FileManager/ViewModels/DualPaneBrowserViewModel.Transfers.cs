using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>One copy or move in the transfers panel: progress, pause / resume, cancel and its conflict prompt.</summary>
    public sealed partial class TransferJobViewModel : ObservableObject
    {
        private TaskCompletionSource<ConflictChoice>? _pendingConflict;

        [ObservableProperty]
        private double _percent;

        [ObservableProperty]
        private string _detail = "Waiting for the transfer before it…";

        [ObservableProperty]
        private string _state = "Queued";

        [ObservableProperty]
        private bool _isActive = true;

        [ObservableProperty]
        private bool _isPaused;

        [ObservableProperty]
        private bool _succeeded;

        [ObservableProperty]
        private bool _hasConflict;

        [ObservableProperty]
        private string _conflictText = string.Empty;

        [ObservableProperty]
        private bool _canReplace;

        [ObservableProperty]
        private bool _applyToAll;

        public TransferJobViewModel(string title)
        {
            Title = title;
        }

        /// <summary>Gets what the job does ("Copy 3 items to D:\Backup").</summary>
        public string Title { get; }

        /// <summary>Gets the pause switch passed to the engine.</summary>
        public PauseGate Pause { get; } = new();

        /// <summary>Gets the job's cancellation.</summary>
        public CancellationTokenSource Cancellation { get; } = new();

        /// <summary>Gets the choice made with "Do this for all conflicts", if any.</summary>
        internal ConflictChoice? Remembered { get; private set; }

        [RelayCommand]
        private void TogglePause()
        {
            if (!IsActive)
            {
                return;
            }

            if (Pause.IsPaused)
            {
                Pause.Resume();
                IsPaused = false;
                State = HasConflict ? "Waiting for your choice" : "Running";
            }
            else
            {
                Pause.Pause();
                IsPaused = true;
                State = "Paused";
            }
        }

        [RelayCommand]
        private void Cancel()
        {
            if (!IsActive)
            {
                return;
            }

            State = "Cancelling…";
            Cancellation.Cancel();
            Pause.Resume();
            _pendingConflict?.TrySetResult(ConflictChoice.Cancel);
        }

        /// <summary>Answers the conflict prompt: "Replace", "Skip", "KeepBoth" or "Cancel".</summary>
        [RelayCommand]
        private void Resolve(string? choice)
        {
            if (!Enum.TryParse<ConflictChoice>(choice, out var parsed) || _pendingConflict == null)
            {
                return;
            }

            if (ApplyToAll && parsed != ConflictChoice.Cancel)
            {
                Remembered = parsed;
            }

            HasConflict = false;
            State = parsed == ConflictChoice.Cancel ? "Cancelling…" : "Running";
            var pending = _pendingConflict;
            _pendingConflict = null;
            pending.TrySetResult(parsed);
        }

        internal void Ask(TransferConflict conflict, TaskCompletionSource<ConflictChoice> answer)
        {
            _pendingConflict = answer;
            var kind = conflict.IsDirectory ? "A folder" : "A file";
            var name = Path.GetFileName(conflict.DestinationPath);
            ConflictText = conflict.IsDirectory
                ? $"{kind} named \"{name}\" is already in {Path.GetDirectoryName(conflict.DestinationPath)}."
                : $"\"{name}\" is already in {Path.GetDirectoryName(conflict.DestinationPath)}: {FileItemViewModel.FormatBytes(conflict.DestinationSize)}, {conflict.DestinationModified:yyyy-MM-dd HH:mm}. "
                  + $"The new one: {FileItemViewModel.FormatBytes(conflict.SourceSize)}, {conflict.SourceModified:yyyy-MM-dd HH:mm}.";
            CanReplace = conflict.CanReplace;
            HasConflict = true;
            State = "Waiting for your choice";
        }

        internal void Started() => State = "Running";

        internal void Update(TransferProgress p)
        {
            if (!IsActive)
            {
                return;
            }

            Percent = p.Percent;
            var parts = new List<string> { $"{p.ItemsDone} of {p.ItemsTotal} items" };
            if (p.BytesTotal > 0)
            {
                parts.Add($"{FileItemViewModel.FormatBytes(p.BytesDone)} of {FileItemViewModel.FormatBytes(p.BytesTotal)}");
            }

            if (p.BytesPerSecond > 0 && !IsPaused)
            {
                parts.Add($"{FileItemViewModel.FormatBytes((long)p.BytesPerSecond)}/s");
            }

            if (p.Remaining is { } left && !IsPaused && p.BytesDone < p.BytesTotal)
            {
                parts.Add(left.TotalHours >= 1 ? $"{(int)left.TotalHours}:{left:mm\\:ss} left" : $"{left:m\\:ss} left");
            }

            if (!string.IsNullOrEmpty(p.CurrentItem) && p.ItemsDone < p.ItemsTotal)
            {
                parts.Add(p.CurrentItem);
            }

            Detail = string.Join(" · ", parts);
        }

        internal void Finished(string summary, bool succeeded, bool cancelled)
        {
            IsActive = false;
            IsPaused = false;
            HasConflict = false;
            Succeeded = succeeded;
            Percent = succeeded ? 100 : Percent;
            State = cancelled ? "Cancelled" : succeeded ? "Done" : "Finished with problems";
            Detail = summary;
        }
    }

    /// <summary>
    /// 1.8.0: copy / move queue (transfers panel with progress, pause, cancel and conflict prompts) and one undo
    /// history (Ctrl+Z) for copy, move, paste, rename, new folder and delete.
    /// </summary>
    public partial class DualPaneBrowserViewModel
    {
        private static readonly TimeSpan KeepFinishedJob = TimeSpan.FromSeconds(6);
        private readonly SemaphoreSlim _transferLane = new(1, 1);
        private IFileTransferService? _transfers;
        private IFileUndoService? _undo;

        [ObservableProperty]
        private bool _hasTransfers;

        [ObservableProperty]
        private bool _canUndo;

        [ObservableProperty]
        private string _undoToolTip = "Nothing to undo";

        /// <summary>Gets the transfers panel: running, queued and recently finished copies and moves.</summary>
        public ObservableCollection<TransferJobViewModel> Transfers { get; } = new();

        private IFileTransferService TransferEngine => _transfers ??= _serviceProvider?.GetService<IFileTransferService>() ?? new FileTransferService();

        private IFileUndoService UndoHistory
        {
            get
            {
                if (_undo == null)
                {
                    _undo = _serviceProvider?.GetService<IFileUndoService>() ?? new FileUndoService(_serviceProvider?.GetService<IForensicsService>());
                    _undo.Changed += (_, _) => OnUi(RefreshUndoState);
                    RefreshUndoState();
                }

                return _undo;
            }
        }

        /// <summary>Uses a transfer engine and undo history (tests pass them directly; the app uses DI).</summary>
        public void UseFileServices(IFileTransferService? transfers, IFileUndoService? undo)
        {
            _transfers = transfers;
            if (undo != null)
            {
                _undo = undo;
                _undo.Changed += (_, _) => OnUi(RefreshUndoState);
                RefreshUndoState();
            }
        }

        /// <summary>Ctrl+Z: reverses the most recent copy, move, paste, rename, new folder or delete.</summary>
        [RelayCommand]
        private async Task UndoLastAsync()
        {
            if (!UndoHistory.CanUndo)
            {
                StatusMessage = "Nothing to undo";
                return;
            }

            StatusMessage = $"Undoing: {UndoHistory.NextDescription}…";
            UndoResult? result;
            try
            {
                result = await UndoHistory.UndoAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusMessage = $"Undo failed: {ex.Message}";
                return;
            }

            if (result == null)
            {
                StatusMessage = "Nothing to undo";
                return;
            }

            StatusMessage = result.Problems.Count == 0
                ? $"Undone: {result.Description}"
                : $"Undid {result.Undone} of {result.Undone + result.Problems.Count} step(s) of \"{result.Description}\". Kept: {string.Join(" ", result.Problems.Take(3))}";
            await RefreshAsync();
        }

        /// <summary>Removes a finished job from the transfers panel.</summary>
        [RelayCommand]
        private void DismissTransfer(TransferJobViewModel? job)
        {
            if (job is { IsActive: false })
            {
                Transfers.Remove(job);
                HasTransfers = Transfers.Count > 0;
            }
        }

        /// <summary>Removes every finished job from the transfers panel.</summary>
        [RelayCommand]
        private void ClearFinishedTransfers()
        {
            foreach (var job in Transfers.Where(j => !j.IsActive).ToList())
            {
                Transfers.Remove(job);
            }

            HasTransfers = Transfers.Count > 0;
        }

        private static void OnUi(Action action)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess())
            {
                action();
            }
            else
            {
                dispatcher.Invoke(action);
            }
        }

        private void RefreshUndoState()
        {
            if (_undo == null)
            {
                return;
            }

            CanUndo = _undo.CanUndo;
            UndoToolTip = _undo.NextDescription is { } next ? $"Undo: {next} (Ctrl+Z)" : "Nothing to undo";
        }

        /// <summary>
        /// Queues a copy or move and waits for it: jobs run one at a time, each shown in the transfers panel. The
        /// result is added to the undo history. Returns null if the job could not run at all.
        /// </summary>
        private async Task<TransferResult?> RunTransferAsync(TransferKind kind, IReadOnlyList<string> sources, string destination)
        {
            var title = $"{(kind == TransferKind.Move ? "Move" : "Copy")} {FileTransferService.Describe(sources)} to {destination}";
            var job = new TransferJobViewModel(title);
            Transfers.Add(job);
            HasTransfers = true;
            await _transferLane.WaitAsync();
            try
            {
                if (job.Cancellation.IsCancellationRequested)
                {
                    job.Finished("Cancelled before it started", false, true);
                    return null;
                }

                job.Started();
                var progress = new Progress<TransferProgress>(job.Update);
                var result = await TransferEngine.TransferAsync(
                    new TransferRequest(kind, sources, destination),
                    conflict => AskAsync(job, conflict),
                    progress,
                    job.Pause,
                    job.Cancellation.Token);
                if (result.Undo != null)
                {
                    UndoHistory.Record(result.Undo);
                }

                job.Finished(Summarize(result, destination), result.Failed == 0 && !result.Cancelled, result.Cancelled);
                return result;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                job.Finished(ex.Message, false, false);
                return null;
            }
            finally
            {
                _transferLane.Release();
                if (job.Succeeded)
                {
                    _ = RemoveLaterAsync(job);
                }
            }
        }

        private async Task RemoveLaterAsync(TransferJobViewModel job)
        {
            await Task.Delay(KeepFinishedJob);
            OnUi(() =>
            {
                Transfers.Remove(job);
                HasTransfers = Transfers.Count > 0;
            });
        }

        /// <summary>Shows the conflict prompt in the job's row and waits for the answer (or a cancel).</summary>
        private static async Task<ConflictChoice> AskAsync(TransferJobViewModel job, TransferConflict conflict)
        {
            if (job.Remembered is { } remembered && (remembered != ConflictChoice.Replace || conflict.CanReplace))
            {
                return remembered;
            }

            var answer = new TaskCompletionSource<ConflictChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = job.Cancellation.Token.Register(() => answer.TrySetResult(ConflictChoice.Cancel));
            OnUi(() => job.Ask(conflict, answer));
            return await answer.Task.ConfigureAwait(false);
        }

        /// <summary>One line for the status bar and the job's row.</summary>
        internal static string Summarize(TransferResult result, string destination)
        {
            var verb = result.Kind == TransferKind.Move ? "Moved" : "Copied";
            var text = $"{verb} {result.Done} item(s) to {destination}";
            if (result.Skipped > 0)
            {
                text += $", skipped {result.Skipped}";
            }

            if (result.Failed > 0)
            {
                text += $"; {result.Failed} failed: {string.Join("; ", result.Items.Where(i => i.Outcome == TransferOutcome.Failed).Select(i => i.Error).Take(3))}";
            }

            if (result.Cancelled)
            {
                text += " (cancelled)";
            }

            if (result.SkippedLinks > 0)
            {
                // Linked folders and files (junctions, symbolic links) are not followed, so the copy is not complete.
                text += $". {result.SkippedLinks} linked item(s) inside the copied folders were not copied (links are never followed)";
            }

            if (result.Undo != null)
            {
                text += ". Ctrl+Z undoes it";
            }

            return text;
        }

        private void RecordUndo(UndoEntry entry) => UndoHistory.Record(entry);
    }
}
