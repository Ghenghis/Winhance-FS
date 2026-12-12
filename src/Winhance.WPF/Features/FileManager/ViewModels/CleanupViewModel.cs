using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>One cleanup suggestion in the list, with its tick box.</summary>
    public sealed partial class CleanupItemViewModel : ObservableObject
    {
        [ObservableProperty]
        private bool _isSelected;

        public CleanupItemViewModel(CleanupCandidate candidate)
        {
            Candidate = candidate;
            _isSelected = candidate.Recommended;
        }

        public CleanupCandidate Candidate { get; }

        public string Path => Candidate.Path;

        public string Name => System.IO.Path.GetFileName(Candidate.Path.TrimEnd('\\'));

        public string KindDisplay => CleanupViewModel.Describe(Candidate.Kind);

        public string SizeDisplay => FileItemViewModel.FormatBytes(Candidate.Size);

        public string LastWriteDisplay => Candidate.LastWriteUtc.ToLocalTime().ToString("yyyy-MM-dd");

        public string Reason => Candidate.Reason;

        public string Icon => Candidate.IsDirectory ? "Folder" : "FileOutline";
    }

    /// <summary>
    /// 1.9.0: cleanup suggestions with a preview (the list itself). Nothing is removed until the user ticks items
    /// and chooses "Send to Recycle Bin"; removal goes to the Recycle Bin and can be undone in the File Browser
    /// (Ctrl+Z), sharing its undo history.
    /// </summary>
    public sealed partial class CleanupViewModel : ObservableObject
    {
        /// <summary>Posts a notice when work finishes (plan C12; set by the File Manager).</summary>
        public Action<Winhance.Core.Features.Common.Interfaces.Notice>? Notify { get; set; }

        private readonly ICleanupAdvisor? _advisor;
        private readonly IFileTransferService? _transfers;
        private readonly IFileUndoService? _undo;
        private CancellationTokenSource? _scan;

        [ObservableProperty]
        private bool _isBusy;

        [ObservableProperty]
        private string _status = "Find old installers, temporary files, caches, crash dumps and large files nobody uses. Nothing is removed until you choose.";

        [ObservableProperty]
        private string _selectionSummary = string.Empty;

        public CleanupViewModel(ICleanupAdvisor? advisor, IFileTransferService? transfers, IFileUndoService? undo)
        {
            _advisor = advisor;
            _transfers = transfers;
            _undo = undo;
        }

        public ObservableCollection<CleanupItemViewModel> Items { get; } = new();

        /// <summary>Gets the places that could not be checked.</summary>
        public ObservableCollection<string> Skipped { get; } = new();

        /// <summary>Asks before removing (replaced in tests).</summary>
        internal Func<string, bool> Confirm { get; set; } = message =>
            System.Windows.MessageBox.Show(message, "Send to Recycle Bin", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes;

        /// <summary>Gets or sets the options (tests point them at sandbox folders).</summary>
        internal CleanupOptions? Options { get; set; }

        public static string Describe(CleanupKind kind) => kind switch
        {
            CleanupKind.OldInstaller => "Old installer",
            CleanupKind.TempFile => "Temporary",
            CleanupKind.Cache => "Cache",
            CleanupKind.CrashDump => "Crash dump",
            CleanupKind.LargeUntouched => "Large, unused",
            _ => kind.ToString(),
        };

        [RelayCommand]
        private async Task FindAsync()
        {
            if (IsBusy)
            {
                return; // a removal is running
            }

            if (_advisor == null)
            {
                Status = "Cleanup suggestions are not available.";
                return;
            }

            _scan?.Cancel();
            var cts = _scan = new CancellationTokenSource();
            IsBusy = true;
            Status = "Looking for things to clean up…";
            try
            {
                // A progress report posted just before the end must not overwrite the result (as in the Drive Atlas export).
                var looking = true;
                var report = await _advisor.FindAsync(Options, new Progress<string>(text =>
                {
                    if (looking)
                    {
                        Status = text;
                    }
                }), cts.Token);
                looking = false;
                foreach (var item in Items)
                {
                    item.PropertyChanged -= OnItemChanged;
                }

                Items.Clear();
                foreach (var candidate in report.Suggestions)
                {
                    var item = new CleanupItemViewModel(candidate);
                    item.PropertyChanged += OnItemChanged;
                    Items.Add(item);
                }

                Skipped.Clear();
                foreach (var skipped in report.Skipped)
                {
                    Skipped.Add(skipped);
                }

                Status = report.Suggestions.Count == 0
                    ? "Nothing to clean up."
                    : $"{report.Suggestions.Count} suggestions, {FileItemViewModel.FormatBytes(report.TotalSize)} in all. Recommended items are ticked; review the rest before choosing them.";
                UpdateSummary();
            }
            catch (OperationCanceledException)
            {
                Status = "Stopped.";
            }
            finally
            {
                IsBusy = false;
            }
        }

        [RelayCommand]
        private void Cancel() => _scan?.Cancel();

        [RelayCommand]
        private void SelectAll(string? which)
        {
            foreach (var item in Items)
            {
                item.IsSelected = which switch
                {
                    "None" => false,
                    "Recommended" => item.Candidate.Recommended,
                    _ => true,
                };
            }
        }

        [RelayCommand]
        private void ShowInExplorer(CleanupItemViewModel? item)
        {
            if (item == null)
            {
                return;
            }

            try
            {
                Winhance.WPF.Features.Common.Utilities.Explorer.Select(item.Path);
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Status = $"Could not open Explorer: {ex.Message}";
            }
        }

        /// <summary>Sends the ticked items to the Recycle Bin, after asking; Undo in the File Browser restores them.</summary>
        [RelayCommand]
        private async Task RecycleSelectedAsync()
        {
            if (IsBusy)
            {
                Status = "Wait until the search for suggestions has finished.";
                return;
            }

            var chosen = Items.Where(i => i.IsSelected).ToList();
            if (chosen.Count == 0)
            {
                Status = "Tick the items to send to the Recycle Bin first.";
                return;
            }

            if (_transfers == null)
            {
                Status = "The Recycle Bin is not available.";
                return;
            }

            var size = chosen.Sum(i => i.Candidate.Size);
            var names = string.Join("\n", chosen.Take(8).Select(i => "  " + i.Candidate.Path)) + (chosen.Count > 8 ? $"\n  and {chosen.Count - 8} more" : string.Empty);
            if (!Confirm($"Send {chosen.Count} item(s), {FileItemViewModel.FormatBytes(size)}, to the Recycle Bin?\n\n{names}\n\nYou can restore them with Undo (Ctrl+Z) in the File Browser, or from the Recycle Bin."))
            {
                Status = "Nothing was removed.";
                return;
            }

            IsBusy = true;
            var started = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = await _transfers.RecycleAsync(chosen.Select(i => i.Path).ToList());
                if (result.Undo != null)
                {
                    _undo?.Record(result.Undo with { Description = $"Clean up {result.Recycled.Count} item(s)" });
                }

                var recycled = new HashSet<string>(result.Recycled, StringComparer.OrdinalIgnoreCase);
                foreach (var item in chosen.Where(i => recycled.Contains(System.IO.Path.GetFullPath(i.Path))))
                {
                    item.PropertyChanged -= OnItemChanged;
                    Items.Remove(item);
                }

                var freed = chosen.Where(i => recycled.Contains(System.IO.Path.GetFullPath(i.Path))).Sum(i => i.Candidate.Size);
                Status = result.Errors.Count == 0
                    ? $"Sent {result.Recycled.Count} item(s), {FileItemViewModel.FormatBytes(freed)}, to the Recycle Bin. Undo (Ctrl+Z) in the File Browser brings them back."
                    : $"Sent {result.Recycled.Count} item(s) to the Recycle Bin; {result.Errors.Count} could not be removed (in use?): {result.Errors[0]}";
                UpdateSummary();
                Notify?.Invoke(new Winhance.Core.Features.Common.Interfaces.Notice(
                    Winhance.Core.Features.Common.Interfaces.NoticeKind.CleanFinished, "Clean-up finished", Status, started.Elapsed)
                {
                    Bytes = freed, // for the weekly report (Z14)
                    Items = result.Recycled.Count,
                });
            }
            finally
            {
                IsBusy = false;
            }
        }

        private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(CleanupItemViewModel.IsSelected))
            {
                UpdateSummary();
            }
        }

        private void UpdateSummary()
        {
            var chosen = Items.Where(i => i.IsSelected).ToList();
            SelectionSummary = chosen.Count == 0
                ? string.Empty
                : $"{chosen.Count} ticked, {FileItemViewModel.FormatBytes(chosen.Sum(i => i.Candidate.Size))}";
        }
    }
}
