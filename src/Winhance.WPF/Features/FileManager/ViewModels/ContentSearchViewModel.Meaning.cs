using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Plan D11: search by meaning in the Inside files panel. Off by default; its model is downloaded only after the
    /// user clicks Get Model and says yes to a question naming the model, its size, licence and source. Files found
    /// by meaning (and not by their words) are listed after the others under "By meaning".
    /// </summary>
    public partial class ContentSearchViewModel
    {
        public const string ByMeaningHeader = "By meaning: files about the same thing, in other words";

        private readonly ISemanticSearchService? _meaning;
        private IReadOnlyList<ContentHit> _meaningHits = Array.Empty<ContentHit>();
        private CancellationTokenSource? _downloadCts;
        private bool _showingMeaning;

        /// <summary>Asks a yes/no question (message, title); set by tests, a message box by default.</summary>
        internal Func<string, string, bool> Confirm { get; set; } = (message, title) =>
            System.Windows.MessageBox.Show(message, title, System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes;

        /// <summary>Gets whether this app has search by meaning at all (the service is there).</summary>
        public bool MeaningAvailable => _meaning != null;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(GetMeaningModelCommand), nameof(RemoveMeaningModelCommand))]
        private bool _meaningModelInstalled;

        /// <summary>The switch: off by default, saved beside the index. Needs the model.</summary>
        [ObservableProperty]
        private bool _searchByMeaning;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(GetMeaningModelCommand), nameof(CancelModelDownloadCommand), nameof(RemoveMeaningModelCommand))]
        private bool _isDownloadingModel;

        [ObservableProperty]
        private double _modelProgress;

        [ObservableProperty]
        private string _meaningInfo = string.Empty;

        /// <summary>Gets what the user is told before the model is downloaded: the model, size, licence, source and
        /// where it is kept.</summary>
        internal string DownloadQuestion()
        {
            var m = _meaning!.Model;
            return $"Download the search-by-meaning model?\n\n" +
                   $"Model: {m.Name} by {m.Publisher}, licence {m.Licence}\n" +
                   $"Size: {ContentRow.FormatSize(m.Size)} ({m.Files.Count} files: {string.Join(", ", m.Files.Select(f => f.Name))})\n" +
                   $"From: {m.Source} (revision {m.Revision[..Math.Min(8, m.Revision.Length)]})\n" +
                   $"Kept in: {_meaning.ModelFolder}\n\n" +
                   "Each file is checked against its pinned SHA-256 before it is used. The model runs on this PC; " +
                   "nothing about your files is sent anywhere. You can remove it at any time.";
        }

        /// <summary>Reads the model and switch state (with the index status).</summary>
        private async Task LoadMeaningAsync()
        {
            if (_meaning == null)
            {
                return;
            }

            var status = await _meaning.GetStatusAsync().ConfigureAwait(false);
            Dispatch(() => ShowMeaning(status));
        }

        private void ShowMeaning(SemanticStatus status)
        {
            _showingMeaning = true;
            try
            {
                MeaningModelInstalled = status.ModelInstalled;
                SearchByMeaning = status.Enabled && status.ModelInstalled;
            }
            finally
            {
                _showingMeaning = false;
            }

            var m = _meaning!.Model;
            MeaningInfo = !status.ModelInstalled
                ? $"Search by meaning finds files that say the same thing in other words (\"rental contract\" finds \"tenancy agreement\"). " +
                  $"It needs the {m.Name} model ({ContentRow.FormatSize(m.Size)}, {m.Licence}), downloaded from Hugging Face only when you click Get Model."
                : !status.Enabled
                ? $"The {m.Name} model is on this PC ({ContentRow.FormatSize(m.Size)}). Turn on Search by meaning to use it."
                : status.Updating || status.Files < status.IndexFiles
                ? $"Search by meaning is on: {status.Files:N0} of {status.IndexFiles:N0} files ready (the rest are read in the background)."
                : $"Search by meaning is on: {status.Files:N0} files ready.";
        }

        partial void OnSearchByMeaningChanged(bool value)
        {
            if (_showingMeaning || _meaning == null)
            {
                return;
            }

            if (value && !_meaning.IsModelInstalled)
            {
                _showingMeaning = true;
                SearchByMeaning = false;
                _showingMeaning = false;
                StatusMessage = "Get the model first (Get Model...).";
                return;
            }

            _meaning.SetEnabled(value);
            StatusMessage = value
                ? "Search by meaning is on. Your indexed files are read for it in the background (pause it in the status strip)."
                : "Search by meaning is off.";
            _ = LoadMeaningAsync();
            if (!string.IsNullOrWhiteSpace(Query))
            {
                _ = SearchSoonAsync(immediately: true);
            }
        }

        private bool CanGetModel() => _meaning != null && !MeaningModelInstalled && !IsDownloadingModel;

        /// <summary>Asks first, naming the model, its size, licence and source; downloads only on Yes.</summary>
        [RelayCommand(CanExecute = nameof(CanGetModel))]
        public async Task GetMeaningModelAsync()
        {
            if (_meaning == null)
            {
                return;
            }

            if (!Confirm(DownloadQuestion(), "Download model"))
            {
                StatusMessage = "Nothing was downloaded.";
                return;
            }

            _downloadCts = new CancellationTokenSource();
            IsDownloadingModel = true;
            ModelProgress = 0;
            StatusMessage = $"Downloading {_meaning.Model.Name}...";
            var progress = new Progress<SemanticDownloadProgress>(p => Dispatch(() =>
            {
                ModelProgress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                StatusMessage = $"Downloading {_meaning.Model.Name}: {ContentRow.FormatSize(p.Done)} of {ContentRow.FormatSize(p.Total)}";
            }));
            try
            {
                var result = await _meaning.DownloadModelAsync(progress, _downloadCts.Token).ConfigureAwait(false);
                Dispatch(() =>
                {
                    StatusMessage = result.Ok
                        ? $"{_meaning.Model.Name} is downloaded and checked. Turn on Search by meaning to use it."
                        : result.Cancelled
                        ? "Download cancelled; nothing was kept."
                        : $"The model could not be downloaded: {result.Error}";
                });
            }
            finally
            {
                Dispatch(() =>
                {
                    IsDownloadingModel = false;
                    ModelProgress = 0;
                });
                _downloadCts.Dispose();
                _downloadCts = null;
                await LoadMeaningAsync().ConfigureAwait(false);
            }
        }

        [RelayCommand(CanExecute = nameof(IsDownloadingModel))]
        private void CancelModelDownload()
        {
            _downloadCts?.Cancel();
            StatusMessage = "Stopping the download...";
        }

        private bool CanRemoveModel() => _meaning != null && MeaningModelInstalled && !IsDownloadingModel;

        [RelayCommand(CanExecute = nameof(CanRemoveModel))]
        public async Task RemoveMeaningModelAsync()
        {
            if (_meaning == null
                || !Confirm($"Remove the search-by-meaning model ({ContentRow.FormatSize(_meaning.Model.Size)}) and its vectors from this PC?\n\nSearch by meaning is turned off. Searching by words is not affected.", "Remove model"))
            {
                return;
            }

            await _meaning.RemoveModelAsync().ConfigureAwait(false);
            Dispatch(() =>
            {
                _meaningHits = Array.Empty<ContentHit>();
                ShowResults();
                StatusMessage = "The search-by-meaning model was removed.";
            });
            await LoadMeaningAsync().ConfigureAwait(false);
        }

        /// <summary>The words of a query for its meaning: filters (ext:, folder:...), operators and quotes left out.</summary>
        internal static string MeaningText(string query)
        {
            var words = Regex.Split(query, "\\s+")
                .Where(w => w.Length > 0 && !w.Contains(':') && !w.StartsWith('!') && w is not ("OR" or "NOT" or "AND"))
                .Select(w => w.Trim('"'));
            return string.Join(' ', words).Trim();
        }

        /// <summary>Files found by meaning that the word search did not find, best first.</summary>
        private async Task<IReadOnlyList<ContentHit>> SearchMeaningAsync(string text, IReadOnlyList<ContentKind>? kinds, IReadOnlyList<ContentHit> wordHits, CancellationToken ct)
        {
            var meaningText = MeaningText(text);
            if (_meaning == null || !SearchByMeaning || meaningText.Length == 0)
            {
                return Array.Empty<ContentHit>();
            }

            var result = await _meaning.SearchAsync(new ContentSearchQuery(meaningText) { Kinds = kinds, Limit = 50 }, ct).ConfigureAwait(false);
            if (result.Error != null)
            {
                return Array.Empty<ContentHit>();
            }

            var seen = new HashSet<string>(wordHits.Select(h => h.Path), StringComparer.OrdinalIgnoreCase);
            return result.Hits.Where(h => !seen.Contains(h.Path)).ToList();
        }
    }
}
