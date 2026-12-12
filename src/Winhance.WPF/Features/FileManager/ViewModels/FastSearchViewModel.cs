using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>
/// Search tab: instant file-name search over whole drives (read from the NTFS file table) and folders.
/// </summary>
public partial class FastSearchViewModel : ObservableObject, IFileListHost
{
    /// <summary>Opens a folder in the File Browser tab (set by the File Manager).</summary>
    public Action<string>? OpenInBrowser { get; set; }

    void IFileListHost.SayStatus(string text) => StatusMessage = text;

    private const int ResultLimit = 500;
    private readonly INexusIndexerService? _engine;
    private readonly IDriveCatalogService? _catalogs;
    private readonly object _resultsLock = new();
    private CancellationTokenSource? _buildCts;
    private CancellationTokenSource? _searchCts;
    private bool _loadStarted;

    [ObservableProperty]
    private string _query = string.Empty;

    /// <summary>"Inside files" is shown instead of the file-name search.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNameMode))]
    private bool _isContentMode;

    /// <summary>Names and Inside files at once (plan D4): one query, results in two groups.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNameMode))]
    private bool _isBothMode;

    /// <summary>Search inside files (set by the File Manager).</summary>
    public ContentSearchViewModel? Content { get; set; }

    /// <summary>Gets or sets whether only file names are searched. Setting it to false shows Inside files.</summary>
    public bool IsNameMode
    {
        get => !IsContentMode && !IsBothMode;
        set
        {
            if (value)
            {
                IsContentMode = false;
                IsBothMode = false;
            }
            else if (!IsBothMode)
            {
                IsContentMode = true;
            }
        }
    }

    partial void OnIsContentModeChanged(bool value)
    {
        if (value)
        {
            IsBothMode = false;
            _ = Content?.LoadAsync();
        }
    }

    partial void OnIsBothModeChanged(bool value)
    {
        if (value)
        {
            IsContentMode = false;
            if (Content != null)
            {
                _ = Content.LoadAsync();
                Content.Query = Query; // the inside-files group follows the one search box
            }
        }
    }

    [ObservableProperty]
    private FastSearchRow? _selectedResult;

    [ObservableProperty]
    private string _resultSummary = string.Empty;

    [ObservableProperty]
    private string _indexSummary = "No index yet";

    [ObservableProperty]
    private string _statusMessage = "Pick drives or folders and click Build Index.";

    [ObservableProperty]
    private bool _isBuilding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EmptyHint))]
    private bool _hasIndex;

    /// <summary>Gets what the empty result list says: how to search, or how to build the index first.</summary>
    public string EmptyHint => HasIndex
        ? "Type a name to search every indexed drive instantly"
        : "Tick drives (or add folders) and click 'Build Index'. Whole drives take seconds";

    [ObservableProperty]
    private string _newFolder = string.Empty;

    [ObservableProperty]
    private string? _selectedFolder;

    [ObservableProperty]
    private SortChoice _selectedSort = SortChoices[0];

    public static IReadOnlyList<SortChoice> SortChoices { get; } = new[]
    {
        new SortChoice("Best match", NexusSort.Relevance),
        new SortChoice("Largest first", NexusSort.Size),
        new SortChoice("Newest first", NexusSort.Modified),
    };

    public FastSearchViewModel(INexusIndexerService? engine, IDriveCatalogService? catalogs = null)
    {
        _engine = engine;
        _catalogs = catalogs?.IsAvailable == true ? catalogs : null;
        BindingOperations.EnableCollectionSynchronization(Results, _resultsLock);
        if (_catalogs != null)
        {
            _catalogs.CatalogsChanged += (_, _) => OnUi(ShowCatalogs);
        }

        foreach (var drive in SafeDrives())
        {
            Drives.Add(new DriveChoice(drive.Root, drive.Label, drive.IsFixed));
        }

        if (_engine == null || !_engine.IsAvailable)
        {
            StatusMessage = _engine?.UnavailableReason ?? "The search engine is not available.";
        }
        else
        {
            _engine.LiveStatusChanged += (_, _) => OnUi(() => LiveSummary = DescribeLive(_engine.GetLiveStatus()));

            // 2.0: an index loaded or rebuilt in the background (start-up check, repair) shows up here by itself.
            _engine.IndexChanged += (_, _) => OnUi(() =>
            {
                if (_loadStarted && !IsBuilding && _engine.Current is { } current)
                {
                    ShowIndex(current);
                    if (StatusMessage.StartsWith("The saved", StringComparison.Ordinal))
                    {
                        StatusMessage = "Ready. Type to search.";
                    }
                }
            });
        }
    }

    /// <summary>Gets which indexed drives are kept up to date by themselves (1.9.0), and why others are not.</summary>
    [ObservableProperty]
    private string _liveSummary = string.Empty;

    /// <summary>One line about live updates for the Search tab.</summary>
    public static string DescribeLive(NexusLiveStatus status)
    {
        if (!status.Running || status.Roots.Count == 0)
        {
            return string.Empty;
        }

        var live = status.Roots.Where(r => r.Live).Select(r => r.Path).ToList();
        var off = status.Roots.Where(r => !r.Live).ToList();
        var text = live.Count > 0
            ? $"Kept up to date as files change: {string.Join(", ", live)}"
            : "Not kept up to date automatically";
        if (off.Count > 0)
        {
            // A journal that moved on is rebuilt by itself in the background (2.0); say so instead of "rebuild".
            var why = off[0].NeedsRebuild ? "changes were missed while it was not watching; it is being built again in the background" : off[0].Reason;
            text += live.Count > 0 ? $" · not {string.Join(", ", off.Select(r => r.Path))} ({why})" : $" ({why})";
        }

        return text + (status.Error != null ? $" · {status.Error}" : string.Empty);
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
            dispatcher.BeginInvoke(action);
        }
    }

    public BulkObservableCollection<FastSearchRow> Results { get; } = new();

    /// <summary>Posts a notice when work finishes (plan C12; set by the File Manager).</summary>
    public Action<Winhance.Core.Features.Common.Interfaces.Notice>? Notify { get; set; }

    public ObservableCollection<DriveChoice> Drives { get; } = new();

    public ObservableCollection<string> Folders { get; } = new();

    public bool IsEngineAvailable => _engine?.IsAvailable == true;

    public string EngineText => _engine?.IsAvailable == true ? $"Rust engine {_engine.EngineVersion}" : "Engine missing";

    public static string SyntaxHelp =>
        "tax 2024 — all words  ·  \"exact phrase\"  ·  invoice OR receipt  ·  *.iso  IMG_????.jpg — wildcards  ·  projects\\ readme — path contains  ·  " +
        "!backup  NOT backup — exclude  ·  ext:pdf;docx  ·  kind:photos  ·  file:  folder:  folder:C:\\Projects  ·  size:>1gb  size:10mb..2gb  ·  " +
        "dm:today  dm:7d  dm:>30d  dm:2024-03  ·  regex:^IMG_\\d+";

    /// <summary>Loads the saved index the first time the tab is shown.</summary>
    public async Task EnsureLoadedAsync()
    {
        if (_loadStarted || _engine == null || !_engine.IsAvailable)
        {
            return;
        }

        _loadStarted = true;
        if (_catalogs != null)
        {
            try
            {
                await _catalogs.RefreshListAsync();
            }
            catch (Exception ex)
            {
                StatusMessage = $"The drive catalogs could not be read: {ex.Message}";
            }
        }

        if (_engine.HasIndex)
        {
            ShowIndex(_engine.Current!);
            return;
        }

        if (!File.Exists(_engine.IndexFilePath))
        {
            return;
        }

        StatusMessage = "Loading the saved index...";
        try
        {
            var info = await _engine.LoadSavedIndexAsync();
            if (info != null)
            {
                ShowIndex(info);
                StatusMessage = "Ready. Type to search.";
                await RunSearchAsync(Query);
            }
            else
            {
                StatusMessage = _engine.RepairNote ?? "The saved index could not be read. Click Build Index to make a new one.";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"The saved index could not be loaded: {ex.Message}";
        }
    }

    partial void OnQueryChanged(string value)
    {
        _ = DebouncedSearchAsync(value);
        if (IsBothMode && Content != null)
        {
            Content.Query = value; // searched after its own short pause, like the name search
        }
    }

    partial void OnSelectedSortChanged(SortChoice value) => _ = DebouncedSearchAsync(Query);

    private async Task DebouncedSearchAsync(string text)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        try
        {
            await Task.Delay(120, cts.Token);
            await RunSearchAsync(text, cts.Token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Runs a search now (used by Enter and by tests); with both groups shown, the inside-files one too.</summary>
    [RelayCommand]
    private async Task SearchNow()
    {
        if (IsBothMode && Content != null)
        {
            Content.Query = Query;
            await Task.WhenAll(RunSearchAsync(Query), Content.SearchNowAsync());
            return;
        }

        await RunSearchAsync(Query);
    }

    private async Task RunSearchAsync(string text, CancellationToken ct = default)
    {
        if (_engine == null || (!_engine.HasIndex && !HasCatalogs))
        {
            // Nothing left to search (e.g. the last catalog was forgotten): rows from before must not stay openable.
            lock (_resultsLock)
            {
                Results.Clear();
            }

            SelectedResult = null;
            if (!string.IsNullOrWhiteSpace(text))
            {
                ResultSummary = _engine?.IsAvailable == true ? "Build an index first" : string.Empty;
            }

            return;
        }

        // A drive that comes or goes while this search runs makes its result out of date (a new search follows).
        var connectivity = Volatile.Read(ref _connectivityGeneration);

        // One order for both sources: the sort may change while the main search runs.
        var sort = SelectedSort.Sort;
        if (string.IsNullOrWhiteSpace(text) && sort == NexusSort.Relevance)
        {
            lock (_resultsLock)
            {
                Results.Clear();
            }

            ResultSummary = string.Empty;
            return;
        }

        Interlocked.Increment(ref _searchesRunning);
        try
        {
            var result = await _engine.SearchAsync(text, ResultLimit, ct, sort);
            if (_catalogs != null && HasCatalogs)
            {
                // 2.1 (plan Z7): files on catalogued USB disks, SD cards and external drives, connected or not.
                result = await _catalogs.AddCatalogHitsAsync(result, text, ResultLimit, sort, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (connectivity != Volatile.Read(ref _connectivityGeneration))
            {
                return;
            }

            lock (_resultsLock)
            {
                Results.ReplaceAll(result.Results.Select(entry => new FastSearchRow(entry)));
            }

            ResultSummary = result.Total == 0
                ? $"No matches · {result.Milliseconds} ms"
                : result.Total > result.Results.Count
                    ? $"{result.Total:N0} matches · {result.Milliseconds} ms · showing the best {result.Results.Count:N0}"
                    : $"{Plural(result.Total, "match", "matches")} · {result.Milliseconds} ms";
            var offline = result.Results.Count(r => r.NotConnected);
            if (offline > 0)
            {
                ResultSummary += $" · {offline:N0} on drives not connected";
            }

            SelectedResult = Results.FirstOrDefault();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                return; // a newer search replaced this one; its error must not overwrite the newer results
            }

            // The current query was rejected (e.g. a bad regex): drop the previous query's rows so none of them
            // can be opened as if they matched.
            lock (_resultsLock)
            {
                Results.Clear();
            }

            SelectedResult = null;
            ResultSummary = $"Search failed: {ex.Message}";
        }
        finally
        {
            Interlocked.Decrement(ref _searchesRunning);
        }
    }

    private int _connectivityGeneration;
    private int _searchesRunning;

    [RelayCommand]
    private void AddFolder()
    {
        var path = NewFolder.Trim().Trim('"');
        if (path.Length == 0)
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Choose folders to include in the index", Multiselect = true };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            foreach (var folder in dialog.FolderNames)
            {
                AddFolderPath(folder);
            }

            return;
        }

        if (!Directory.Exists(path))
        {
            StatusMessage = $"Folder not found: {path}";
            return;
        }

        AddFolderPath(path);
        NewFolder = string.Empty;
    }

    private void AddFolderPath(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd('\\');
        if (full.Length == 2 && full[1] == ':')
        {
            var drive = Drives.FirstOrDefault(d => d.Root.StartsWith(full, StringComparison.OrdinalIgnoreCase));
            if (drive != null)
            {
                drive.IsSelected = true;
                return;
            }

            full += "\\";
        }

        if (!Folders.Contains(full, StringComparer.OrdinalIgnoreCase))
        {
            Folders.Add(full);
        }

        SelectedFolder = Folders.First(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase));
        StatusMessage = $"Added {full}. Click Build Index to include it.";
    }

    [RelayCommand]
    private void RemoveFolder()
    {
        if (SelectedFolder != null)
        {
            Folders.Remove(SelectedFolder);
            SelectedFolder = Folders.FirstOrDefault();
        }
    }

    /// <summary>Roots that will be indexed: ticked drives plus added folders.</summary>
    public IReadOnlyList<string> SelectedRoots =>
        Drives.Where(d => d.IsSelected).Select(d => d.Root).Concat(Folders).ToList();

    [RelayCommand]
    private async Task BuildIndexAsync()
    {
        if (_engine == null || !_engine.IsAvailable)
        {
            StatusMessage = _engine?.UnavailableReason ?? "The search engine is not available.";
            return;
        }

        var roots = SelectedRoots;
        if (roots.Count == 0)
        {
            StatusMessage = "Tick at least one drive or add a folder.";
            return;
        }

        _buildCts = new CancellationTokenSource();
        IsBuilding = true;
        StatusMessage = $"Indexing {string.Join(", ", roots)}...";
        var started = Stopwatch.StartNew();
        // Progress reports are posted asynchronously; one queued before the build finished must not
        // overwrite the final message.
        var progressGate = new object();
        var finished = false;
        var progress = new Progress<long>(n =>
        {
            lock (progressGate)
            {
                if (!finished)
                {
                    StatusMessage = $"Indexing {string.Join(", ", roots)}... {n:N0} items found ({started.Elapsed.TotalSeconds:0} s)";
                }
            }
        });
        try
        {
            NexusIndexInfo info;
            try
            {
                info = await _engine.BuildIndexAsync(roots, progress, _buildCts.Token);
            }
            finally
            {
                lock (progressGate)
                {
                    finished = true;
                }
            }

            ShowIndex(info);
            var notes = info.Roots.Where(r => r.Note != null).Select(r => $"{r.Path}: {r.Note}").ToList();
            StatusMessage = $"Indexed {info.Files + info.Folders:N0} items in {info.BuildMilliseconds / 1000.0:0.0} s." +
                            (notes.Count > 0 ? " " + string.Join(" ", notes) : string.Empty) +
                            // Plan S4 (full disk): say the index lasts only until Winhance closes.
                            (info.SaveError != null
                                ? $" Not saved: {info.SaveError}. It works until Winhance closes; drives kept up to date save it once there is room."
                                : string.Empty);
            Notify?.Invoke(new Winhance.Core.Features.Common.Interfaces.Notice(
                Winhance.Core.Features.Common.Interfaces.NoticeKind.SearchIndexBuilt,
                "Search index built",
                $"{info.Files + info.Folders:N0} items in {string.Join(", ", roots)}",
                started.Elapsed));
            await RunSearchAsync(Query);
        }
        catch (OperationCanceledException)
        {
            StatusMessage = _engine.HasIndex ? "Cancelled. The previous index is still in use." : "Cancelled.";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Indexing failed: {ex.Message}";
        }
        finally
        {
            IsBuilding = false;
            _buildCts?.Dispose();
            _buildCts = null;
        }
    }

    [RelayCommand]
    private void CancelBuild() => _buildCts?.Cancel();

    private void ShowIndex(NexusIndexInfo info)
    {
        HasIndex = true;
        var where = string.Join(", ", info.Roots.Select(r => r.Method == "mft" ? $"{r.Path} (drive table)" : r.Path));
        IndexSummary = $"{info.Files + info.Folders:N0} items · {where} · built {Ago(info.BuiltUtc)} in {info.BuildMilliseconds / 1000.0:0.0} s";
        if (_engine != null)
        {
            LiveSummary = DescribeLive(_engine.GetLiveStatus());
        }
        foreach (var drive in Drives)
        {
            drive.IsSelected = info.Roots.Any(r => string.Equals(r.Path, drive.Root, StringComparison.OrdinalIgnoreCase));
        }

        Folders.Clear();
        foreach (var root in info.Roots.Where(r => !Drives.Any(d => string.Equals(d.Root, r.Path, StringComparison.OrdinalIgnoreCase))))
        {
            Folders.Add(root.Path);
        }

        SelectedFolder = Folders.FirstOrDefault();
    }

    [RelayCommand]
    private void OpenItem(FastSearchRow? row)
    {
        row ??= SelectedResult;
        if (row == null)
        {
            return;
        }

        if (row.Entry.NotConnected)
        {
            StatusMessage = NotConnectedMessage(row);
            return;
        }

        if (row.Entry.Missing || !(File.Exists(row.Entry.Path) || Directory.Exists(row.Entry.Path)))
        {
            StatusMessage = $"{row.Entry.Path} no longer exists. Build the index again to refresh it.";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(row.Entry.Path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open: {ex.Message}";
        }
    }

    [RelayCommand]
    private void OpenLocation(FastSearchRow? row)
    {
        row ??= SelectedResult;
        if (row == null)
        {
            return;
        }

        if (row.Entry.NotConnected)
        {
            StatusMessage = NotConnectedMessage(row);
            return;
        }

        try
        {
            var args = File.Exists(row.Entry.Path) || Directory.Exists(row.Entry.Path)
                ? $"/select,\"{row.Entry.Path}\""
                : $"\"{row.Entry.Folder}\"";
            Process.Start(new ProcessStartInfo("explorer.exe", args) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not open the folder: {ex.Message}";
        }
    }

    [RelayCommand]
    private void CopyPath(FastSearchRow? row)
    {
        row ??= SelectedResult;
        if (row == null)
        {
            return;
        }

        try
        {
            Clipboard.SetText(row.Entry.Path);
            StatusMessage = $"Copied: {row.Entry.Path}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not copy: {ex.Message}";
        }
    }

    /// <summary>Gets the catalogued USB disks, SD cards and external drives (2.1, plan Z7).</summary>
    public ObservableCollection<CatalogedDriveRow> CatalogedDrives { get; } = new();

    [ObservableProperty]
    private bool _hasCatalogs;

    [ObservableProperty]
    private int _catalogCount;

    private void ShowCatalogs()
    {
        var list = _catalogs?.Catalogs ?? Array.Empty<DriveCatalog>();
        CatalogedDrives.Clear();
        foreach (var catalog in list)
        {
            CatalogedDrives.Add(new CatalogedDriveRow(catalog));
        }

        CatalogCount = list.Count;
        HasCatalogs = list.Count > 0;

        // A drive that came or went: the results it has must say so (open, or "not connected") without a new search.
        var connected = string.Join("|", list.Where(c => c.IsConnected).Select(c => c.Serial + "@" + c.ConnectedAt).Order(StringComparer.OrdinalIgnoreCase));
        var changed = _connectedCatalogs != null && !string.Equals(connected, _connectedCatalogs, StringComparison.OrdinalIgnoreCase);
        _connectedCatalogs = connected;
        bool hasCatalogRows;
        lock (_resultsLock)
        {
            hasCatalogRows = Results.Any(r => r.Entry.Catalog != null);
        }

        if (changed && (hasCatalogRows || Volatile.Read(ref _searchesRunning) > 0))
        {
            Interlocked.Increment(ref _connectivityGeneration); // a search still running would show the old state
            _ = DebouncedSearchAsync(Query);
        }
    }

    private string? _connectedCatalogs;

    /// <summary>Removes a drive's catalog (Winhance's own file; nothing on the drive changes).</summary>
    [RelayCommand]
    private async Task ForgetCatalogAsync(CatalogedDriveRow? row)
    {
        if (row == null || _catalogs == null)
        {
            return;
        }

        try
        {
            await _catalogs.ForgetAsync(row.Catalog.Serial);
            StatusMessage = $"Forgot drive {row.Name}. It is catalogued again the next time it is plugged in.";
            await RunSearchAsync(Query);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not forget drive {row.Name}: {ex.Message}";
        }
    }

    /// <summary>Asks which exported catalog to import (path, or null when cancelled; replaced in tests).</summary>
    internal Func<string?> PickCatalogFile { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import a drive catalog",
            Filter = "Winhance-FS catalog (*.wfscatalog)|*.wfscatalog|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    /// <summary>
    /// Plan H8: imports a catalog exported from Drive Atlas (on this PC or another) so its files are found with the
    /// catalogued drives, marked "not connected". The exported file is only read.
    /// </summary>
    [RelayCommand]
    private async Task ImportCatalogAsync()
    {
        if (_catalogs is not { IsAvailable: true })
        {
            StatusMessage = "Catalogs cannot be imported: the search engine (nexus_core.dll) is missing or out of date.";
            return;
        }

        var file = PickCatalogFile();
        if (string.IsNullOrWhiteSpace(file))
        {
            return;
        }

        try
        {
            var catalog = await _catalogs.ImportAsync(file);
            var name = catalog.Label.Length > 0 ? catalog.Label : catalog.Serial;
            StatusMessage = $"Imported the catalog of {name}: {catalog.Files:N0} files from {catalog.Root}, searchable with the catalogued drives.";
            if (!string.IsNullOrWhiteSpace(Query))
            {
                await RunSearchAsync(Query);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            StatusMessage = $"Could not import {Path.GetFileName(file)}: {ex.Message}";
        }
    }

    private static string NotConnectedMessage(FastSearchRow row) =>
        $"{row.Entry.Path} is on drive {FastSearchRow.DriveName(row.Entry.Catalog!)}, which is not connected (last seen {FastSearchRow.Seen(row.Entry.Catalog!.LastSeenUtc)}). Plug it in to open it.";

    internal static string Plural(long n, string one, string many) => $"{n:N0} {(n == 1 ? one : many)}";

    internal static string Ago(DateTime utc)
    {
        var span = DateTime.UtcNow - utc;
        if (span.TotalMinutes < 1)
        {
            return "just now";
        }

        if (span.TotalHours < 1)
        {
            return $"{(int)span.TotalMinutes} min ago";
        }

        if (span.TotalDays < 1)
        {
            return $"{(int)span.TotalHours} h ago";
        }

        return utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    }

    private static IEnumerable<(string Root, string Label, bool IsFixed)> SafeDrives()
    {
        foreach (var d in DriveInfo.GetDrives())
        {
            (string, string, bool)? item = null;
            try
            {
                if (d.IsReady && d.DriveType is System.IO.DriveType.Fixed or System.IO.DriveType.Removable)
                {
                    // Ticked by default: fixed NTFS drives (read from the file table in seconds). Others are walked
                    // folder by folder, which can be slow for cloud or network-backed drives, so they are opt-in.
                    var ntfs = string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
                    item = (d.Name, $"{d.Name.TrimEnd('\\')} ({d.DriveFormat})", ntfs && d.DriveType == System.IO.DriveType.Fixed);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }

            if (item != null)
            {
                yield return item.Value;
            }
        }
    }
}

/// <summary>An entry of the sort list.</summary>
public sealed record SortChoice(string Label, NexusSort Sort);

/// <summary>A drive that can be ticked for indexing.</summary>
public partial class DriveChoice : ObservableObject
{
    [ObservableProperty]
    private bool _isSelected;

    public DriveChoice(string root, string label, bool selected)
    {
        Root = root;
        Label = label;
        _isSelected = selected;
    }

    public string Root { get; }

    public string Label { get; }

    public override string ToString() => Label;
}

/// <summary>One search result row.</summary>
public sealed class FastSearchRow : IListedFile
{
    public FastSearchRow(NexusFileEntry entry) => Entry = entry;

    public string ListedPath => Entry.Path;

    public string? OpenablePath => Entry.Missing || Entry.NotConnected ? null : Entry.Path;

    public NexusFileEntry Entry { get; }

    public string Name => Entry.Name;

    public string Folder => Entry.Folder;

    /// <summary>Gets "on drive Backup-2 (not connected), last seen 2026-12-01 14:05" for a file on a catalogued drive
    /// that is away (2.1, plan Z7), "on drive Backup-2" for one that is connected, or empty.</summary>
    public string DriveNote => Entry.Catalog is not { } source
        ? string.Empty
        : source.Connected
            ? string.Format(Text("FM_FastSearch_OnDriveNote", "on drive {0}"), DriveName(source))
            : string.Format(Text("FM_FastSearch_NotConnectedNote", "on drive {0} (not connected), last seen {1}"), DriveName(source), Seen(source.LastSeenUtc));

    public bool HasDriveNote => Entry.Catalog != null;

    internal static string DriveName(DriveCatalogSource source) => source.Label.Length > 0 ? source.Label : source.Serial;

    internal static string Seen(DateTime utc) => utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    /// <summary>A language-file text, or the English one when the language files are not loaded (tests).</summary>
    private static string Text(string key, string english)
    {
        var text = Winhance.WPF.Features.Common.Services.LocalizationManager.Instance[key];
        return string.IsNullOrEmpty(text) || text.StartsWith('[') || !text.Contains("{0}", StringComparison.Ordinal) ? english : text;
    }

    public string Icon => Entry.IsDirectory ? "Folder" : "FileOutline";

    /// <summary>Gets the colour of this file's kind, as in Drive Atlas (2.0); null for folders.</summary>
    public System.Windows.Media.Brush? KindBrush => FileKinds.BrushOf(Entry.Name, Entry.IsDirectory);

    public bool HasKindBrush => KindBrush != null;

    public string KindTitle => FileKinds.TitleOf(Entry.Name, Entry.IsDirectory);

    public string SizeText => Entry.IsDirectory ? string.Empty : DuplicateFinderViewModel.FormatBytes(Entry.Size);

    public string ModifiedText => Entry.Missing ? "deleted or moved" : Entry.Modified?.ToString("yyyy-MM-dd HH:mm") ?? string.Empty;

    /// <summary>The icon's opacity: faded for a deleted file or one on an unplugged drive (the text stays readable).</summary>
    public double Opacity => Entry.Missing ? 0.5 : Entry.NotConnected ? 0.7 : 1.0;

    /// <summary>Whether the row's text is set in italics (a deleted file, or one on an unplugged drive).</summary>
    public bool IsDimmed => Entry.Missing || Entry.NotConnected;
}

/// <summary>One catalogued drive in the Search tab's list (2.1, plan Z7).</summary>
public sealed class CatalogedDriveRow
{
    public CatalogedDriveRow(DriveCatalog catalog) => Catalog = catalog;

    public DriveCatalog Catalog { get; }

    public string Name => Catalog.Label.Length > 0 ? Catalog.Label : Catalog.Serial;

    public string FilesText => Catalog.Files.ToString("N0");

    public string SizeText => Catalog.TotalBytes > 0 ? DuplicateFinderViewModel.FormatBytes(Catalog.TotalBytes) : string.Empty;

    public string FileSystem => Catalog.FileSystem;

    public bool IsConnected => Catalog.IsConnected;

    public bool IsAway => !Catalog.IsConnected;

    public bool IsBuilding => Catalog.IsBuilding;

    public string? ConnectedAt => Catalog.ConnectedAt?.TrimEnd('\\');

    public string LastSeenText => FastSearchRow.Seen(Catalog.LastSeenUtc);

    public string Serial => Catalog.Serial;
}
