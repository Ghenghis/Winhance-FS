using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// File-name search backed by the Rust engine in nexus_core.dll (see <c>src/nexus_core/src/ffi/search_api.rs</c>).
/// The engine holds one index per process; this service is registered as a singleton.
/// </summary>
public sealed class NexusIndexerService : INexusIndexerService
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };
    private readonly ILogService? _log;
    private readonly SemaphoreSlim _buildLock = new(1, 1);
    private NexusIndexInfo? _current;
    private volatile bool _isBuilding;

    public NexusIndexerService(ILogService? logService)
        : this(logService, DefaultIndexPath())
    {
    }

    public NexusIndexerService(ILogService? logService, string indexFilePath)
    {
        _log = logService;
        IndexFilePath = indexFilePath;
        try
        {
            using var doc = JsonDocument.Parse(Call(Native.nexus_engine_version()));
            EngineVersion = doc.RootElement.GetProperty("version").GetString();
            IsAvailable = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            // Plan E10: an engine built for another processor names both (read from the DLL's header).
            UnavailableReason = NexusEngineCheck.Describe(ex);
            _log?.Log(LogLevel.Warning, $"nexus_core unavailable: {UnavailableReason} ({ex.Message})");
        }
    }

    public event EventHandler? IndexChanged;

    public bool IsAvailable { get; }

    public string? UnavailableReason { get; }

    public string? EngineVersion { get; }

    public bool HasIndex => _current != null;

    public bool IsBuilding => _isBuilding;

    public NexusIndexInfo? Current => _current;

    /// <summary>
    /// Gets or sets a value indicating whether live updates start by themselves after every load and build. The
    /// app turns this on; the MCP server leaves it off (one writer per index file).
    /// </summary>
    public bool StartLiveUpdatesAutomatically { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this process repairs the saved index (2.0, plan B8): removes
    /// half-written files left by saves that never finished, and when the file is damaged, moves it aside and
    /// builds the same folders again in the background. The app turns this on; the MCP server only reads.
    /// </summary>
    public bool RepairDamagedIndex { get; set; }

    /// <summary>Gets or sets where the repair build is shown and paused (plan C11); null shows nothing.</summary>
    public IBackgroundWork? Work { get; set; }

    /// <inheritdoc />
    public string? RepairNote { get; private set; }

    /// <summary>Gets the background rebuild started by a repair, if any (tests wait on it).</summary>
    internal Task? RepairBuild { get; private set; }

    private readonly object _loadGate = new();
    private Task<NexusIndexInfo?>? _loading;

    /// <inheritdoc />
    public event EventHandler? LiveStatusChanged;

    /// <inheritdoc />
    public async Task<NexusLiveStatus> StartLiveUpdatesAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || _current == null)
        {
            return NexusLiveStatus.Off;
        }

        var request = JsonSerializer.Serialize(new { saveTo = IndexFilePath, intervalMs = 2000, saveEverySeconds = 60 });
        var reply = await Task.Run(() => Call(Native.nexus_index_live_start(request)), cancellationToken).ConfigureAwait(false);
        var status = ParseLive(reply);
        var live = status.Roots.Where(r => r.Live).Select(r => r.Path).ToList();
        _log?.Log(LogLevel.Info, live.Count > 0
            ? $"Live search index updates on for {string.Join(", ", live)}"
            : $"Live search index updates off: {status.Roots.FirstOrDefault()?.Reason ?? status.Error ?? "nothing to watch"}");
        WatchIndexFile();
        _lastLiveSignature = Signature(status);
        _liveWatch ??= new Timer(_ => CheckLiveState(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
        LiveStatusChanged?.Invoke(this, EventArgs.Empty);
        return status;
    }

    private Timer? _liveWatch;
    private string _lastLiveSignature = string.Empty;

    /// <summary>What subscribers see of the status: which roots are live, and the last problem.</summary>
    private static string Signature(NexusLiveStatus s) =>
        $"{s.Running}|{string.Join(";", s.Roots.Select(r => $"{r.Path}={r.Live}"))}|{s.Error}";

    /// <summary>Raises <see cref="LiveStatusChanged"/> when a drive stops (or starts) being kept up to date.</summary>
    private void CheckLiveState()
    {
        try
        {
            var status = GetLiveStatus();
            RebuildIfFallenBehind(status);
            var signature = Signature(status);
            if (signature != _lastLiveSignature)
            {
                _lastLiveSignature = signature;
                LiveStatusChanged?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            _liveWatch?.Dispose();
        }
    }

    private DateTime _lastCatchUp = DateTime.MinValue;

    /// <summary>Gets the background rebuild started because live updates fell behind, if any (tests wait on it).</summary>
    internal Task? CatchUpBuild { get; private set; }

    /// <summary>The shortest time between two rebuilds started because live updates fell behind.</summary>
    internal static TimeSpan CatchUpGap { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// The folders to build again because a drive's change journal moved on (Windows discarded the changes since
    /// the index was last read, for example after the app was closed for a long time): all of the index's roots,
    /// so the new index covers the same folders. Empty when no drive needs it.
    /// </summary>
    internal static IReadOnlyList<string> RootsToCatchUp(NexusLiveStatus status, NexusIndexInfo? current) =>
        current != null && status.Running && status.Roots.Any(r => r.NeedsRebuild)
            ? current.Roots.Select(r => r.Path).Where(p => p.Length > 0).ToList()
            : Array.Empty<string>();

    /// <summary>
    /// When live updates fell behind, builds the index again quietly in the background (shown in the status strip)
    /// instead of waiting for Build Index (2.0). Only the app does this, at most once per <see cref="CatchUpGap"/>.
    /// </summary>
    private void RebuildIfFallenBehind(NexusLiveStatus status)
    {
        if (!RepairDamagedIndex || _isBuilding || CatchUpBuild is { IsCompleted: false }
            || DateTime.UtcNow - _lastCatchUp < CatchUpGap)
        {
            return;
        }

        var roots = RootsToCatchUp(status, _current);
        if (roots.Count == 0)
        {
            return;
        }

        _lastCatchUp = DateTime.UtcNow;
        var why = status.Roots.First(r => r.NeedsRebuild);
        _log?.Log(LogLevel.Info, $"Live search index updates fell behind on {why.Path} ({why.Reason}); building {string.Join(", ", roots)} again in the background.");
        CatchUpBuild = Task.Run(async () =>
        {
            try
            {
                if (Work != null)
                {
                    // Not before the window shows (up to 2 minutes); the MCP server has no Work.
                    await Task.WhenAny(Work.AppShown, Task.Delay(TimeSpan.FromMinutes(2))).ConfigureAwait(false);
                }
                var info = await RebuildAsync(roots, "Updating the search index (changes were missed while it was not watching)").ConfigureAwait(false);
                _log?.Log(LogLevel.Info, $"Search index caught up: {info.Entries:N0} items; live updates are on again.");
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or ArgumentException)
            {
                _log?.Log(LogLevel.Warning, $"Search index could not be built again after live updates fell behind: {ex.Message}");
            }
        });
    }

    /// <inheritdoc />
    public void StopLiveUpdates()
    {
        if (!IsAvailable)
        {
            return;
        }

        _liveWatch?.Dispose();
        _liveWatch = null;
        var last = ParseLive(Call(Native.nexus_index_live_stop()));
        if (last.Error != null)
        {
            _log?.Log(LogLevel.Warning, $"Live search index updates stopped: {last.Error}");
        }

        LastStoppedStatus = last;
        LiveStatusChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Gets the status live updates reported when they last stopped (including a failed final save).</summary>
    public NexusLiveStatus? LastStoppedStatus { get; private set; }

    /// <inheritdoc />
    public NexusLiveStatus GetLiveStatus() => IsAvailable ? ParseLive(Call(Native.nexus_index_live_status())) : NexusLiveStatus.Off;

    private static NexusLiveStatus ParseLive(string reply)
    {
        try
        {
            using var doc = JsonDocument.Parse(reply);
            var root = doc.RootElement;
            if (!Ok(doc, out var error))
            {
                return NexusLiveStatus.Off with { Error = error };
            }

            DateTime? Time(string name) =>
                root.TryGetProperty(name, out var t) && t.GetInt64() > 0 ? DateTimeOffset.FromUnixTimeSeconds(t.GetInt64()).UtcDateTime : null;
            var roots = root.TryGetProperty("roots", out var r)
                ? r.EnumerateArray().Select(x => new NexusLiveRoot(
                    x.GetProperty("path").GetString() ?? string.Empty,
                    x.GetProperty("live").GetBoolean(),
                    x.TryGetProperty("reason", out var why) ? why.GetString() : null,
                    x.TryGetProperty("rebuild", out var rb) && rb.ValueKind == JsonValueKind.True)).ToList()
                : new List<NexusLiveRoot>();
            return new NexusLiveStatus(
                root.TryGetProperty("running", out var run) && run.GetBoolean(),
                roots,
                root.TryGetProperty("changes", out var c) ? c.GetInt64() : 0,
                Time("lastChange"),
                Time("saved"),
                root.TryGetProperty("error", out var e) ? e.GetString() : null);
        }
        catch (JsonException ex)
        {
            return NexusLiveStatus.Off with { Error = ex.Message };
        }
    }

    private FileSystemWatcher? _fileWatcher;
    private CancellationTokenSource? _reloadSoon;

    /// <summary>
    /// Reloads the index when another program (the MCP server) saves a newly built one. Saves made by live updates
    /// keep the build time, so they never cause a reload here.
    /// </summary>
    private void WatchIndexFile()
    {
        if (_fileWatcher != null || Path.GetDirectoryName(IndexFilePath) is not { } folder || !Directory.Exists(folder))
        {
            return;
        }

        try
        {
            _fileWatcher = new FileSystemWatcher(folder, Path.GetFileName(IndexFilePath))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            FileSystemEventHandler changed = (_, _) => ReloadSoon();
            _fileWatcher.Changed += changed;
            _fileWatcher.Created += changed;
            _fileWatcher.Renamed += (_, _) => ReloadSoon();
            _fileWatcher.EnableRaisingEvents = true;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
        {
            _log?.Log(LogLevel.Warning, $"The search index file cannot be watched: {ex.Message}");
            _fileWatcher?.Dispose();
            _fileWatcher = null; // tried again the next time live updates start
        }
    }

    private void ReloadSoon()
    {
        _reloadSoon?.Cancel();
        var cts = _reloadSoon = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1500, cts.Token).ConfigureAwait(false);
                if (!IsOtherBuildSaved())
                {
                    return; // our own build or checkpoint
                }

                // Not while this app builds: the build publishes and saves its own index.
                await _buildLock.WaitAsync(cts.Token).ConfigureAwait(false);
                try
                {
                    if (IsOtherBuildSaved())
                    {
                        _log?.Log(LogLevel.Info, "A newer search index was saved by another program; loading it.");
                        await LoadSavedIndexAsync(cts.Token).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _buildLock.Release();
                }
            }
            catch (OperationCanceledException)
            {
            }
        });
    }

    private string? _buildId;

    /// <summary>The index file holds a different build than the one loaded here (another program saved it).</summary>
    internal bool IsOtherBuildSaved() =>
        _current != null && ReadBuildId(IndexFilePath) is { } saved && !string.Equals(saved, _buildId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The build identity in an index file's header (format 2: a unique id per build, kept by live checkpoints;
    /// format 1: its build time), as the engine reports it; null when the file cannot be read.
    /// </summary>
    internal static string? ReadBuildId(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var header = new byte[32];
            var read = stream.Read(header, 0, 32);
            if (read < 16)
            {
                return null;
            }

            var magic = System.Text.Encoding.ASCII.GetString(header, 0, 8);
            return magic switch
            {
                "WFSIDX02" or "WFSIDX03" when read == 32 => BitConverter.ToUInt64(header, 24).ToString("x16"), // 03: compact format (plan H6)
                "WFSIDX01" => ((ulong)BitConverter.ToInt64(header, 8)).ToString("x16"),
                _ => null,
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string IndexFilePath { get; }

    /// <summary>
    /// <c>%LOCALAPPDATA%\Winhance-FS\search-index.bin</c>, shared by the app and the MCP server. The
    /// <c>WINHANCE_FS_INDEX</c> environment variable overrides it.
    /// </summary>
    public static string DefaultIndexPath() =>
        Environment.GetEnvironmentVariable("WINHANCE_FS_INDEX") is { Length: > 0 } custom
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom))
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance-FS", "search-index.bin");

    public Task<NexusIndexInfo?> LoadSavedIndexAsync(CancellationToken cancellationToken = default)
    {
        // One load at a time: callers that ask while a load runs (the start-up check, the Search tab) share it.
        lock (_loadGate)
        {
            if (_loading is { IsCompleted: false } running)
            {
                return running.WaitAsync(cancellationToken);
            }

            return _loading = LoadOnceAsync(cancellationToken);
        }
    }

    private async Task<NexusIndexInfo?> LoadOnceAsync(CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            return null;
        }

        if (RepairDamagedIndex)
        {
            CleanHalfWrittenFiles();
        }

        if (!File.Exists(IndexFilePath))
        {
            return null;
        }

        var reply = await Task.Run(() => Call(Native.nexus_index_load(IndexFilePath)), cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            var damaged = doc.RootElement.TryGetProperty("damaged", out var d) && d.ValueKind == JsonValueKind.True;
            _log?.Log(LogLevel.Warning, $"Saved search index not loaded: {error}");
            if (damaged && RepairDamagedIndex)
            {
                Repair(error);
            }

            return null;
        }

        SetCurrent(ParseInfo(doc.RootElement), BuildIdOf(doc.RootElement));
        return _current;
    }

    /// <summary>Removes half-written index files left by saves that never finished (a crash, a forced close).</summary>
    private void CleanHalfWrittenFiles()
    {
        try
        {
            using var doc = JsonDocument.Parse(Call(Native.nexus_index_clean_temps(IndexFilePath)));
            var removed = doc.RootElement.TryGetProperty("tempsRemoved", out var n) ? n.GetInt32() : 0;
            if (removed > 0)
            {
                var bytes = doc.RootElement.GetProperty("tempBytesRemoved").GetInt64();
                _log?.Log(LogLevel.Info, $"Search index self-check: removed {removed} half-written file(s), {bytes:N0} bytes, left by a save that never finished.");
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            _log?.Log(LogLevel.Warning, $"Search index self-check could not clean up: {ex.Message}");
        }
    }

    /// <summary>Moves the damaged index aside and builds the same folders again, quietly in the background.</summary>
    private void Repair(string error)
    {
        using var doc = JsonDocument.Parse(Call(Native.nexus_index_set_aside(IndexFilePath)));
        if (!Ok(doc, out var asideError))
        {
            RepairNote = $"The saved search index is damaged ({error}) and could not be moved aside: {asideError}";
            _log?.Log(LogLevel.Warning, RepairNote);
            return;
        }

        var roots = doc.RootElement.TryGetProperty("roots", out var r)
            ? r.EnumerateArray().Select(x => x.GetString()).OfType<string>().Where(x => x.Length > 0).ToList()
            : new List<string>();
        var movedTo = doc.RootElement.TryGetProperty("movedTo", out var m) ? m.GetString() : null;
        if (roots.Count == 0)
        {
            RepairNote = "The saved search index was damaged and has been set aside. Choose drives and build the index again.";
            _log?.Log(LogLevel.Warning, $"Search index self-check: {error}; moved to {movedTo}; its folders could not be read.");
            return;
        }

        RepairNote = $"The saved search index was damaged; it is being built again in the background ({string.Join(", ", roots)}).";
        _log?.Log(LogLevel.Warning, $"Search index self-check: {error}; moved to {movedTo}; building {string.Join(", ", roots)} again.");
        RepairBuild = Task.Run(async () =>
        {
            try
            {
                var info = await RebuildAsync(roots, "Rebuilding the search index (the saved one was damaged)").ConfigureAwait(false);
                RepairNote = null;
                _log?.Log(LogLevel.Info, $"Search index self-check: rebuilt {info.Entries:N0} items after the damaged file.");
                IndexChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or ArgumentException)
            {
                RepairNote = $"The saved search index was damaged and could not be built again: {ex.Message}";
                _log?.Log(LogLevel.Warning, RepairNote);
            }
        });
    }

    /// <summary>The repair build, shown in the status strip. Pause stops it; it starts over after Resume (the
    /// damaged file was set aside, so nothing else would build it).</summary>
    private async Task<NexusIndexInfo> RebuildAsync(IReadOnlyList<string> roots, string title)
    {
        while (true)
        {
            using var job = Work?.Begin(title);
            var progress = job == null ? null : new InlineProgress(n => job.Report(null, $"{n:N0} items so far"));
            try
            {
                return await BuildIndexAsync(roots, progress, job?.Paused ?? CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (job?.Paused.IsCancellationRequested == true)
            {
                job?.Dispose();
                await Work!.WaitWhilePausedAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Reports on the calling thread.</summary>
    private sealed class InlineProgress(Action<long> report) : IProgress<long>
    {
        public void Report(long value) => report(value);
    }

    public async Task<NexusIndexInfo> BuildIndexAsync(IReadOnlyList<string> roots, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (roots == null || roots.Count == 0)
        {
            throw new ArgumentException("Choose at least one drive or folder to index.", nameof(roots));
        }

        await _buildLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        _isBuilding = true;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var request = JsonSerializer.Serialize(new { roots, save_to = IndexFilePath });
            var build = Task.Run(() => Call(Native.nexus_index_build(request)), CancellationToken.None);
            using (cancellationToken.Register(Native.nexus_index_cancel))
            {
                while (!build.IsCompleted)
                {
                    await Task.WhenAny(build, Task.Delay(200, CancellationToken.None)).ConfigureAwait(false);
                    progress?.Report((long)Native.nexus_index_progress());

                    // A cancel that arrives before the engine has registered the build is lost; repeat it.
                    if (cancellationToken.IsCancellationRequested)
                    {
                        Native.nexus_index_cancel();
                    }
                }
            }

            using var doc = JsonDocument.Parse(await build.ConfigureAwait(false));
            var root = doc.RootElement;
            if (root.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True)
            {
                throw new OperationCanceledException(cancellationToken);
            }

            if (!Ok(doc, out var error))
            {
                throw new InvalidOperationException(error);
            }

            string? saveError = null;
            if (root.TryGetProperty("saveError", out var saveErrorElement))
            {
                saveError = saveErrorElement.GetString() ?? "unknown error";
                _log?.Log(LogLevel.Warning, $"Search index built but not saved: {saveError}");
            }

            var info = ParseInfo(root) with { SaveError = saveError };
            SetCurrent(info, BuildIdOf(root)); // its own saves and checkpoints never cause a reload
            _log?.Log(LogLevel.Info, $"Search index: {info.Entries:N0} items in {info.BuildMilliseconds} ms ({string.Join(", ", info.Roots.Select(r => $"{r.Path} {r.Method}"))})");
            return info;
        }
        finally
        {
            _isBuilding = false;
            _buildLock.Release();
        }
    }

    public async Task<NexusSearchResult> SearchAsync(string query, int limit = 200, CancellationToken cancellationToken = default, NexusSort sort = NexusSort.Relevance)
    {
        query ??= string.Empty;
        if (!IsAvailable || _current == null || (string.IsNullOrWhiteSpace(query) && sort == NexusSort.Relevance))
        {
            return new NexusSearchResult(0, 0, Array.Empty<NexusFileEntry>());
        }

        var request = JsonSerializer.Serialize(new { query, limit, sort = sort.ToString().ToLowerInvariant() });
        var reply = await Task.Run(() => Call(Native.nexus_index_search(request)), cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var root = doc.RootElement;
        var results = root.GetProperty("results").EnumerateArray().Select(r => new NexusFileEntry
        {
            Path = r.GetProperty("path").GetString() ?? string.Empty,
            Name = r.GetProperty("name").GetString() ?? string.Empty,
            Folder = r.GetProperty("folder").GetString() ?? string.Empty,
            IsDirectory = r.GetProperty("isDir").GetBoolean(),
            Size = r.GetProperty("size").GetInt64(),
            Modified = r.TryGetProperty("modified", out var m) ? DateTimeOffset.FromUnixTimeSeconds(m.GetInt64()).LocalDateTime : null,
            Missing = r.GetProperty("missing").GetBoolean(),
            Rank = r.TryGetProperty("rank", out var rank) && rank.TryGetUInt64(out var key) ? key : null,
        }).ToList();
        return new NexusSearchResult(root.GetProperty("total").GetInt64(), root.GetProperty("ms").GetInt64(), results);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> MatchAsync(string query, IReadOnlyList<NexusMatchItem> items, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(items);
        EnsureAvailable();
        if (string.IsNullOrWhiteSpace(query) || items.Count == 0)
        {
            return Array.Empty<int>();
        }

        var request = JsonSerializer.Serialize(new
        {
            query,
            items = items.Select(i => new
            {
                path = i.Path,
                isDir = i.IsFolder,
                size = Math.Max(0, i.Size),
                modified = i.Modified is { } m ? new DateTimeOffset(m.ToUniversalTime()).ToUnixTimeSeconds() : (long?)null,
            }),
        });
        var reply = await Task.Run(() => Call(Native.nexus_query_match(request)), cancellationToken).ConfigureAwait(false);
        return ParseMatches(reply);
    }

    internal static IReadOnlyList<int> ParseMatches(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        return doc.RootElement.GetProperty("matches").EnumerateArray().Select(m => m.GetInt32()).ToList();
    }

    public async Task<NexusFolderReport> GetFolderSizesAsync(string? folder, bool largest = false, int limit = 100, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        var request = JsonSerializer.Serialize(new { path = folder, mode = largest ? "largest" : "children", limit });
        var reply = await Task.Run(() => Call(Native.nexus_index_folders(request)), cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var root = doc.RootElement;
        var results = root.GetProperty("results").EnumerateArray().Select(r => new NexusFolderSize(
            r.GetProperty("path").GetString() ?? string.Empty,
            r.GetProperty("name").GetString() ?? string.Empty,
            r.GetProperty("isDir").GetBoolean(),
            r.GetProperty("size").GetInt64(),
            r.GetProperty("files").GetInt64())).ToList();
        return new NexusFolderReport(
            root.TryGetProperty("folder", out var f) ? f.GetString() : null,
            root.GetProperty("size").GetInt64(),
            root.GetProperty("files").GetInt64(),
            root.GetProperty("complete").GetBoolean(),
            root.GetProperty("ms").GetInt64(),
            results);
    }

    /// <inheritdoc />
    public async Task<NexusKindReport> GetKindsAsync(string? folder = null, int maxTypes = 200, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        var request = JsonSerializer.Serialize(new { path = folder, maxTypes });
        var reply = await Task.Run(() => Call(Native.nexus_index_kinds(request)), cancellationToken).ConfigureAwait(false);
        return ParseKinds(reply);
    }

    /// <inheritdoc />
    public async Task<NexusKindReport> GetChildKindsAsync(string? folder, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        var request = JsonSerializer.Serialize(new { path = folder, maxTypes = 1, children = true });
        var reply = await Task.Run(() => Call(Native.nexus_index_kinds(request)), cancellationToken).ConfigureAwait(false);
        return ParseKinds(reply);
    }

    /// <inheritdoc />
    public async Task<NexusProblemReport> GetProblemsAsync(string? folder, NexusProblemOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        var request = JsonSerializer.Serialize(new
        {
            path = folder,
            now = new DateTimeOffset(DateTime.SpecifyKind(options.NowUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
            limit = options.Limit,
            longPath = options.LongPath,
            crowded = options.Crowded,
        });
        var reply = await Task.Run(() => Call(Native.nexus_index_problems(request)), cancellationToken).ConfigureAwait(false);
        return ParseProblems(reply);
    }

    /// <summary>Reads a <c>nexus_index_problems</c> reply; throws <see cref="InvalidOperationException"/> with the engine's error.</summary>
    internal static NexusProblemReport ParseProblems(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        static long Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
        static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

        var root = doc.RootElement;
        var lists = Items(root, "lists").Select(l => new NexusProblemList(
            Text(l, "kind"),
            Num(l, "total"),
            Items(l, "items").Select(i => new NexusProblemItem(
                Text(i, "path"),
                Num(i, "size"),
                Num(i, "count"),
                Num(i, "mtime") is var m and > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(m).UtcDateTime : null,
                Items(i, "names").Select(n => n.GetString() ?? string.Empty).ToList())).ToList())).ToList();
        return new NexusProblemReport(
            root.TryGetProperty("folder", out var f) && f.ValueKind == JsonValueKind.String ? f.GetString() : null,
            lists,
            !root.TryGetProperty("complete", out var c) || c.ValueKind != JsonValueKind.False,
            Num(root, "ms"));
    }

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string> GetKindTable()
    {
        if (!IsAvailable)
        {
            return new Dictionary<string, string>();
        }

        try
        {
            return ParseKindTable(Call(Native.nexus_kind_table()));
        }
        catch (Exception ex) when (ex is InvalidOperationException or EntryPointNotFoundException or JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <inheritdoc />
    public async Task<NexusYearReport> GetYearsAsync(string? folder, string kinds, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        var request = JsonSerializer.Serialize(new { path = string.IsNullOrWhiteSpace(folder) ? null : folder, kinds = kinds ?? string.Empty });
        var reply = await Task.Run(() => Call(Native.nexus_index_years(request)), cancellationToken).ConfigureAwait(false);
        return ParseYears(reply);
    }

    /// <summary>Reads a <c>nexus_index_years</c> reply; throws <see cref="InvalidOperationException"/> with the engine's error.</summary>
    internal static NexusYearReport ParseYears(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var root = doc.RootElement;
        static long Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        var years = root.TryGetProperty("years", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(y => new NexusYearTotal(
                (int)Num(y, "year"),
                Num(y, "files"),
                Num(y, "size"),
                Num(y, "largest"),
                y.TryGetProperty("largestPath", out var p) ? p.GetString() ?? string.Empty : string.Empty)).ToList()
            : new List<NexusYearTotal>();
        var kinds = root.TryGetProperty("kinds", out var k) && k.ValueKind == JsonValueKind.Array
            ? k.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList()
            : new List<string>();
        return new NexusYearReport(
            root.TryGetProperty("folder", out var f) ? f.GetString() : null,
            kinds,
            Num(root, "files"),
            Num(root, "size"),
            Num(root, "undated"),
            years,
            Num(root, "ms"));
    }

    /// <inheritdoc />
    public async Task<NexusCatalogExport> ExportCatalogAsync(string folder, string file, string? label = null, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        if (string.IsNullOrWhiteSpace(folder) || string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("Choose an indexed drive or folder and a file to export to.");
        }

        var request = JsonSerializer.Serialize(new { path = folder, file, label = string.IsNullOrWhiteSpace(label) ? null : label });
        var reply = await Task.Run(() => Call(Native.nexus_index_export_catalog(request)), cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var root = doc.RootElement;
        var catalog = DriveCatalogStore.Parse(root.GetProperty("catalog"));
        _log?.Log(LogLevel.Info, $"Catalog of {catalog.Root} exported: {catalog.Files:N0} files, {root.GetProperty("bytes").GetInt64():N0} bytes");
        return new NexusCatalogExport(
            catalog,
            root.GetProperty("file").GetString() ?? file,
            root.GetProperty("bytes").GetInt64(),
            root.GetProperty("entries").GetInt64(),
            root.GetProperty("ms").GetInt64());
    }

    /// <inheritdoc />
    public async Task<NexusCsvExport> ExportCsvAsync(string? folder, string file, bool gzip, IProgress<long>? progress = null, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        if (string.IsNullOrWhiteSpace(file))
        {
            throw new ArgumentException("Choose a file to export to.", nameof(file));
        }

        cancellationToken.ThrowIfCancellationRequested();
        var request = JsonSerializer.Serialize(new { path = string.IsNullOrWhiteSpace(folder) ? null : folder, file, gzip, begun = true });
        Native.nexus_export_begin();
        var export = Task.Run(() => Call(Native.nexus_index_export_csv(request)), CancellationToken.None);
        using (cancellationToken.Register(Native.nexus_export_cancel))
        {
            while (!export.IsCompleted)
            {
                await Task.WhenAny(export, Task.Delay(200, CancellationToken.None)).ConfigureAwait(false);
                progress?.Report((long)Native.nexus_export_progress());
            }
        }

        using var doc = JsonDocument.Parse(await export.ConfigureAwait(false));
        var root = doc.RootElement;
        if (root.TryGetProperty("cancelled", out var c) && c.ValueKind == JsonValueKind.True)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        return new NexusCsvExport(
            root.GetProperty("file").GetString() ?? file,
            root.GetProperty("rows").GetInt64(),
            root.GetProperty("bytes").GetInt64(),
            root.GetProperty("ms").GetInt64());
    }

    /// <summary>Reads a <c>nexus_kind_table</c> reply.</summary>
    internal static IReadOnlyDictionary<string, string> ParseKindTable(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        var table = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (Ok(doc, out _) && doc.RootElement.TryGetProperty("extensions", out var exts) && exts.ValueKind == JsonValueKind.Object)
        {
            foreach (var e in exts.EnumerateObject())
            {
                if (e.Value.ValueKind == JsonValueKind.String)
                {
                    table[e.Name] = e.Value.GetString() ?? "other";
                }
            }
        }

        return table;
    }

    /// <summary>Reads a <c>nexus_index_kinds</c> reply; throws <see cref="InvalidOperationException"/> with the engine's error.</summary>
    internal static NexusKindReport ParseKinds(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        static long Num(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;
        static string Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
        static DateTime? Time(long unix) => unix is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime : null;
        static IEnumerable<JsonElement> Items(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

        var root = doc.RootElement;
        var scopes = Items(root, "scopes").Select(s => new NexusKindScope(
            Text(s, "path"),
            Num(s, "size"),
            Num(s, "files"),
            Items(s, "kinds").Select(k => new NexusKindTotal(Text(k, "kind"), Num(k, "size"), Num(k, "files"))).ToList(),
            Items(s, "types").Select(t => new NexusTypeTotal(Text(t, "ext"), Text(t, "kind"), Num(t, "size"), Num(t, "files"), Num(t, "largest"), Text(t, "largestPath"), Time(Num(t, "newest")))).ToList(),
            Num(s, "typeCount"))
        {
            Facts = s.TryGetProperty("facts", out var f) && f.ValueKind == JsonValueKind.Object
                ? new NexusScopeFacts(Items(f, "ages").Select(a => a.TryGetInt64(out var n) ? n : 0).ToList(), Num(f, "copies"), Num(f, "cleanable"))
                : null,
        }).ToList();
        return new NexusKindReport(scopes, !root.TryGetProperty("complete", out var c) || c.ValueKind != JsonValueKind.False, Num(root, "ms"));
    }

    /// <inheritdoc />
    public async Task<NexusSizeGroupReport> GetSizeGroupsAsync(IReadOnlyList<string>? folders, long minSize, int limit = 500, int maxPaths = 200, CancellationToken cancellationToken = default)
    {
        EnsureAvailable();
        if (_current == null)
        {
            throw new InvalidOperationException("No search index yet. Build one first.");
        }

        var request = JsonSerializer.Serialize(new { paths = folders ?? Array.Empty<string>(), minSize = Math.Max(0, minSize), limit, maxPaths });
        var reply = await Task.Run(() => Call(Native.nexus_index_size_groups(request)), cancellationToken).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var root = doc.RootElement;
        var groups = root.GetProperty("groups").EnumerateArray().Select(g => new NexusSizeGroup(
            g.GetProperty("size").GetInt64(),
            g.GetProperty("count").GetInt64(),
            g.GetProperty("paths").EnumerateArray().Select(p => p.GetString() ?? string.Empty).ToList())).ToList();
        return new NexusSizeGroupReport(
            root.TryGetProperty("folder", out var f) ? f.GetString() : null,
            groups,
            root.GetProperty("totalGroups").GetInt64(),
            root.GetProperty("totalFiles").GetInt64(),
            root.GetProperty("complete").GetBoolean(),
            root.GetProperty("ms").GetInt64(),
            root.TryGetProperty("missing", out var m) ? m.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToList() : new List<string>());
    }

    /// <inheritdoc />
    public async Task<NexusActivityReport> GetActivityAsync(NexusActivityQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (!IsAvailable)
        {
            return NexusActivityReport.Empty;
        }

        var request = JsonSerializer.Serialize(new
        {
            since = query.Since is { } since ? new DateTimeOffset(since.ToUniversalTime()).ToUnixTimeSeconds() : 0,
            kinds = (query.Kinds ?? Array.Empty<NexusActivityKind>()).Select(k => JsonNamingPolicy.CamelCase.ConvertName(k.ToString())).ToArray(),
            text = query.Text ?? string.Empty,
            under = query.Under ?? string.Empty,
            myFilesOnly = query.MyFilesOnly,
            includeFolders = query.IncludeFolders,
            limit = Math.Clamp(query.Limit, 1, 10_000),
            indexFile = IndexFilePath,
        });
        // Cancelling before the read starts skips it; cancelling during the read releases the caller while the worker
        // finishes and frees the native reply.
        var reply = await Task.Run(() => Call(Native.nexus_activity(request)), cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        return ParseActivity(reply);
    }

    internal static NexusActivityReport ParseActivity(string reply)
    {
        using var doc = JsonDocument.Parse(reply);
        if (!Ok(doc, out var error))
        {
            throw new InvalidOperationException(error);
        }

        var root = doc.RootElement;
        var events = root.GetProperty("events").EnumerateArray().Select(e => new NexusActivity(
            DateTimeOffset.FromUnixTimeSeconds(e.GetProperty("time").GetInt64()).LocalDateTime,
            Enum.TryParse<NexusActivityKind>(e.GetProperty("kind").GetString(), true, out var kind) ? kind : NexusActivityKind.Modified,
            e.GetProperty("path").GetString() ?? string.Empty,
            e.TryGetProperty("oldPath", out var old) ? old.GetString() : null,
            e.GetProperty("isDir").GetBoolean(),
            e.GetProperty("size").GetInt64())).ToList();
        var oldest = root.GetProperty("oldest").GetInt64();
        return new NexusActivityReport(
            events,
            root.GetProperty("total").GetInt32(),
            oldest > 0 ? DateTimeOffset.FromUnixTimeSeconds(oldest).LocalDateTime : null,
            root.TryGetProperty("live", out var live) && live.GetBoolean());
    }

    private void EnsureAvailable()
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException(UnavailableReason);
        }
    }

    private void SetCurrent(NexusIndexInfo info, string? buildId = null)
    {
        _current = info;
        _buildId = buildId;
        IndexChanged?.Invoke(this, EventArgs.Empty);
        if (StartLiveUpdatesAutomatically)
        {
            _ = StartLiveUpdatesAsync(); // the running updater picks up the new index by itself
        }
    }

    private static bool Ok(JsonDocument doc, out string error)
    {
        var root = doc.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        {
            error = string.Empty;
            return true;
        }

        error = root.TryGetProperty("error", out var e) ? e.GetString() ?? "Unknown error" : "Unknown error";
        return false;
    }

    private static string? BuildIdOf(JsonElement root) =>
        root.TryGetProperty("buildId", out var id) ? id.GetString() : null;

    private static NexusIndexInfo ParseInfo(JsonElement root)
    {
        var roots = root.GetProperty("roots").EnumerateArray().Select(r => new NexusRootInfo(
            r.GetProperty("path").GetString() ?? string.Empty,
            r.GetProperty("method").GetString() ?? "scan",
            r.GetProperty("entries").GetInt64(),
            r.TryGetProperty("error", out var e) ? e.GetString() : null)).ToList();
        return new NexusIndexInfo(
            root.GetProperty("entries").GetInt64(),
            root.GetProperty("files").GetInt64(),
            root.GetProperty("folders").GetInt64(),
            DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("built").GetInt64()).UtcDateTime,
            root.GetProperty("ms").GetInt64(),
            roots);
    }

    /// <summary>Copies a string returned by the engine and releases it.</summary>
    private static string Call(IntPtr reply)
    {
        if (reply == IntPtr.Zero)
        {
            return "{\"ok\":false,\"error\":\"No reply from the search engine\"}";
        }

        try
        {
            return Marshal.PtrToStringUTF8(reply) ?? string.Empty;
        }
        finally
        {
            Native.nexus_free_string(reply);
        }
    }

    private static class Native
    {
        private const string Dll = "nexus_core";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_engine_version();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_build([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_index_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong nexus_index_progress();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_load([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_set_aside([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_clean_temps([MarshalAs(UnmanagedType.LPUTF8Str)] string path);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_search([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_folders([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_kinds([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_problems([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_kind_table();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_years([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_export_catalog([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_export_csv([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_export_begin();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_export_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong nexus_export_progress();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_size_groups([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_live_start([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_live_stop();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_index_live_status();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_activity([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_query_match([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_free_string(IntPtr text);
    }
}
