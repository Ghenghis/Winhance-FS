using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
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

        /// <summary>What the boxes are coloured by: "kind", "age", "copies" or "clean" (plan H3).</summary>
        [ObservableProperty]
        private string _colourBy = "kind";

        /// <summary>Shows the space as rings instead of boxes (plan H3).</summary>
        [ObservableProperty]
        private bool _showRings;

        /// <summary>What the index said about each item shown, kept so a new colouring needs no new pass.</summary>
        private readonly Dictionary<TreeMapItem, NexusKindScope> _scopes = new();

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

        /// <summary>Size and free space of a whole drive, or null for anything else (replaced in tests).</summary>
        internal Func<string, (long Total, long Free)?> DriveSpace { get; set; } = path =>
        {
            try
            {
                return Path.GetPathRoot(path) is { Length: > 0 } root && root.TrimEnd('\\').Equals(path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                    && new DriveInfo(root) is { IsReady: true } drive ? (drive.TotalSize, drive.TotalFreeSpace) : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        };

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
                Winhance.WPF.Features.Common.Utilities.Explorer.Select(item.Path);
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
                _scopes.Remove(item);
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

        partial void OnColourByChanged(string value) => ApplyColours();

        private int _load;

        /// <summary>Titles of the age bands the engine counts, newest first.</summary>
        internal static readonly string[] AgeTitles = { "Changed this month", "Changed this year", "1 to 3 years old", "Older than 3 years" };

        // Plan H3 colours: age from bright (new) to deep (old); copies and safe-to-clean against a quiet grey.
        private static readonly Brush[] AgeBrushes = { Solid("#FACC15"), Solid("#FB923C"), Solid("#EF4444"), Solid("#9F1239") };
        private static readonly Color RestColour = (Color)ColorConverter.ConvertFromString("#64748B");
        private static readonly Brush RestBrush = Solid("#64748B");
        private static readonly Brush CopiesBrush = Solid("#E879F9");
        private static readonly Brush CleanBrush = Solid("#34D399");

        private static Brush Solid(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        /// <summary>Grey with <paramref name="share"/> of <paramref name="accent"/> mixed in (a little shows clearly).</summary>
        private static Brush Mix(Brush accent, double share)
        {
            if (share <= 0)
            {
                return RestBrush;
            }

            var a = ((SolidColorBrush)accent).Color;
            var t = 0.3 + (0.7 * Math.Min(1, share));
            byte Lerp(byte from, byte to) => (byte)Math.Round(from + ((to - from) * t));
            var brush = new SolidColorBrush(Color.FromRgb(Lerp(RestColour.R, a.R), Lerp(RestColour.G, a.G), Lerp(RestColour.B, a.B)));
            brush.Freeze();
            return brush;
        }

        /// <summary>What <paramref name="scope"/> holds by the current colouring, for the rings and the legend.</summary>
        internal IReadOnlyList<TreeMapPart> PartsOf(NexusKindScope scope)
        {
            var facts = scope.Facts;
            switch (ColourBy)
            {
                case "age" when facts != null:
                    return facts.Ages.Take(AgeTitles.Length).Select((size, i) => new TreeMapPart(AgeTitles[i], AgeBrushes[i], size)).ToList();
                case "copies" when facts != null:
                    return new[] { new TreeMapPart("In copies", CopiesBrush, facts.Copies), new TreeMapPart("Not copied", RestBrush, Math.Max(0, scope.Size - facts.Copies)) };
                case "clean" when facts != null:
                    return new[] { new TreeMapPart("Safe to clean", CleanBrush, facts.Cleanable), new TreeMapPart("Keep", RestBrush, Math.Max(0, scope.Size - facts.Cleanable)) };
                case "kind":
                    return scope.Kinds.Where(k => k.Size > 0).Select(k => new TreeMapPart(DriveAtlasViewModel.TitleOf(k.Kind), DriveAtlasViewModel.BrushOf(k.Kind), k.Size)).ToList();
                default:
                    return Array.Empty<TreeMapPart>();
            }
        }

        /// <summary>
        /// Plan H3: colours every box by <see cref="ColourBy"/> from what the index already said. Each box takes its
        /// new colour in place: the map is not laid out again and the index is not asked again.
        /// </summary>
        private void ApplyColours()
        {
            var totals = new Dictionary<string, (Brush Brush, long Size)>();
            var order = new List<string>();
            foreach (var item in Items)
            {
                if (!_scopes.TryGetValue(item, out var scope))
                {
                    continue;
                }

                var parts = PartsOf(scope);
                foreach (var part in parts)
                {
                    if (!totals.ContainsKey(part.Title))
                    {
                        order.Add(part.Title);
                    }

                    totals[part.Title] = (part.Brush, totals.GetValueOrDefault(part.Title).Size + part.Size);
                }

                var size = Math.Max(1, scope.Size);
                (item.Fill, item.KindTitle) = ColourBy switch
                {
                    "copies" when scope.Facts != null => (Mix(CopiesBrush, (double)scope.Facts.Copies / size), $"{(double)scope.Facts.Copies / size:0%} in copies"),
                    "clean" when scope.Facts != null => (Mix(CleanBrush, (double)scope.Facts.Cleanable / size), $"{(double)scope.Facts.Cleanable / size:0%} safe to clean"),
                    _ when parts.Where(p => p.Size > 0).MaxBy(p => p.Size) is { } top => (top.Brush, top.Title),
                    _ => (null, string.Empty),
                };
                item.Parts = parts;
            }

            Legend.Clear();
            var sum = totals.Values.Sum(t => t.Size);
            var holder = new AtlasDrive(new NexusKindScope(CurrentFolder ?? string.Empty, sum, 0, Array.Empty<NexusKindTotal>(), Array.Empty<NexusTypeTotal>(), 0));
            // Ages and copies keep their own order; kinds are largest first.
            var titles = ColourBy == "kind" ? order.OrderByDescending(t => totals[t].Size).ToList() : order;
            foreach (var title in titles.Where(t => totals[t].Size > 0))
            {
                var (brush, size) = totals[title];
                Legend.Add(new AtlasKind(holder, title, title, brush, size, 0, sum > 0 ? (double)size / sum : 0));
            }
        }

        /// <summary>
        /// Reads what each box holds (kinds, ages, copies, safe to clean) in one pass over the index and colours the
        /// boxes. The map is already shown; a failure here only leaves the default colours.
        /// </summary>
        private async Task LoadColoursAsync(string? folder, int load)
        {
            try
            {
                var kinds = await _index!.GetChildKindsAsync(folder);
                if (load != _load || kinds?.Scopes == null)
                {
                    return;
                }

                var byPath = kinds.Scopes
                    .GroupBy(s => s.Path.TrimEnd('\\'), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
                _scopes.Clear();
                foreach (var item in Items)
                {
                    if (byPath.TryGetValue(item.Path.TrimEnd('\\'), out var scope))
                    {
                        _scopes[item] = scope;
                    }
                }

                ApplyColours();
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
                _scopes.Clear();
                foreach (var row in report.Results.Where(r => r.Size > 0))
                {
                    var drive = folder == null ? DriveSpace(row.Path) : null;
                    Items.Add(new TreeMapItem
                    {
                        Capacity = drive?.Total ?? 0,
                        Free = drive?.Free ?? 0,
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
                await LoadColoursAsync(folder, load);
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
