using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>A result row of the quick-search window.</summary>
    public sealed record QuickSearchHit(string Name, string Folder, string Path, bool IsDirectory, string Detail, string Icon);

    /// <summary>
    /// The quick-search window (global hotkey, see QuickSearchHotkey): instant name search over the saved index, results as
    /// you type. Enter opens, Ctrl+Enter shows the item in Explorer, Ctrl+Shift+C copies its path.
    /// </summary>
    public sealed partial class QuickSearchViewModel : ObservableObject
    {
        /// <summary>The hint shown while the box is empty.</summary>
        public const string Hint = "Type part of a name. Filters: ext:pdf  size:>100mb  dm:7d  folder:  regex:  -  Enter opens, Ctrl+Enter shows in Explorer, Ctrl+S pins the search to Quick Access, Esc closes";

        private const int Limit = 50;
        private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(120);
        private readonly INexusIndexerService? _engine;
        private CancellationTokenSource? _search;
        private bool _triedLoad;

        [ObservableProperty]
        private string _query = string.Empty;

        [ObservableProperty]
        private string _status = Hint;

        [ObservableProperty]
        private QuickSearchHit? _selected;

        private readonly ISavedSearchStore? _saved;

        [ObservableProperty]
        private bool _isSaved;

        public QuickSearchViewModel(INexusIndexerService? engine, ISavedSearchStore? saved = null)
        {
            _engine = engine;
            _saved = saved;
            if (_saved != null)
            {
                // Pinned or removed elsewhere (Quick Access in the browser): the pin follows.
                _saved.Changed += (_, _) => IsSaved = _saved.Contains(Query);
            }
        }

        /// <summary>Gets a value indicating whether searches can be pinned (a store is available).</summary>
        public bool CanSave => _saved != null;

        /// <summary>Pins the current query to Quick Access, or unpins it when it is already pinned (Ctrl+S).</summary>
        [CommunityToolkit.Mvvm.Input.RelayCommand]
        private void ToggleSaved()
        {
            var query = Query.Trim();
            if (_saved == null || query.Length == 0)
            {
                Status = _saved == null ? "Saved searches are not available." : "Type a search first, then pin it.";
                return;
            }

            if (_saved.Contains(query))
            {
                Status = _saved.Remove(query)
                    ? $"Removed \"{query}\" from Quick Access"
                    : $"\"{query}\" could not be removed: the saved searches file cannot be written right now.";
            }
            else if (_saved.Add(query))
            {
                Status = $"Pinned \"{query}\" to Quick Access in the File Browser";
            }
            else if (query.Length > Winhance.Infrastructure.Features.FileManager.Services.SavedSearchStore.MaxQueryLength)
            {
                Status = $"This search is too long to pin (at most {Winhance.Infrastructure.Features.FileManager.Services.SavedSearchStore.MaxQueryLength} characters).";
            }
            else if (_saved.All.Count >= Winhance.Infrastructure.Features.FileManager.Services.SavedSearchStore.MaxSearches)
            {
                Status = "Quick Access holds as many saved searches as it can; remove one first.";
            }
            else
            {
                Status = "The search could not be pinned: the saved searches file cannot be written right now.";
            }

            IsSaved = _saved.Contains(query);
        }

        /// <summary>Gets the best matches for <see cref="Query"/>.</summary>
        public ObservableCollection<QuickSearchHit> Results { get; } = new();

        /// <summary>Gets the running search (tests await it).</summary>
        public Task Pending { get; private set; } = Task.CompletedTask;

        /// <summary>Opens a result with its default app (folders in Explorer). Returns an error, or null.</summary>
        public static string? Open(QuickSearchHit? hit)
        {
            if (hit == null)
            {
                return "Nothing selected";
            }

            try
            {
                Process.Start(new ProcessStartInfo(hit.Path) { UseShellExecute = true });
                return null;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
            {
                return $"Could not open {hit.Name}: {ex.Message}";
            }
        }

        /// <summary>Shows a result selected in an Explorer window. Returns an error, or null.</summary>
        public static string? ShowInExplorer(QuickSearchHit? hit)
        {
            if (hit == null)
            {
                return "Nothing selected";
            }

            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{hit.Path}\"") { UseShellExecute = true });
                return null;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                return $"Could not open Explorer: {ex.Message}";
            }
        }

        partial void OnQueryChanged(string value)
        {
            IsSaved = _saved?.Contains(value) == true;
            Pending = SearchAsync(value);
        }

        private async Task SearchAsync(string query)
        {
            _search?.Cancel();
            var cts = _search = new CancellationTokenSource();
            try
            {
                await Task.Delay(Debounce, cts.Token);
                if (string.IsNullOrWhiteSpace(query))
                {
                    Results.Clear();
                    Status = Hint;
                    return;
                }

                if (_engine is not { IsAvailable: true })
                {
                    Status = _engine?.UnavailableReason ?? "The search engine is not available.";
                    return;
                }

                if (!_engine.HasIndex && !_triedLoad)
                {
                    _triedLoad = true;
                    Status = "Loading the search index…";
                    await _engine.LoadSavedIndexAsync(cts.Token);
                }

                if (!_engine.HasIndex)
                {
                    Status = "No search index yet: open File Manager → Search and choose Build Index.";
                    return;
                }

                var result = await _engine.SearchAsync(query, Limit, cts.Token);
                if (cts.IsCancellationRequested)
                {
                    return;
                }

                Results.Clear();
                foreach (var entry in result.Results)
                {
                    Results.Add(new QuickSearchHit(
                        entry.Name,
                        entry.Folder,
                        entry.Path,
                        entry.IsDirectory,
                        entry.IsDirectory ? "Folder" : $"{FileItemViewModel.FormatBytes(entry.Size)}{(entry.Modified is { } m ? $" · {m:yyyy-MM-dd}" : string.Empty)}",
                        entry.IsDirectory ? "Folder" : "FileOutline"));
                }

                Selected = Results.Count > 0 ? Results[0] : null;
                Status = result.Total == 0
                    ? "No matches"
                    : result.Total > Results.Count
                        ? $"{result.Total:N0} matches in {result.Milliseconds} ms, showing the best {Results.Count}"
                        : $"{result.Total:N0} match(es) in {result.Milliseconds} ms";
            }
            catch (OperationCanceledException)
            {
                // superseded by the next keystroke
            }
            catch (InvalidOperationException ex)
            {
                // e.g. a bad regular expression: say so instead of showing stale results
                Results.Clear();
                Status = ex.Message;
            }
        }
    }
}
