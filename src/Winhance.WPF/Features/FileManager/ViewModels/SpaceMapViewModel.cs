using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.Controls;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// 1.9.0: a space map (treemap) of a drive or folder from the search index, without scanning the disk.
    /// Double-click a folder to go in, Up / the path to go back; the selected item can go to the Recycle Bin
    /// (asks first; Undo in the File Browser brings it back).
    /// </summary>
    public sealed partial class SpaceMapViewModel : ObservableObject
    {
        /// <summary>How many items one level shows (the rest are summed up as "Other").</summary>
        public const int Limit = 200;

        private readonly INexusIndexerService? _index;
        private readonly IFileTransferService? _transfers;
        private readonly IFileUndoService? _undo;
        private readonly Stack<string?> _back = new();

        [ObservableProperty]
        private string? _currentFolder;

        [ObservableProperty]
        private TreeMapItem? _selected;

        [ObservableProperty]
        private bool _isBusy;

        [ObservableProperty]
        private string _status = "Shows what takes the space on your indexed drives, from the search index (no disk scan).";

        [ObservableProperty]
        private string _total = string.Empty;

        public SpaceMapViewModel(INexusIndexerService? index, IFileTransferService? transfers, IFileUndoService? undo)
        {
            _index = index;
            _transfers = transfers;
            _undo = undo;
        }

        /// <summary>Gets what is directly inside <see cref="CurrentFolder"/> (the indexed drives at the top).</summary>
        public ObservableCollection<TreeMapItem> Items { get; } = new();

        /// <summary>Gets the kinds the map shows, largest first, for its legend.</summary>
        public ObservableCollection<AtlasKind> Legend { get; } = new();

        /// <summary>Gets the path from the top to <see cref="CurrentFolder"/>.</summary>
        public ObservableCollection<TreeMapItem> Crumbs { get; } = new();

        /// <summary>Gets a value indicating whether Up can go anywhere.</summary>
        public bool CanGoUp => CurrentFolder != null;

        /// <summary>Asks before removing (replaced in tests).</summary>
        internal Func<string, bool> Confirm { get; set; } = message =>
            System.Windows.MessageBox.Show(message, "Send to Recycle Bin", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes;

        /// <summary>Shows the indexed drives (loads the saved index when needed).</summary>
        [RelayCommand]
        private Task ShowTopAsync()
        {
            _back.Clear();
            return LoadAsync(null);
        }

        /// <summary>Goes into a folder (double-click or Enter).</summary>
        [RelayCommand]
        private async Task OpenAsync(TreeMapItem? item)
        {
            if (item is not { IsDirectory: true } || string.IsNullOrEmpty(item.Path))
            {
                return;
            }

            _back.Push(CurrentFolder);
            await LoadAsync(item.Path);
        }

        [RelayCommand]
        private Task UpAsync()
        {
            if (CurrentFolder == null)
            {
                return Task.CompletedTask;
            }

            var parent = _back.Count > 0 ? _back.Pop() : Path.GetDirectoryName(CurrentFolder.TrimEnd('\\'));
            return LoadAsync(parent);
        }

        /// <summary>Jumps to a folder on the path.</summary>
        [RelayCommand]
        private Task OpenCrumbAsync(TreeMapItem? crumb)
        {
            _back.Clear();
            return LoadAsync(crumb?.Path is { Length: > 0 } path ? path : null);
        }

        [RelayCommand]
        private void ShowInExplorer(TreeMapItem? item)
        {
            item ??= Selected;
            if (item == null || string.IsNullOrEmpty(item.Path))
            {
                return;
            }

            try
            {
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true, ArgumentList = { "/select,", item.Path } });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                Status = $"Could not open Explorer: {ex.Message}";
            }
        }

        /// <summary>Sends the selected file or folder to the Recycle Bin (asks first).</summary>
        [RelayCommand]
        private async Task RecycleAsync(TreeMapItem? item)
        {
            item ??= Selected;
            if (item == null || string.IsNullOrEmpty(item.Path) || item.Category == OtherCategory)
            {
                Status = "Select a file or folder in the map or the list first.";
                return;
            }

            if (_transfers == null)
            {
                Status = "The Recycle Bin is not available.";
                return;
            }

            if (Path.GetPathRoot(item.Path) is { } root && string.Equals(root.TrimEnd('\\'), item.Path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                Status = "A whole drive cannot be sent to the Recycle Bin.";
                return;
            }

            if (!Confirm($"Send \"{item.Name}\" ({FileItemViewModel.FormatBytes(item.Size)}) to the Recycle Bin?\n\n{item.Path}\n\nUndo (Ctrl+Z) in the File Browser brings it back."))
            {
                Status = "Nothing was removed.";
                return;
            }

            IsBusy = true;
            try
            {
                var result = await _transfers.RecycleAsync(new[] { item.Path });
                if (result.Undo != null)
                {
                    _undo?.Record(result.Undo);
                }

                if (result.Errors.Count > 0)
                {
                    Status = $"\"{item.Name}\" was not removed: {result.Errors[0]}";
                    return;
                }

                // The index still lists it until it is rebuilt; the map shows the change now.
                Items.Remove(item);
                Selected = null;
                Status = $"Sent \"{item.Name}\" ({FileItemViewModel.FormatBytes(item.Size)}) to the Recycle Bin.";
                Total = $"{FileItemViewModel.FormatBytes(Items.Sum(i => i.Size))} shown";
            }
            finally
            {
                IsBusy = false;
            }
        }

        private const string OtherCategory = "Other";

        partial void OnCurrentFolderChanged(string? value) => OnPropertyChanged(nameof(CanGoUp));

        private int _load;

        /// <summary>
        /// Colours each box by what most of it is (pictures, video, ...), from one pass over the index. The map is
        /// already shown; a failure here only leaves the default colours.
        /// </summary>
        private async Task ColourByKindAsync(string? folder, int load)
        {
            try
            {
                var kinds = await _index!.GetChildKindsAsync(folder);
                if (load != _load || kinds?.Scopes == null)
                {
                    return;
                }

                var byPath = kinds.Scopes.ToDictionary(s => s.Path.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase);
                var items = Items.ToList();
                Items.Clear();
                var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var item in items)
                {
                    if (byPath.TryGetValue(item.Path.TrimEnd('\\'), out var scope) && scope.Kinds.Count > 0)
                    {
                        var top = scope.Kinds.MaxBy(k => k.Size)!;
                        item.Fill = DriveAtlasViewModel.BrushOf(top.Kind);
                        item.KindTitle = DriveAtlasViewModel.TitleOf(top.Kind);
                        foreach (var k in scope.Kinds.Where(k => k.Size > 0))
                        {
                            totals[k.Kind] = totals.GetValueOrDefault(k.Kind) + k.Size;
                        }
                    }

                    Items.Add(item); // re-added so the map draws the new colours
                }

                Legend.Clear();
                var sum = totals.Values.Sum();
                var holder = new AtlasDrive(new NexusKindScope(CurrentFolder ?? string.Empty, sum, 0, Array.Empty<NexusKindTotal>(), Array.Empty<NexusTypeTotal>(), 0));
                foreach (var (kind, size) in totals.OrderByDescending(t => t.Value))
                {
                    Legend.Add(new AtlasKind(holder, kind, size, 0, sum > 0 ? (double)size / sum : 0));
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                Legend.Clear();
            }
        }

        private async Task LoadAsync(string? folder)
        {
            var load = ++_load; // only the newest navigation may fill the map
            if (_index is not { IsAvailable: true })
            {
                Status = _index?.UnavailableReason ?? "The search engine is not available.";
                return;
            }

            IsBusy = true;
            try
            {
                if (!_index.HasIndex)
                {
                    Status = "Loading the search index…";
                    await _index.LoadSavedIndexAsync();
                }

                if (!_index.HasIndex)
                {
                    Status = "There is no search index yet: build it in File Manager → Search, then come back.";
                    return;
                }

                var report = await _index.GetFolderSizesAsync(folder, largest: false, limit: Limit);
                if (load != _load)
                {
                    return;
                }

                Items.Clear();
                foreach (var row in report.Results.Where(r => r.Size > 0))
                {
                    Items.Add(new TreeMapItem
                    {
                        Name = row.Name,
                        Path = row.Path,
                        Size = row.Size,
                        ItemCount = (int)Math.Min(int.MaxValue, row.Files),
                        IsDirectory = row.IsDirectory,
                        Category = row.IsDirectory ? "Folder" : Path.GetExtension(row.Name),
                    });
                }

                var shown = Items.Sum(i => i.Size);
                if (report.Size > shown && folder != null)
                {
                    Items.Add(new TreeMapItem { Name = "Other (smaller items)", Size = report.Size - shown, Category = OtherCategory });
                }

                CurrentFolder = report.Folder ?? folder;
                Selected = null;
                BuildCrumbs();
                await ColourByKindAsync(folder, load);
                Total = $"{FileItemViewModel.FormatBytes(report.Size)} in {report.Files:N0} files";
                Status = (report.Complete ? string.Empty : "Some sizes are not in the index (it was read without administrator rights), so totals can be low. ") +
                         (CurrentFolder == null ? "Double-click a drive or folder to go in." : "Double-click a folder to go in; select an item to send it to the Recycle Bin.");
            }
            catch (InvalidOperationException ex)
            {
                if (load == _load)
                {
                    Status = ex.Message;
                }
            }
            finally
            {
                if (load == _load)
                {
                    IsBusy = false;
                }
            }
        }

        private void BuildCrumbs()
        {
            Crumbs.Clear();
            Crumbs.Add(new TreeMapItem { Name = "All drives", Path = string.Empty, IsDirectory = true });
            if (CurrentFolder == null)
            {
                return;
            }

            var parts = new List<TreeMapItem>();
            for (var path = CurrentFolder.TrimEnd('\\'); !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path)?.TrimEnd('\\') ?? string.Empty)
            {
                var isRoot = Path.GetPathRoot(path + "\\")?.TrimEnd('\\') == path;
                parts.Add(new TreeMapItem { Name = isRoot ? path + "\\" : Path.GetFileName(path), Path = isRoot ? path + "\\" : path, IsDirectory = true });
                if (isRoot)
                {
                    break;
                }
            }

            parts.Reverse();
            foreach (var part in parts)
            {
                Crumbs.Add(part);
            }
        }
    }
}
