using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>Items to select again in a pane after its list was rebuilt.</summary>
    public sealed record PaneSelection(bool IsLeft, IReadOnlyList<FileItemViewModel> Items);

    /// <summary>A Quick Access entry: a known folder, a favorite or a drive.</summary>
    /// <remarks>
    /// A class, not a record: WPF keys the accessibility peers of list items by item equality, so a rebuilt list of
    /// equal records would keep peers that point at discarded buttons (invisible to screen readers and UI tests).
    /// </remarks>
    public sealed class QuickAccessItem(string name, string path, string icon, bool isFavorite, string? query = null, bool alert = false)
    {
        public string Name { get; } = name;

        /// <summary>Gets the folder, or for a saved search its query (shown as the tooltip).</summary>
        public string Path { get; } = path;

        public string Icon { get; } = icon;

        public bool IsFavorite { get; } = isFavorite;

        /// <summary>Gets the query of a saved search; null for folders and drives.</summary>
        public string? Query { get; } = query;

        /// <summary>Gets a value indicating whether the user can remove the item (pinned folders, saved searches).</summary>
        public bool CanRemove => IsFavorite || Query != null;

        /// <summary>Gets a value indicating whether the item is a saved search (which can have an alert).</summary>
        public bool IsSearch => Query != null;

        /// <summary>Gets a value indicating whether a new file that matches this saved search raises a notice (plan D13).</summary>
        public bool Alert { get; } = alert;

        public override string ToString() => Name;
    }

    /// <summary>
    /// 1.7.0 browser features: Forward history, click-to-sort columns, a filter for the active pane, the
    /// hidden-files toggle, folder sizes from the search index, Quick Access and the preview pane.
    /// </summary>
    public partial class DualPaneBrowserViewModel
    {
        private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".ico", ".tif", ".tiff", ".webp",
        };

        private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".log", ".csv", ".json", ".xml", ".yml", ".yaml", ".ini", ".cfg", ".conf", ".toml",
            ".cs", ".xaml", ".csproj", ".sln", ".props", ".targets", ".rs", ".py", ".js", ".ts", ".tsx", ".jsx",
            ".html", ".htm", ".css", ".ps1", ".psm1", ".bat", ".cmd", ".sh", ".c", ".h", ".cpp", ".hpp", ".java",
            ".go", ".sql", ".reg", ".gitignore", ".editorconfig",
        };

        private const int PreviewTextBytes = 64 * 1024;

        private List<FileItemViewModel> _leftAll = new();
        private List<FileItemViewModel> _rightAll = new();
        private INexusIndexerService? _indexer;
        private int _previewVersion;
        private bool _suppressPreview;

        /// <summary>Gets or sets a value indicating whether hidden and system items are listed.</summary>
        [ObservableProperty]
        private bool _showHiddenFiles = true;

        /// <summary>Gets or sets a value indicating whether folder sizes are taken from the search index.</summary>
        [ObservableProperty]
        private bool _showFolderSizes = true;

        /// <summary>Gets or sets the filter for the active pane: names containing the text (or matching * and ?).</summary>
        [ObservableProperty]
        private string _paneFilter = string.Empty;

        [ObservableProperty]
        private string _previewTitle = string.Empty;

        [ObservableProperty]
        private string _previewDetails = string.Empty;

        [ObservableProperty]
        private string? _previewText;

        [ObservableProperty]
        private ImageSource? _previewImage;

        /// <summary>Gets the Quick Access list: home, known folders, favorites, drives.</summary>
        public ObservableCollection<QuickAccessItem> QuickAccessItems { get; } = new();

        /// <summary>Gets the Name column header with the sort arrow.</summary>
        public string NameHeader => Header("Name", "Name");

        /// <summary>Gets the Size column header with the sort arrow.</summary>
        public string SizeHeader => Header("Size", "Size");

        /// <summary>Gets the Modified column header with the sort arrow.</summary>
        public string DateHeader => Header("Date", "Modified");

        private INexusIndexerService? Indexer => _indexer ??= _serviceProvider?.GetService<INexusIndexerService>();

        private ISavedSearchStore? _savedSearches;
        private bool _watchingSavedSearches;

        private string Header(string column, string label) =>
            SortColumn == column ? $"{label} {(SortAscending ? "▲" : "▼")}" : label;

        /// <summary>Raised after a rebuild kept a multi-selection, so the view can select those rows again.</summary>
        public event EventHandler<PaneSelection>? SelectionRestored;

        /// <summary>Uses a search engine (tests pass one directly; the app gets it from the service provider).</summary>
        public void UseIndexer(INexusIndexerService? indexer) => _indexer = indexer;

        partial void OnSortColumnChanged(string value) => RaiseHeaders();

        partial void OnSortAscendingChanged(bool value) => RaiseHeaders();

        partial void OnFoldersFirstChanged(bool value)
        {
            ShowPane(true);
            ShowPane(false);
        }

        partial void OnShowHiddenFilesChanged(bool value)
        {
            ShowPane(true);
            ShowPane(false);
            StatusMessage = value ? "Showing hidden and system items" : "Hiding hidden and system items";
        }

        partial void OnShowFolderSizesChanged(bool value)
        {
            if (value)
            {
                _ = FillFolderSizesAsync(true);
                _ = FillFolderSizesAsync(false);
            }
            else
            {
                foreach (var item in _leftAll.Concat(_rightAll))
                {
                    item.FolderSize = null;
                }

                if (SortColumn == "Size")
                {
                    ShowPane(true);
                    ShowPane(false);
                }

                UpdatePreview(); // a shown folder total is gone
            }
        }

        partial void OnPaneFilterChanged(string value)
        {
            ShowPane(IsLeftPaneActive);
            var shown = (IsLeftPaneActive ? LeftPaneItems : RightPaneItems).Count(i => !i.IsParentDirectory);
            var total = (IsLeftPaneActive ? _leftAll : _rightAll).Count(i => !i.IsParentDirectory);
            StatusMessage = string.IsNullOrWhiteSpace(value) ? "Filter cleared" : $"Filter \"{value}\": {shown} of {total} items";
        }

        partial void OnIsLeftPaneActiveChanged(bool value)
        {
            SaveSessionSoon(); // the active pane is part of the session

            if (_suppressPreview)
            {
                return;
            }

            // The filter belongs to the active pane; switching panes clears it so nothing stays hidden unseen.
            if (!string.IsNullOrEmpty(PaneFilter))
            {
                PaneFilter = string.Empty;
                ShowPane(true);
                ShowPane(false);
            }

            UpdatePreview();
        }

        partial void OnIsPreviewVisibleChanged(bool value) => UpdatePreview();

        /// <summary>Sorts both panes by a column; choosing the current column again reverses the order.</summary>
        [RelayCommand]
        private void SortByColumn(string? column)
        {
            if (string.IsNullOrEmpty(column))
            {
                return;
            }

            if (SortColumn == column)
            {
                SortAscending = !SortAscending;
            }
            else
            {
                SortColumn = column;
                SortAscending = column == "Name"; // sizes and dates: largest / newest first
            }

            ShowPane(true);
            ShowPane(false);
            StatusMessage = column switch
            {
                "Size" => $"Sorted by size ({(SortAscending ? "smallest" : "largest")} first)",
                "Date" => $"Sorted by date ({(SortAscending ? "oldest" : "newest")} first)",
                _ => $"Sorted by name ({(SortAscending ? "A-Z" : "Z-A")})",
            };
        }

        [RelayCommand]
        private async Task GoForwardLeftAsync()
        {
            if (LeftForwardHistory.Count > 0)
            {
                LeftPathHistory.Push(LeftPanePath);
                LeftPanePath = LeftForwardHistory.Pop();
                await LoadLeftPaneAsync();
            }
        }

        [RelayCommand]
        private async Task GoForwardRightAsync()
        {
            if (RightForwardHistory.Count > 0)
            {
                RightPathHistory.Push(RightPanePath);
                RightPanePath = RightForwardHistory.Pop();
                await LoadRightPaneAsync();
            }
        }

        [RelayCommand]
        private void ClearPaneFilter() => PaneFilter = string.Empty;

        [RelayCommand]
        private void ToggleHiddenFiles() => ShowHiddenFiles = !ShowHiddenFiles;

        [RelayCommand]
        private void TogglePreview() => IsPreviewVisible = !IsPreviewVisible;

        /// <summary>Opens quick search with a query (replaced in tests).</summary>
        internal Action<string> OpenQuickSearch { get; set; } = Services.QuickSearchLauncher.Show;

        /// <summary>Uses a saved-search store (tests pass one directly; the app gets it from the service provider).</summary>
        public void UseSavedSearches(ISavedSearchStore? store) => _savedSearches = store;

        private ISavedSearchStore? SavedSearches => _savedSearches ??= _serviceProvider?.GetService<ISavedSearchStore>();

        /// <summary>Opens a Quick Access location in the active pane; a saved search opens in quick search.</summary>
        [RelayCommand]
        private async Task OpenQuickAccessAsync(QuickAccessItem? item)
        {
            if (item == null)
            {
                return;
            }

            if (item.Query != null)
            {
                OpenQuickSearch(item.Query);
                return;
            }

            if (!Directory.Exists(item.Path))
            {
                StatusMessage = $"{item.Path} is not available";
                return;
            }

            if (IsLeftPaneActive)
            {
                await NavigateLeftAsync(item.Path);
            }
            else
            {
                await NavigateRightAsync(item.Path);
            }
        }

        /// <summary>Adds the active pane's folder to Quick Access, or removes it when it is already there.</summary>
        [RelayCommand]
        private void ToggleFavoriteFolder()
        {
            var path = IsLeftPaneActive ? LeftPanePath : RightPanePath;
            if (_favoritesService == null || !Directory.Exists(path))
            {
                StatusMessage = "Favorites are not available";
                return;
            }

            var existing = _favoritesService.GetFavoriteByPath(path);
            if (existing != null)
            {
                _favoritesService.RemoveFavorite(existing);
                StatusMessage = $"Removed {path} from Quick Access";
            }
            else
            {
                _favoritesService.AddFavorite(path);
                StatusMessage = $"Added {path} to Quick Access";
            }

            _ = _favoritesService.SaveAsync();
            BuildQuickAccess();
        }

        /// <summary>Removes a pinned folder or a saved search from Quick Access.</summary>
        [RelayCommand]
        private void RemoveQuickAccess(QuickAccessItem? item)
        {
            if (item?.Query != null)
            {
                SavedSearches?.Remove(item.Query);
                StatusMessage = $"Removed the search \"{item.Name}\" from Quick Access";
            }
            else if (item is { IsFavorite: true } && _favoritesService?.GetFavoriteByPath(item.Path) is { } favorite)
            {
                _favoritesService.RemoveFavorite(favorite);
                _ = _favoritesService.SaveAsync();
                StatusMessage = $"Removed {item.Path} from Quick Access";
            }

            BuildQuickAccess();
        }

        /// <summary>Turns the alert of a saved search on or off (plan D13): a new file that matches it raises a notice.</summary>
        [RelayCommand]
        private void ToggleSearchAlert(QuickAccessItem? item)
        {
            if (item?.Query == null || SavedSearches is not { } store)
            {
                return;
            }

            var on = !item.Alert;
            StatusMessage = store.SetAlert(item.Query, on)
                ? on
                    ? $"You will get a notice when a new file matches \"{item.Name}\" (on drives kept up to date by the search index)"
                    : $"No more notices for \"{item.Name}\""
                : $"The alert for \"{item.Name}\" could not be saved";
            BuildQuickAccess();
        }

        /// <summary>Rebuilds <see cref="QuickAccessItems"/>.</summary>
        public void BuildQuickAccess()
        {
            if (!_watchingSavedSearches && SavedSearches is { } store)
            {
                _watchingSavedSearches = true;
                store.Changed += (_, _) => OnUi(BuildQuickAccess); // pinned from quick search
            }

            QuickAccessItems.Clear();
            void Add(string name, string? path, string icon, bool favorite = false)
            {
                if (!string.IsNullOrEmpty(path) && Directory.Exists(path) &&
                    !QuickAccessItems.Any(q => q.Query == null && string.Equals(q.Path, path, StringComparison.OrdinalIgnoreCase)))
                {
                    QuickAccessItems.Add(new QuickAccessItem(name, path, icon, favorite));
                }
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Add("Home", home, "Home");
            Add("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Monitor");
            Add("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "FileDocument");
            Add("Downloads", string.IsNullOrEmpty(home) ? null : Path.Combine(home, "Downloads"), "Download");
            Add("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Image");
            Add("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "Music");
            Add("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Video");

            if (_favoritesService != null)
            {
                foreach (var fav in _favoritesService.Favorites.ToList())
                {
                    Add(string.IsNullOrEmpty(fav.Name) ? Path.GetFileName(fav.Path) : fav.Name, fav.Path, "Star", favorite: true);
                }
            }

            foreach (var search in SavedSearches?.All ?? Array.Empty<SavedSearch>())
            {
                QuickAccessItems.Add(new QuickAccessItem(search.Name, search.Query, search.Alert ? "BellRing" : "Magnify", isFavorite: false, query: search.Query, alert: search.Alert));
            }

            foreach (var drive in Drives)
            {
                Add(drive.Name, drive.Name, "Harddisk");
            }
        }

        /// <summary>
        /// Stores a freshly listed folder and shows it. Called by the pane loader.
        /// </summary>
        private void SetPaneContents(bool isLeft, List<FileItemViewModel> items)
        {
            if (isLeft)
            {
                _leftAll = items;
            }
            else
            {
                _rightAll = items;
            }

            ShowPane(isLeft);
            OnPaneShown(isLeft);
            _favoritesService?.RecordVisit(isLeft ? LeftPanePath : RightPanePath);
            if (ShowFolderSizes)
            {
                _ = FillFolderSizesAsync(isLeft);
            }
        }

        /// <summary>Applies the hidden-files setting, the filter (active pane only) and the sort order.</summary>
        private void ShowPane(bool isLeft)
        {
            var all = isLeft ? _leftAll : _rightAll;
            var target = isLeft ? LeftPaneItems : RightPaneItems;
            IEnumerable<FileItemViewModel> visible = all;
            if (!ShowHiddenFiles)
            {
                visible = visible.Where(i => i.IsParentDirectory || (!i.IsHidden && !i.IsSystem));
            }

            var filter = isLeft == IsLeftPaneActive ? PaneFilter?.Trim() : null;
            if (!string.IsNullOrEmpty(filter))
            {
                visible = visible.Where(i => i.IsParentDirectory || NameMatches(i.Name, filter));
            }

            var sorted = ApplySorting(visible).ToList();

            // Refilling the list clears its selection, which would make that pane active; keep both as they were.
            // The selection is matched by path, because a refresh creates new items for the same files.
            var wasLeftActive = IsLeftPaneActive;
            var current = isLeft ? SelectedLeftItem : SelectedRightItem;
            var selectedPaths = (isLeft ? SelectedLeftItems : SelectedRightItems)
                .Select(i => i.FullPath)
                .Prepend(current?.FullPath)
                .Where(p => !string.IsNullOrEmpty(p))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var restored = new List<FileItemViewModel>();
            _suppressPreview = true;
            try
            {
                target.Clear();
                foreach (var item in sorted)
                {
                    target.Add(item);
                }

                // Current item first (it becomes the bound SelectedItem), then the rest of the selection.
                var focus = current == null ? null : sorted.FirstOrDefault(i => string.Equals(i.FullPath, current.FullPath, StringComparison.OrdinalIgnoreCase));
                restored.AddRange(sorted.Where(i => !i.IsParentDirectory && selectedPaths.Contains(i.FullPath)));
                if (focus != null)
                {
                    restored.Remove(focus);
                    restored.Insert(0, focus);
                }

                if (isLeft)
                {
                    SelectedLeftItem = restored.FirstOrDefault();
                }
                else
                {
                    SelectedRightItem = restored.FirstOrDefault();
                }

                var selection = isLeft ? SelectedLeftItems : SelectedRightItems;
                selection.Clear();
                foreach (var item in restored)
                {
                    selection.Add(item);
                }

                IsLeftPaneActive = wasLeftActive;
            }
            finally
            {
                _suppressPreview = false;
            }

            // The list itself only follows SelectedItem; the view adds the rest of a multi-selection back.
            if (restored.Count > 1)
            {
                SelectionRestored?.Invoke(this, new PaneSelection(isLeft, restored));
            }

            if (isLeft == IsLeftPaneActive)
            {
                UpdatePreview(); // the selected item may have been filtered out or replaced
            }
        }

        /// <summary>Filter rule: names containing the text, or matching it as a * / ? pattern.</summary>
        public static bool NameMatches(string name, string filter)
        {
            if (filter.IndexOfAny(new[] { '*', '?' }) < 0)
            {
                return name.Contains(filter, StringComparison.OrdinalIgnoreCase);
            }

            var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(filter).Replace("\\*", ".*").Replace("\\?", ".") + "$";
            return System.Text.RegularExpressions.Regex.IsMatch(name, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        }

        /// <summary>Shows folder totals from the search index when it covers the pane's folder.</summary>
        private async Task FillFolderSizesAsync(bool isLeft)
        {
            var indexer = Indexer;
            var path = isLeft ? LeftPanePath : RightPanePath;
            var items = isLeft ? _leftAll : _rightAll;
            if (indexer is not { IsAvailable: true, HasIndex: true } || indexer.Current == null || !items.Any(i => i.IsDirectory && !i.IsParentDirectory))
            {
                return;
            }

            var full = SafeFullPath(path);
            if (full == null || !indexer.Current.Roots.Any(r => IsUnder(full, r.Path)))
            {
                return;
            }

            try
            {
                var report = await indexer.GetFolderSizesAsync(full, largest: false, limit: 10_000);
                var sizes = report.Results.Where(r => r.IsDirectory)
                    .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First().Size, StringComparer.OrdinalIgnoreCase);
                if (!ReferenceEquals(items, isLeft ? _leftAll : _rightAll) || !ShowFolderSizes)
                {
                    return; // the pane moved on meanwhile
                }

                foreach (var item in items.Where(i => i.IsDirectory && !i.IsParentDirectory))
                {
                    if (sizes.TryGetValue(SafeFullPath(item.FullPath) ?? item.FullPath, out var size))
                    {
                        item.FolderSize = size;
                    }
                }

                if (SortColumn == "Size")
                {
                    ShowPane(isLeft);
                }
                else if (isLeft == IsLeftPaneActive)
                {
                    UpdatePreview(); // a selected folder's total just arrived
                }
            }
            catch (InvalidOperationException)
            {
                // Not in the index (e.g. created after it was built): sizes stay blank.
            }
        }

        private static string? SafeFullPath(string path)
        {
            try
            {
                var full = Path.GetFullPath(path);
                return full.Length > 3 ? full.TrimEnd('\\') : full;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
        }

        private static bool IsUnder(string path, string root)
        {
            var r = root.Length > 3 ? root.TrimEnd('\\') : root;
            return path.Equals(r, StringComparison.OrdinalIgnoreCase) ||
                   path.StartsWith(r.EndsWith('\\') ? r : r + "\\", StringComparison.OrdinalIgnoreCase);
        }

        private void RaiseHeaders()
        {
            OnPropertyChanged(nameof(NameHeader));
            OnPropertyChanged(nameof(SizeHeader));
            OnPropertyChanged(nameof(DateHeader));
        }

        /// <summary>Shows the active pane's selected item in the preview pane.</summary>
        private void UpdatePreview()
        {
            if (_suppressPreview)
            {
                return;
            }

            var version = ++_previewVersion;
            PreviewImage = null;
            PreviewText = null;
            var item = IsLeftPaneActive ? SelectedLeftItem : SelectedRightItem;
            if (!IsPreviewVisible || item == null || item.IsParentDirectory)
            {
                PreviewTitle = IsPreviewVisible ? "Select a file to preview it" : string.Empty;
                PreviewDetails = string.Empty;
                return;
            }

            PreviewTitle = item.Name;
            if (item.IsDirectory)
            {
                PreviewDetails = item.FolderSize is { } total ? $"Folder · {FileItemViewModel.FormatBytes(total)} inside" : "Folder";
                return;
            }

            PreviewDetails = $"{FileItemViewModel.FormatBytes(item.Size)} · modified {item.LastModified:yyyy-MM-dd HH:mm}";
            var ext = Path.GetExtension(item.Name);
            var path = item.FullPath;
            if (ImageExtensions.Contains(ext))
            {
                _ = Task.Run(() => LoadImage(path)).ContinueWith(
                    t =>
                    {
                        if (version == _previewVersion)
                        {
                            PreviewImage = t.Result;
                            if (t.Result == null)
                            {
                                PreviewText = "This picture could not be shown.";
                            }
                        }
                    },
                    UiScheduler());
            }
            else if (TextExtensions.Contains(ext) || item.Size <= PreviewTextBytes)
            {
                _ = Task.Run(() => LoadText(path)).ContinueWith(
                    t =>
                    {
                        if (version == _previewVersion)
                        {
                            PreviewText = t.Result ?? "No preview for this type of file.";
                        }
                    },
                    UiScheduler());
            }
            else
            {
                PreviewText = "No preview for this type of file.";
            }
        }

        /// <summary>The UI thread's scheduler when there is one (the app), otherwise the default (tests).</summary>
        private static TaskScheduler UiScheduler() =>
            System.Threading.SynchronizationContext.Current != null
                ? TaskScheduler.FromCurrentSynchronizationContext()
                : TaskScheduler.Default;

        private static ImageSource? LoadImage(string path)
        {
            try
            {
                var image = new BitmapImage();
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad; // read now; the file is not kept open
                image.DecodePixelWidth = 480;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                return null;
            }
        }

        /// <summary>First 64 KB as text, or null for binary files (they contain NUL bytes).</summary>
        internal static string? LoadText(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var buffer = new byte[PreviewTextBytes];
                var read = stream.Read(buffer, 0, buffer.Length);
                var bytes = buffer.AsSpan(0, read);
                var isUtf16 = read >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE;
                if (!isUtf16 && bytes.IndexOf((byte)0) >= 0)
                {
                    return null;
                }

                var text = isUtf16 ? Encoding.Unicode.GetString(bytes[2..]) : new UTF8Encoding(false).GetString(bytes).TrimStart('﻿');
                return stream.Length > read ? text + "\n\n[Preview shows the first 64 KB]" : text;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

}
