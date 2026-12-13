using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels
{
    /// <summary>
    /// Search tab, "Inside files": find documents, notes, code, PDFs and (with on-device OCR) pictures and scans by the
    /// words in them, in folders the user chooses. The index is updated on request and only reads changed files.
    /// </summary>
    public partial class ContentSearchViewModel : ObservableObject, IFileListHost
    {
        public static readonly string[] KindFilters =
        {
            "All kinds", "Documents (Office, PDF, RTF)", "PDF", "Pictures and scans (OCR)", "Text and code", "Web pages",
            "Mail (.eml, .msg)", "Music and videos (tags)", "Zip archives (file names)",
        };

        public const string Help =
            "All words must appear (in the file or its name). \"Quotes\" find an exact phrase. A word of 3+ letters also finds " +
            "longer words that start with it. invoice OR receipt finds either; !draft or NOT draft leaves files with it out; " +
            "ext:pdf, folder:C:\\Docs, size:<1mb and dm:7d filter as in the name search. " +
            "Pictures and scanned PDFs are read with Windows' own OCR, on this PC; " +
            "mail, old Office files, the file names in zip archives, photo details and music tags are found too. " +
            "With Search by meaning on, files that say the same thing in other words are listed under \"By meaning\".";

        private readonly IContentSearchService? _service;
        private CancellationTokenSource? _searchCts;
        private CancellationTokenSource? _buildCts;
        private int _searchGeneration;
        private Task? _loading;

        public ContentSearchViewModel()
            : this(null)
        {
        }

        public ContentSearchViewModel(IContentSearchService? service, ISemanticSearchService? meaning = null)
        {
            _service = service;
            _meaning = meaning;
            if (meaning != null)
            {
                // The model arrived or went, the switch changed, or vectors were updated in the background.
                meaning.Changed += (_, _) => _ = LoadMeaningAsync();
            }
        }

        public BulkObservableCollection<ContentRow> Results { get; } = new();

        /// <summary>Folders whose files are indexed (saved with the index when it is built).</summary>
        /// <summary>Posts a notice when work finishes (plan C12; set by the File Manager).</summary>
        public Action<Winhance.Core.Features.Common.Interfaces.Notice>? Notify { get; set; }

        public ObservableCollection<string> Folders { get; } = new();

        public IReadOnlyList<string> KindChoices => KindFilters;

        /// <summary>Opens a folder in the File Browser (set by the File Manager).</summary>
        public Action<string>? OpenInBrowser { get; set; }

        void IFileListHost.SayStatus(string text) => StatusMessage = text;

        /// <summary>Asks for a folder (set by the view); null when cancelled.</summary>
        public Func<string?>? ChooseFolder { get; set; }

        internal Action<Action> Dispatch { get; set; } = a => a();

        internal Func<DateTime> Now { get; set; } = () => DateTime.Now;

        internal TimeSpan SearchDelay { get; set; } = TimeSpan.FromMilliseconds(250);

        internal Action<string> StartShell { get; set; } = target =>
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });

        internal Action<string> ShowInExplorer { get; set; } = path => Winhance.WPF.Features.Common.Utilities.Explorer.Select(path);

        internal Action<string> SetClipboard { get; set; } = text => System.Windows.Clipboard.SetText(text);

        [ObservableProperty]
        private string _query = string.Empty;

        [ObservableProperty]
        private string _kindFilter = KindFilters[0];

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(ShowInFolderCommand), nameof(OpenFolderInBrowserCommand), nameof(CopyPathCommand))]
        private ContentRow? _selected;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(RemoveFolderCommand))]
        private string? _selectedFolder;

        [ObservableProperty]
        private string _newFolder = string.Empty;

        [ObservableProperty]
        private bool _useOcr = true;

        /// <summary>Gets the OCR languages to pick from: Windows' default, then every OCR language installed (plan D1).</summary>
        public ObservableCollection<OcrLanguageChoice> OcrLanguages { get; } = new();

        [ObservableProperty]
        private OcrLanguageChoice? _selectedOcrLanguage;

        private bool _showingOcrLanguages;

        [ObservableProperty]
        [NotifyCanExecuteChangedFor(nameof(BuildCommand), nameof(CancelBuildCommand))]
        private bool _isBuilding;

        [ObservableProperty]
        private double _progress;

        [ObservableProperty]
        private string _summary = string.Empty;

        [ObservableProperty]
        private string _indexSummary = "No index yet";

        [ObservableProperty]
        private string _ocrInfo = string.Empty;

        [ObservableProperty]
        private string _statusMessage = "Add folders, then click Build Index. Only those folders are read.";

        /// <summary>The folder list differs from what the index holds: Build to read it.</summary>
        [ObservableProperty]
        private bool _foldersChanged;

        private IReadOnlyList<string> _indexedFolders = Array.Empty<string>();

        partial void OnQueryChanged(string value) => _ = SearchSoonAsync();

        partial void OnKindFilterChanged(string value) => _ = SearchSoonAsync(immediately: true);

        partial void OnSelectedOcrLanguageChanged(OcrLanguageChoice? value)
        {
            if (_showingOcrLanguages || value == null || _service == null
                || string.Equals(value.Tag, _service.OcrLanguage, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _service.SetOcrLanguage(value.Tag);
            StatusMessage = $"OCR language: {value.Label}. Click Build Index to read pictures and scans again in it.";
        }

        /// <summary>The picker's choices: Windows' default (named), the installed OCR languages, and a picked language
        /// that is no longer installed (Windows' default is then used).</summary>
        internal static IReadOnlyList<OcrLanguageChoice> OcrChoices(IReadOnlyList<string> installed, string? defaultLanguage, string? picked)
        {
            var choices = new List<OcrLanguageChoice>
            {
                new(null, defaultLanguage is { Length: > 0 } d ? $"Windows default: {LanguageName(d)}" : "Windows default (your languages)"),
            };
            choices.AddRange(installed.Select(tag => new OcrLanguageChoice(tag, LanguageName(tag))));
            if (picked != null && !installed.Contains(picked, StringComparer.OrdinalIgnoreCase))
            {
                choices.Add(new OcrLanguageChoice(picked, $"{LanguageName(picked)}: not installed, Windows default is used"));
            }

            return choices;
        }

        internal static string LanguageName(string tag)
        {
            try
            {
                var culture = CultureInfo.GetCultureInfo(tag);
                return string.Equals(culture.DisplayName, tag, StringComparison.OrdinalIgnoreCase) ? tag : $"{culture.DisplayName} ({tag})";
            }
            catch (CultureNotFoundException)
            {
                return tag;
            }
        }

        private void ShowOcrLanguages(ContentIndexStatus status)
        {
            var picked = _service?.OcrLanguage;
            _showingOcrLanguages = true;
            try
            {
                OcrLanguages.Clear();
                foreach (var choice in OcrChoices(status.OcrLanguages, status.OcrDefaultLanguage, picked))
                {
                    OcrLanguages.Add(choice);
                }

                SelectedOcrLanguage = OcrLanguages.FirstOrDefault(c => string.Equals(c.Tag, picked, StringComparison.OrdinalIgnoreCase))
                    ?? OcrLanguages.FirstOrDefault();
            }
            finally
            {
                _showingOcrLanguages = false;
            }
        }

        /// <summary>Reads the index status (once, when the panel is first shown). A second call while the first is
        /// still reading waits for it.</summary>
        public Task LoadAsync(bool force = false)
        {
            if (_service == null)
            {
                return Task.CompletedTask;
            }

            if (_loading != null && !force)
            {
                return _loading;
            }

            return _loading = LoadCoreAsync(_service);
        }

        private async Task LoadCoreAsync(IContentSearchService service)
        {
            var status = await service.GetStatusAsync(checkOcr: true).ConfigureAwait(false);
            Dispatch(() => ApplyStatus(status, replaceFolders: true));
            await LoadMeaningAsync().ConfigureAwait(false);
        }

        /// <summary>
        /// Plan D7, "Search inside with Winhance-FS" in Explorer's right-click menu: searches inside
        /// <paramref name="folder"/>. When the index holds it, the search box gets the folder filter and the words
        /// typed after it search that folder; otherwise the folder is added to the list, to be read with Build Index.
        /// The index status is read first, so the list keeps the folders already indexed.
        /// </summary>
        public async Task SearchInsideAsync(string folder)
        {
            try
            {
                await LoadAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // The status could not be read: the folder is still added below, to be read with Build Index.
            }

            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatch(() =>
            {
                try
                {
                    ApplySearchInside(folder);
                }
                finally
                {
                    done.TrySetResult();
                }
            });
            await done.Task.ConfigureAwait(false);
        }

        internal void ApplySearchInside(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            folder = folder.Length > 3 ? folder.TrimEnd('\\', '/') : folder;
            if (_indexedFolders.Any(f => string.Equals(f.TrimEnd('\\', '/'), folder, StringComparison.OrdinalIgnoreCase) || IsInside(folder, f)))
            {
                Query = $"\"folder:{folder}\" ";
                StatusMessage = $"Searching inside {folder}: type words after the folder filter to find the files there that contain them.";
                return;
            }

            NewFolder = folder;
            AddFolder();
            NewFolder = string.Empty;
            StatusMessage = $"{folder} is not in the index yet. Click Build Index to read it, then type words to find the files that contain them.";
        }

        private void ApplyStatus(ContentIndexStatus status, bool replaceFolders)
        {
            _indexedFolders = status.Folders;
            if (replaceFolders && Folders.Count == 0)
            {
                // No index yet (a new PC, an imported setup): the folders saved with the settings (plan D14).
                var folders = status.Folders.Count > 0 ? status.Folders : _service?.SavedFolders ?? Array.Empty<string>();
                foreach (var f in folders)
                {
                    Folders.Add(f);
                }

                SelectedFolder = Folders.FirstOrDefault();
                UseOcr = status.Ocr;
            }

            UpdateFoldersChanged();
            if (status.Error != null)
            {
                StatusMessage = status.Error;
            }

            IndexSummary = !status.Exists
                ? "No index yet"
                : $"{status.Files:N0} files in {status.Folders.Count} folder{(status.Folders.Count == 1 ? string.Empty : "s")}" +
                  (status.ReadWithOcr > 0 ? $", {status.ReadWithOcr:N0} read with OCR" : string.Empty) +
                  (status.Built is { } built ? $", updated {Ago(built)}" : string.Empty);
            if (status.OcrAvailable is { } ocr)
            {
                OcrInfo = ocr
                    ? $"OCR languages on this PC: {string.Join(", ", status.OcrLanguages)}" +
                      (status.OcrEngine is { Length: > 0 } engine ? $" ({engine})" : string.Empty) +
                      (status.OcrEngineNote is { Length: > 0 } note ? $". {note}" : string.Empty)
                    : "Windows has no OCR language for your languages: pictures are skipped (Settings > Time & language > Language > add a language with OCR).";
                ShowOcrLanguages(status);
            }

            if (replaceFolders && status.Exists && Results.Count == 0 && string.IsNullOrWhiteSpace(Query))
            {
                StatusMessage = "Type words to find files that contain them.";
            }
        }

        internal string Ago(DateTime when)
        {
            var span = Now() - when;
            return span.TotalMinutes < 1 ? "just now"
                : span.TotalHours < 1 ? $"{(int)span.TotalMinutes} min ago"
                : span.TotalDays < 1 ? $"{(int)span.TotalHours} h ago"
                : span.TotalDays < 2 ? "yesterday"
                : $"{(int)span.TotalDays} days ago";
        }

        private void UpdateFoldersChanged() =>
            FoldersChanged = !Folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .SequenceEqual(_indexedFolders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

        // ----- folders -----

        [RelayCommand]
        private void AddFolder()
        {
            var folder = string.IsNullOrWhiteSpace(NewFolder) ? ChooseFolder?.Invoke() : NewFolder;
            if (string.IsNullOrWhiteSpace(folder))
            {
                return;
            }

            folder = Environment.ExpandEnvironmentVariables(folder.Trim().Trim('"'));
            if (!Directory.Exists(folder))
            {
                StatusMessage = $"Folder not found: {folder}";
                return;
            }

            folder = Path.GetFullPath(folder);
            if (folder.Length > 3)
            {
                folder = folder.TrimEnd('\\', '/');
            }

            if (Folders.Any(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase)))
            {
                StatusMessage = $"{folder} is already in the list";
                return;
            }

            if (Folders.FirstOrDefault(f => IsInside(folder, f)) is { } parent)
            {
                StatusMessage = $"{folder} is already included: it is inside {parent}";
                return;
            }

            Folders.Add(folder);
            SelectedFolder = folder;
            NewFolder = string.Empty;
            UpdateFoldersChanged();
            StatusMessage = $"Added {folder}. Click Build Index to read it.";
        }

        /// <summary>Documents, Desktop, Downloads and Pictures of the current user (those that exist).</summary>
        [RelayCommand]
        private void AddMyFolders()
        {
            var added = 0;
            foreach (var special in new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.Desktop, Environment.SpecialFolder.MyPictures })
            {
                added += TryAdd(Environment.GetFolderPath(special)) ? 1 : 0;
            }

            var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            added += TryAdd(downloads) ? 1 : 0;
            SelectedFolder ??= Folders.FirstOrDefault();
            UpdateFoldersChanged();
            StatusMessage = added == 0
                ? "Your Documents, Desktop, Downloads and Pictures folders are already in the list."
                : $"Added {added} folder{(added == 1 ? string.Empty : "s")}. Click Build Index to read them.";
        }

        private bool TryAdd(string folder)
        {
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)
                || Folders.Any(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase) || IsInside(folder, f)))
            {
                return false;
            }

            Folders.Add(folder);
            return true;
        }

        internal static bool IsInside(string folder, string parent)
        {
            var p = parent.TrimEnd('\\', '/') + "\\";
            return folder.StartsWith(p, StringComparison.OrdinalIgnoreCase);
        }

        [RelayCommand(CanExecute = nameof(CanRemoveFolder))]
        private void RemoveFolder()
        {
            if (SelectedFolder is { } folder)
            {
                Folders.Remove(folder);
                SelectedFolder = Folders.FirstOrDefault();
                UpdateFoldersChanged();
                StatusMessage = $"Removed {folder}. Click Build Index to drop its files from the index.";
            }
        }

        private bool CanRemoveFolder() => SelectedFolder != null;

        // ----- build -----

        [RelayCommand(CanExecute = nameof(CanBuild))]
        public async Task BuildAsync()
        {
            if (_service == null)
            {
                return;
            }

            if (Folders.Count == 0)
            {
                StatusMessage = "Add at least one folder first (or click Add My Folders).";
                return;
            }

            _buildCts = new CancellationTokenSource();
            var started = Stopwatch.StartNew();
            IsBuilding = true;
            Progress = 0;
            StatusMessage = "Finding files...";
            var progress = new Progress<ContentBuildProgress>(p => Dispatch(() =>
            {
                Progress = p.Total == 0 ? 0 : 100.0 * p.Done / p.Total;
                StatusMessage = p.Phase switch
                {
                    0 => $"Finding files... {p.Total:N0} so far",
                    1 => $"Reading files: {p.Done:N0} of {p.Total:N0}{(UseOcr ? " (pictures and scans with OCR take longer)" : string.Empty)}",
                    _ => "Saving the index...",
                };
            }));
            try
            {
                var result = await _service.BuildAsync(Folders.ToList(), UseOcr, progress, _buildCts.Token).ConfigureAwait(false);
                var status = await _service.GetStatusAsync(checkOcr: false).ConfigureAwait(false);
                Dispatch(() =>
                {
                    StatusMessage = Describe(result);
                    if (result.Ok)
                    {
                        // Plan D11: new and changed files get their search-by-meaning vectors (when it is on).
                        _meaning?.RequestUpdate();
                        ApplyStatus(status, replaceFolders: false);
                        Notify?.Invoke(new Winhance.Core.Features.Common.Interfaces.Notice(
                            Winhance.Core.Features.Common.Interfaces.NoticeKind.ContentIndexBuilt,
                            "Inside-files index built",
                            StatusMessage,
                            started.Elapsed));
                    }
                });
                if (result.Ok && !string.IsNullOrWhiteSpace(Query))
                {
                    await SearchNowAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                Dispatch(() =>
                {
                    IsBuilding = false;
                    Progress = 0;
                });
                _buildCts.Dispose();
                _buildCts = null;
            }
        }

        private bool CanBuild() => !IsBuilding;

        [RelayCommand(CanExecute = nameof(IsBuilding))]
        private void CancelBuild()
        {
            _buildCts?.Cancel();
            StatusMessage = "Stopping...";
        }

        internal static string Describe(ContentBuildResult r)
        {
            if (r.Cancelled)
            {
                return "Stopped. The index is as it was before.";
            }

            if (!r.Ok)
            {
                return $"The index could not be built: {r.Error}";
            }

            var parts = new List<string> { $"Indexed {r.Files:N0} files in {r.Seconds:0.#} s" };
            if (r.Read > 0 || r.Reused > 0)
            {
                parts.Add(r.Reused > 0 ? $"{r.Read:N0} read, {r.Reused:N0} unchanged" : $"{r.Read:N0} read");
            }

            if (r.OcrRead > 0)
            {
                parts.Add($"{r.OcrRead:N0} with OCR");
            }

            if (r.Removed > 0)
            {
                parts.Add($"{r.Removed:N0} gone");
            }

            if (r.Failed - r.NoOcrLanguage > 0)
            {
                parts.Add($"{r.Failed - r.NoOcrLanguage:N0} could not be read");
            }

            if (r.NoOcrLanguage > 0)
            {
                // Plan S4: say why, as the OCR line under the folder list does.
                parts.Add($"{r.NoOcrLanguage:N0} picture{(r.NoOcrLanguage == 1 ? string.Empty : "s")} not read: Windows has no OCR language for your languages");
            }

            if (r.OnlineOnly > 0)
            {
                parts.Add($"{r.OnlineOnly:N0} online-only cloud files skipped (not downloaded)");
            }

            if (r.TooLarge > 0)
            {
                parts.Add($"{r.TooLarge:N0} too large to read, left out (over 32 MB of text, 200 MB for Office files and PDFs, 60 MB for pictures)");
            }

            return string.Join("; ", parts) + ".";
        }

        // ----- search -----

        private async Task SearchSoonAsync(bool immediately = false)
        {
            _searchCts?.Cancel();
            var cts = _searchCts = new CancellationTokenSource();

            // The request is numbered and its input captured now, before the delay: an earlier search finishing
            // during the delay must not show its rows under the new query.
            var generation = Interlocked.Increment(ref _searchGeneration);
            var text = Query.Trim();
            var kinds = Kinds();
            try
            {
                if (!immediately && SearchDelay > TimeSpan.Zero)
                {
                    await Task.Delay(SearchDelay, cts.Token).ConfigureAwait(false);
                }

                await SearchCoreAsync(generation, text, kinds, replacesPending: true, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // a newer search replaced this one
            }
        }

        [RelayCommand]
        public async Task SearchNowAsync()
        {
            // A manual search replaces a pending search-as-you-type one, and the engine never drops it for a later one.
            _searchCts?.Cancel();
            var generation = Interlocked.Increment(ref _searchGeneration);
            await SearchCoreAsync(generation, Query.Trim(), Kinds(), replacesPending: false, CancellationToken.None).ConfigureAwait(false);
        }

        /// <summary>Only the newest request (<paramref name="generation"/>) may show its results.</summary>
        private async Task SearchCoreAsync(int generation, string text, IReadOnlyList<ContentKind>? kinds, bool replacesPending, CancellationToken ct)
        {
            if (_service == null)
            {
                return;
            }

            if (text.Length == 0)
            {
                Dispatch(() =>
                {
                    if (generation != Volatile.Read(ref _searchGeneration))
                    {
                        return;
                    }

                    KeepResults(Array.Empty<ContentHit>(), Array.Empty<string>());
                    _meaningHits = Array.Empty<ContentHit>();
                    Results.Clear();
                    Summary = string.Empty;
                });
                return;
            }

            var result = await _service.SearchAsync(new ContentSearchQuery(text) { Kinds = kinds, Limit = 200, ReplacesPending = replacesPending }, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var byMeaning = result.Error == null && result.HasIndex
                ? await SearchMeaningAsync(text, kinds, result.Hits, ct).ConfigureAwait(false)
                : Array.Empty<ContentHit>();
            ct.ThrowIfCancellationRequested();
            Dispatch(() =>
            {
                if (generation != Volatile.Read(ref _searchGeneration))
                {
                    return;
                }

                KeepResults(Array.Empty<ContentHit>(), Array.Empty<string>());
                _meaningHits = Array.Empty<ContentHit>();
                Results.Clear();
                if (!result.HasIndex && !result.EngineUnavailable)
                {
                    Summary = string.Empty;
                    StatusMessage = "There is no index yet: add folders and click Build Index.";
                    return;
                }

                if (result.Error != null)
                {
                    Summary = string.Empty;
                    StatusMessage = result.Error;
                    return;
                }

                KeepResults(result.Hits, result.Words);
                _meaningHits = byMeaning;
                ShowResults();
                var wordRows = result.Hits.Count;
                Summary = (result.Total == 0 ? "No files" : result.Total > wordRows
                    ? $"{wordRows} of {result.Total:N0} files"
                    : $"{result.Total:N0} file{(result.Total == 1 ? string.Empty : "s")}") +
                    (byMeaning.Count > 0 ? $", {byMeaning.Count:N0} more by meaning" : string.Empty);
                StatusMessage = result.Total == 0 && byMeaning.Count > 0
                    ? $"No indexed file has these words; {byMeaning.Count:N0} file{(byMeaning.Count == 1 ? " is" : "s are")} about the same thing (By meaning)."
                    : result.Total == 0 && result.Words.Count == 0
                    ? "Type words to search inside files; filters such as ext: or dm: only narrow them down."
                    : result.Total == 0
                    ? $"No indexed file matches \"{text}\". " +
                      (FoldersChanged ? "The folder list changed: Build Index to read the new folders." : "Files changed since the last build? Click Build Index to update.")
                    : "Double-click a file to open it.";
            });
        }

        internal IReadOnlyList<ContentKind> Kinds() => Array.IndexOf(KindFilters, KindFilter) switch
        {
            1 => new[] { ContentKind.Office, ContentKind.Pdf, ContentKind.Rtf },
            2 => new[] { ContentKind.Pdf },
            3 => new[] { ContentKind.Image },
            4 => new[] { ContentKind.Text },
            5 => new[] { ContentKind.Html },
            6 => new[] { ContentKind.Mail },
            7 => new[] { ContentKind.Media },
            8 => new[] { ContentKind.Archive },
            _ => Array.Empty<ContentKind>(),
        };

        // ----- results -----

        private bool HasSelection() => Selected != null;

        [RelayCommand(CanExecute = nameof(HasSelection))]
        private void Open() => Try(() => StartShell(Selected!.Hit.Path), "open it");

        [RelayCommand(CanExecute = nameof(HasSelection))]
        private void ShowInFolder() => Try(() => ShowInExplorer(Selected!.Hit.Path), "show it in its folder");

        [RelayCommand(CanExecute = nameof(HasSelection))]
        private void OpenFolderInBrowser()
        {
            var folder = Selected?.Hit.Folder;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                StatusMessage = "That folder no longer exists";
                return;
            }

            OpenInBrowser?.Invoke(folder);
        }

        [RelayCommand(CanExecute = nameof(HasSelection))]
        private void CopyPath() => Try(() => SetClipboard(Selected!.Hit.Path), "copy the path");

        private void Try(Action action, string what)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                StatusMessage = $"Could not {what}: {ex.Message}";
            }
        }
    }

    /// <summary>An OCR language to pick: its tag ("de-DE"), or null for Windows' default.</summary>
    public sealed record OcrLanguageChoice(string? Tag, string Label)
    {
        public override string ToString() => Label;
    }

    /// <summary>A file in the results.</summary>
    public sealed class ContentRow(ContentHit hit, IReadOnlyList<string>? words = null) : IListedFile
    {
        private IReadOnlyList<TextPart>? _parts;

        public ContentHit Hit { get; } = hit;

        public string ListedPath => Hit.Path;

        /// <summary>Gets the folder to show above this file when results are grouped by folder (first file of it).</summary>
        public string? FolderHeader { get; init; }

        public bool HasFolderHeader => FolderHeader != null;

        /// <summary>Gets the heading above the first file found by meaning only (plan D11), or null.</summary>
        public string? GroupHeader { get; init; }

        public bool HasGroupHeader => GroupHeader != null;

        /// <summary>Gets whether this file was found by meaning, not by its words.</summary>
        public bool IsByMeaning { get; init; }

        /// <summary>Gets "  ·  72 % alike" for a file found by meaning, or nothing.</summary>
        public string MeaningSuffix => IsByMeaning ? $"  ·  {Hit.Score:P0} alike" : string.Empty;

        /// <summary>Gets the snippet with the searched words marked.</summary>
        public IReadOnlyList<TextPart> SnippetParts => _parts ??= ContentSearchViewModel.Highlight(Hit.Snippet, words ?? Array.Empty<string>());

        /// <summary>Gets "page 3" for a PDF whose match is on a known page.</summary>
        public string PageText => Hit.Page is { } p ? $"page {p}" : string.Empty;

        public bool HasPage => Hit.Page != null;

        /// <summary>Gets "  ·  page 3" after the folder, or nothing.</summary>
        public string PageSuffix => Hit.Page is { } p ? $"  ·  page {p}" : string.Empty;

        public string Name => Hit.Name;

        public string Folder => Hit.Folder;

        public string Snippet => Hit.Snippet;

        public string KindText => Hit.Kind switch
        {
            ContentKind.Office => Path.GetExtension(Hit.Name).TrimStart('.').ToUpperInvariant() is { Length: > 0 } ext ? ext : "Office",
            ContentKind.Pdf => Hit.Note?.Contains("OCR", StringComparison.Ordinal) == true ? "PDF (scan)" : "PDF",
            ContentKind.Image => "Picture",
            ContentKind.Html => "Web page",
            ContentKind.Rtf => "RTF",
            ContentKind.Mail => "Mail",
            ContentKind.Archive => "Zip",
            ContentKind.Media => Path.GetExtension(Hit.Name).ToLowerInvariant() is ".mp4" or ".m4v" or ".mov" or ".3gp" ? "Video" : "Music",
            _ => "Text",
        };

        public string ModifiedText => Hit.Modified == DateTime.MinValue ? string.Empty : Hit.Modified.ToString("yyyy-MM-dd HH:mm");

        public string SizeText => FormatSize(Hit.Size);

        internal static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB" };
            double size = bytes;
            var unit = 0;
            while (size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }

            return unit == 0 ? $"{bytes} B" : $"{size:0.#} {units[unit]}";
        }
    }
}
