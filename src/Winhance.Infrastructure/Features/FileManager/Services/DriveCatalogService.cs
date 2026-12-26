using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="DriveCatalogService"/>; tests use short ones.</summary>
/// <param name="StartDelay">After the window is shown, before the first look at the drives.</param>
/// <param name="Poll">How often the drive list is looked at (a cheap check; drives are read only when it changes).</param>
/// <param name="RebuildAfter">A drive plugged in again is catalogued again when its catalog is at least this old.</param>
/// <param name="RefreshWhileConnected">A drive that stays plugged in is catalogued again this often.</param>
/// <param name="TouchEvery">How often "last seen" is saved for drives that stay plugged in.</param>
public sealed record DriveCatalogTimings(TimeSpan StartDelay, TimeSpan Poll, TimeSpan RebuildAfter, TimeSpan RefreshWhileConnected, TimeSpan TouchEvery)
{
    public static DriveCatalogTimings Default { get; } = new(
        TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(10), TimeSpan.FromHours(6), TimeSpan.FromMinutes(30));
}

/// <summary>
/// Catalogues USB disks, SD cards and external drives by themselves when they are plugged in (plan Z7, H5), so their
/// files stay searchable after they are unplugged. Looks at the drive list every <see cref="DriveCatalogTimings.Poll"/>
/// (letters only; a drive is read only when the list changes), builds or refreshes a drive's catalog in the
/// background at low priority, and cancels it cleanly when the drive is pulled out. Skips the system drive and drives
/// that are in the main index. Silent: no window, no question; the job shows in the status strip and Pause there holds
/// it. <c>WINHANCE_FS_DRIVE_CATALOG=0</c> turns the automatic part off (searching existing catalogs still works).
/// </summary>
public sealed class DriveCatalogService : IDriveCatalogService, IHostedService, IDisposable
{
    private readonly DriveCatalogStore _store;
    private readonly IRemovableVolumeSource _volumes;
    private readonly INexusIndexerService? _mainIndex;
    private readonly ILogService? _log;
    private readonly DriveCatalogTimings _timings;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly IVolumeLeases? _leases;
    private readonly IVolumeIdentityService? _identity;
    private readonly Func<DateTime> _clock;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, Connected> _connected = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _inMainIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RemovableVolume> _queue = new();
    // Drives whose last build failed or was not started (serial → when), tried again while they stay plugged in.
    private readonly Dictionary<string, DateTime> _failedAt = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<DriveCatalog> _catalogs = Array.Empty<DriveCatalog>();
    private bool _listRead;
    private string? _fingerprint;
    private string? _mainRootsKey;
    private bool _checked;
    private string? _building;
    private CancellationTokenSource? _buildCancel;
    private Task? _worker;
    private Task? _loop;

    public DriveCatalogService(
        DriveCatalogStore store,
        IRemovableVolumeSource volumes,
        INexusIndexerService? mainIndex = null,
        ILogService? log = null,
        DriveCatalogTimings? timings = null,
        IBackgroundWork? work = null,
        Func<DateTime>? clock = null,
        IAutomaticFeatures? features = null,
        IVolumeLeases? leases = null,
        IVolumeIdentityService? identity = null)
    {
        _features = features;
        _leases = leases;
        _identity = identity;
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _mainIndex = mainIndex;
        _log = log;
        _timings = timings ?? DriveCatalogTimings.Default;
        _work = work;
        _clock = clock ?? (() => DateTime.UtcNow);
        TouchStore = _store.Touch;
    }

    /// <summary>Saves "last seen" (the store's; tests replace it).</summary>
    internal Func<string, DateTime, string?, bool> TouchStore { get; set; }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_FS_DRIVE_CATALOG") is not "0";

    public event EventHandler? CatalogsChanged;

    public bool IsAvailable => _store.IsAvailable;

    public string CatalogFolder => _store.Folder;

    /// <summary>Catalogs built since start (for tests and the log).</summary>
    public int Builds { get; private set; }

    public IReadOnlyList<DriveCatalog> Catalogs
    {
        get
        {
            lock (_gate)
            {
                return _catalogs.Select(Decorate).ToList();
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled && _loop == null)
        {
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        CancelBuild();
        foreach (var task in new[] { _loop, _worker })
        {
            if (task == null)
            {
                continue;
            }

            try
            {
                await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // stopping
            }
        }

        // Drives still plugged in were seen until now.
        if (IsAvailable)
        {
            List<Connected> connected;
            lock (_gate)
            {
                connected = _connected.Values.ToList();
            }

            var now = _clock();
            var touches = connected.Where(c => HasCatalog(c.Volume.Serial)).Select(c => c.Volume.Serial).ToList();
            try
            {
                // Shutdown does not wait for this write (a catalog folder that stalls must not hold up the exit).
                await Task.Run(() => touches.ForEach(serial => TouchStore(serial, now, null)), CancellationToken.None)
                    .WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // the last-seen time of the drives still plugged in may be lost
            }
        }
    }

    /// <summary>Stops the background work. Safe to call more than once (the container may dispose it under both of
    /// its registrations).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        CancelBuild();
    }

    private int _disposed;

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            if (!IsAvailable)
            {
                return;
            }

            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await CheckNowAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Log(LogLevel.Warning, "Drive catalog check failed", ex);
                }

                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>
    /// One look at the drives: notes drives that came or went, cancels the build of a drive that went, and queues a
    /// catalog build for each drive that needs one (built in the background; <see cref="WhenIdleAsync"/> waits for it).
    /// </summary>
    public async Task CheckNowAsync(CancellationToken ct = default)
    {
        if (!_listRead)
        {
            await RefreshListAsync(ct).ConfigureAwait(false);
        }

        var now = _clock();
        var fingerprint = _volumes.Fingerprint();
        // A drive added to (or dropped from) the main index counts as a change too.
        var mainRootsKey = KeyOf(MainRoots());
        bool changed;
        lock (_gate)
        {
            changed = !_checked || !string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal)
                || !string.Equals(mainRootsKey, _mainRootsKey, StringComparison.OrdinalIgnoreCase);
        }

        if (!changed)
        {
            KeepUp(now);
            return;
        }

        var all = _volumes.GetVolumes();
        var mainRoots = MainRoots();
        var present = all.Where(v => !mainRoots.Contains(Norm(v.Root))).GroupBy(v => v.Serial, StringComparer.OrdinalIgnoreCase).Select(g => g.First()).ToList();
        var arrived = new List<RemovableVolume>();
        var left = new List<Connected>();
        var moved = false;
        lock (_gate)
        {
            _inMainIndex.Clear();
            _inMainIndex.UnionWith(all.Where(v => mainRoots.Contains(Norm(v.Root))).Select(v => v.Serial));
            foreach (var serial in _connected.Keys.ToList())
            {
                if (!present.Any(v => string.Equals(v.Serial, serial, StringComparison.OrdinalIgnoreCase)))
                {
                    left.Add(_connected[serial]);
                    _connected.Remove(serial);
                    _failedAt.Remove(serial);
                    _queue.RemoveAll(q => string.Equals(q.Serial, serial, StringComparison.OrdinalIgnoreCase));
                }
            }

            foreach (var v in present)
            {
                if (_connected.TryGetValue(v.Serial, out var known))
                {
                    moved |= !string.Equals(Norm(known.Volume.Root), Norm(v.Root), StringComparison.OrdinalIgnoreCase);
                    known.Volume = v; // the same drive under another letter, or a new label
                    known.LastPresentUtc = now;
                }
                else
                {
                    _connected[v.Serial] = new Connected(v, now);
                    arrived.Add(v);
                }
            }

            _fingerprint = fingerprint;
            _mainRootsKey = mainRootsKey;
            _checked = true;
        }

        foreach (var gone in left)
        {
            if (string.Equals(Volatile.Read(ref _building), gone.Volume.Serial, StringComparison.OrdinalIgnoreCase))
            {
                CancelBuild();
            }

            if (HasCatalog(gone.Volume.Serial))
            {
                TouchStore(gone.Volume.Serial, gone.LastPresentUtc, null);
            }

            _log?.Log(LogLevel.Info, $"Drive {Describe(gone.Volume)} was removed; its catalog stays searchable");
        }

        foreach (var v in arrived)
        {
            var catalog = CatalogOf(v.Serial);
            if (catalog != null)
            {
                TouchStore(v.Serial, now, v.Label);
            }

            if (NeedsBuild(catalog, now, _timings.RebuildAfter))
            {
                Enqueue(v);
            }
        }

        // A drive now under another letter counts too: its hits open at the new place.
        if (left.Count > 0 || arrived.Count > 0 || moved)
        {
            await RefreshListAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Completes when no catalog build is queued or running.</summary>
    public async Task WhenIdleAsync(CancellationToken ct = default)
    {
        while (true)
        {
            Task? worker;
            lock (_gate)
            {
                worker = _worker;
            }

            if (worker == null)
            {
                return;
            }

            await worker.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Whether a drive needs (re)cataloguing: no catalog yet, or one at least <paramref name="maxAge"/> old.</summary>
    internal static bool NeedsBuild(DriveCatalog? catalog, DateTime nowUtc, TimeSpan maxAge) =>
        catalog == null || nowUtc - catalog.BuiltUtc >= maxAge;

    public async Task<IReadOnlyList<DriveCatalog>> RefreshListAsync(CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            return Array.Empty<DriveCatalog>();
        }

        var list = await Task.Run(_store.List, cancellationToken).ConfigureAwait(false);
        lock (_gate)
        {
            _catalogs = list;
            _listRead = true;
        }

        CatalogsChanged?.Invoke(this, EventArgs.Empty);
        return Catalogs;
    }

    public async Task<NexusSearchResult> AddCatalogHitsAsync(NexusSearchResult main, string query, int limit, NexusSort sort, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(main);
        query ??= string.Empty;
        if (!IsAvailable || (string.IsNullOrWhiteSpace(query) && sort == NexusSort.Relevance))
        {
            return main;
        }

        // Without the background check (the MCP server) nothing else reads the list again: an empty one is read on
        // each search, so a drive the app catalogues later is found.
        if (!_listRead || (_loop == null && Catalogs.Count == 0))
        {
            await RefreshListAsync(cancellationToken).ConfigureAwait(false);
        }

        if (Catalogs.Count == 0)
        {
            return main;
        }

        var (connected, skip) = ConnectedNow();
        var found = await Task.Run(() => _store.Search(query, limit, sort, skip), cancellationToken).ConfigureAwait(false);
        var marked = await Task.Run(() => DriveCatalogStore.Mark(found.Results, connected), cancellationToken).ConfigureAwait(false);
        return DriveCatalogStore.Merge(main, found with { Results = marked }, limit);
    }

    public async Task<bool> ForgetAsync(string serial, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable || string.IsNullOrWhiteSpace(serial))
        {
            return false;
        }

        if (string.Equals(Volatile.Read(ref _building), serial, StringComparison.OrdinalIgnoreCase))
        {
            CancelBuild();
        }

        lock (_gate)
        {
            _queue.RemoveAll(q => string.Equals(q.Serial, serial, StringComparison.OrdinalIgnoreCase));
            _failedAt.Remove(serial);
        }

        await WhenBuildEndsAsync(serial, cancellationToken).ConfigureAwait(false);
        var removed = await Task.Run(() => _store.Forget(serial), cancellationToken).ConfigureAwait(false);
        _log?.Log(LogLevel.Info, $"Drive catalog {serial} forgotten");
        await RefreshListAsync(cancellationToken).ConfigureAwait(false);
        return removed;
    }

    public async Task<DriveCatalog> ImportAsync(string file, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("The search engine (nexus_core.dll) is missing or out of date.");
        }

        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            throw new InvalidOperationException($"File not found: {file}");
        }

        var catalog = await Task.Run(() => _store.Import(file), cancellationToken).ConfigureAwait(false);
        _log?.Log(LogLevel.Info, $"Drive catalog {catalog.Serial} imported from {file}: {catalog.Files:N0} files");
        await RefreshListAsync(cancellationToken).ConfigureAwait(false);
        return catalog;
    }

    public async Task<(DriveCatalog Catalog, NexusSearchResult Result)> SearchExportedAsync(string file, string query, int limit, NexusSort sort, CancellationToken cancellationToken = default)
    {
        if (!IsAvailable)
        {
            throw new InvalidOperationException("The search engine (nexus_core.dll) is missing or out of date.");
        }

        if (string.IsNullOrWhiteSpace(file) || !File.Exists(file))
        {
            throw new InvalidOperationException($"File not found: {file}");
        }

        var (catalog, found) = await Task.Run(() => _store.SearchFile(file, query ?? string.Empty, Math.Max(1, limit), sort), cancellationToken).ConfigureAwait(false);
        var marked = DriveCatalogStore.Mark(found.Results, new Dictionary<string, string>(), _ => false);
        return (catalog, found with { Results = marked });
    }

    private async Task WhenBuildEndsAsync(string serial, CancellationToken ct)
    {
        while (string.Equals(Volatile.Read(ref _building), serial, StringComparison.OrdinalIgnoreCase))
        {
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Nothing came or went: drives still plugged in were seen now; save that now and then, and catalog them
    /// again when their catalog gets old.</summary>
    private void KeepUp(DateTime now)
    {
        List<Connected> touch;
        List<RemovableVolume> rebuild = new();
        lock (_gate)
        {
            foreach (var c in _connected.Values)
            {
                c.LastPresentUtc = now;
            }

            touch = _connected.Values.Where(c => now - c.LastTouchUtc >= _timings.TouchEvery).ToList();
            foreach (var c in touch)
            {
                c.LastTouchUtc = now;
            }

            foreach (var c in _connected.Values)
            {
                var catalog = _catalogs.FirstOrDefault(k => SameSerial(k.Serial, c.Volume.Serial));
                var failed = _failedAt.TryGetValue(c.Volume.Serial, out var at);
                if (failed ? now - at >= _timings.RebuildAfter : catalog != null && NeedsBuild(catalog, now, _timings.RefreshWhileConnected))
                {
                    rebuild.Add(c.Volume); // too old, or the last build failed (e.g. the catalog folder could not be written): try again
                }
            }
        }

        foreach (var c in touch.Where(c => HasCatalog(c.Volume.Serial)))
        {
            TouchStore(c.Volume.Serial, now, null);
        }

        foreach (var v in rebuild)
        {
            Enqueue(v);
        }
    }

    private void Enqueue(RemovableVolume volume)
    {
        // Off on the Automatic page: no catalog is built or refreshed (a drive plugged in meanwhile is catalogued the
        // next time it is plugged in, or at its next refresh).
        if (_features?.IsOn(AutomaticFeatureIds.DriveCatalog) == false)
        {
            return;
        }

        lock (_gate)
        {
            if (_queue.Any(q => SameSerial(q.Serial, volume.Serial)) || SameSerial(_building, volume.Serial))
            {
                return;
            }

            _queue.Add(volume);
            _worker ??= Task.Run(() => WorkAsync(_stop.Token));
        }
    }

    private async Task WorkAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (_work != null)
                {
                    await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                }

                RemovableVolume? next;
                lock (_gate)
                {
                    next = _queue.FirstOrDefault();
                    if (next == null)
                    {
                        _worker = null;
                        return;
                    }

                    _queue.RemoveAt(0);
                    // A drive that went away (or came back under another letter) while it waited.
                    if (!_connected.TryGetValue(next.Serial, out var now))
                    {
                        continue;
                    }

                    next = now.Volume;
                    _building = next.Serial;
                }

                var again = false;
                try
                {
                    again = await BuildAsync(next, ct).ConfigureAwait(false);
                }
                finally
                {
                    lock (_gate)
                    {
                        _building = null;
                    }

                    CatalogsChanged?.Invoke(this, EventArgs.Empty); // the drive no longer shows as being catalogued
                }

                if (again)
                {
                    lock (_gate)
                    {
                        _queue.Add(next); // paused: built again after Resume
                    }
                }
            }

            Ended();
        }
        catch (OperationCanceledException)
        {
            Ended(); // stopped
        }
        catch (Exception ex)
        {
            Ended();
            _log?.Log(LogLevel.Warning, "Drive cataloguing stopped", ex);
        }

        // This worker ends without being replaced: no other worker can have started while _worker pointed to it.
        void Ended()
        {
            lock (_gate)
            {
                _worker = null;
            }
        }
    }

    /// <summary>Builds one drive's catalog; returns true when Pause stopped it (to be built again after Resume).</summary>
    private async Task<bool> BuildAsync(RemovableVolume volume, CancellationToken ct)
    {
        DriveWork drive;
        try
        {
            // Agent contract WF-09: not started on a drive that had errors, ended when it has some, and eject waits for it.
            var id = _leases == null ? null : _identity?.Current().Volumes.FirstOrDefault(v => v.Root != null && string.Equals(Norm(v.Root), Norm(volume.Root), StringComparison.OrdinalIgnoreCase))?.Id;
            drive = new DriveWork(_leases, new[] { id }, VolumeLeaseKind.Read, "Drive catalog", ct);
        }
        catch (IOException ex)
        {
            lock (_gate)
            {
                _failedAt[volume.Serial] = _clock();
            }

            _log?.Log(LogLevel.Info, $"Drive {Describe(volume)} is not catalogued now: {ex.Message}");
            return false;
        }

        using var held = drive;
        using var job = _work?.Begin($"Cataloguing drive {Describe(volume)}");
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(drive.Token, job?.Paused ?? CancellationToken.None);
        lock (_gate)
        {
            _buildCancel = cancel;
        }

        CatalogsChanged?.Invoke(this, EventArgs.Empty);
        var again = false;
        await using (var poll = job == null ? null : new Timer(_ => ReportProgress(job), null, 500, 500))
        {
            try
            {
                var result = await LowPriority(() => _store.Build(volume, cancel.Token)).ConfigureAwait(false);
                lock (_gate)
                {
                    if (result.Ok || result.Cancelled)
                    {
                        _failedAt.Remove(volume.Serial);
                    }
                    else
                    {
                        _failedAt[volume.Serial] = _clock();
                    }
                }

                if (result.Ok)
                {
                    Builds++;
                    _log?.Log(LogLevel.Info, $"Drive {Describe(volume)} catalogued: {result.Catalog!.Files:N0} files, {result.Catalog.Folders:N0} folders ({result.Catalog.Method})");
                }
                else if (result.Cancelled)
                {
                    again = job?.Paused.IsCancellationRequested == true && !ct.IsCancellationRequested;
                }
                else
                {
                    _log?.Log(LogLevel.Warning, $"Drive {Describe(volume)} could not be catalogued: {result.Error}");
                }
            }
            finally
            {
                lock (_gate)
                {
                    _buildCancel = null;
                }
            }
        }

        await RefreshListAsync(CancellationToken.None).ConfigureAwait(false);
        return again;
    }

    private void ReportProgress(IBackgroundJobHandle job)
    {
        try
        {
            job.Report(null, $"{_store.Progress():N0} items");
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // the build itself reports the missing engine
        }
    }

    private void CancelBuild()
    {
        lock (_gate)
        {
            try
            {
                _buildCancel?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // the build just ended
            }
        }
    }

    /// <summary>Which catalogued drives are connected now (serial → root) and which are in the main index. Uses the last
    /// look when the background check runs and the drive list is unchanged, otherwise looks now (the MCP server, the
    /// check turned off, or a drive came, went or was swapped since the last look).</summary>
    private (IReadOnlyDictionary<string, string> Connected, IReadOnlyCollection<string> Skip) ConnectedNow()
    {
        var mainRoots = MainRoots();
        var fingerprint = _volumes.Fingerprint();
        lock (_gate)
        {
            // The last look holds while no volume came, went or was swapped since (a drive swapped in at the same
            // letter must not open another drive's files); a drive added to the main index is left out at once.
            // The main index's roots must be the ones the cached exclusions were taken with, too.
            if (_checked && string.Equals(fingerprint, _fingerprint, StringComparison.Ordinal)
                && string.Equals(KeyOf(mainRoots), _mainRootsKey, StringComparison.OrdinalIgnoreCase))
            {
                var cached = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var cachedSkip = _inMainIndex.ToList();
                foreach (var (serial, c) in _connected)
                {
                    if (mainRoots.Contains(Norm(c.Volume.Root)))
                    {
                        cachedSkip.Add(serial);
                    }
                    else
                    {
                        cached[serial] = c.Volume.Root;
                    }
                }

                return (cached, cachedSkip);
            }
        }

        var all = _volumes.GetVolumes();
        var connected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var skip = new List<string>();
        foreach (var v in all)
        {
            if (mainRoots.Contains(Norm(v.Root)))
            {
                skip.Add(v.Serial);
            }
            else
            {
                connected.TryAdd(v.Serial, v.Root);
            }
        }

        return (connected, skip);
    }

    private HashSet<string> MainRoots() =>
        new((_mainIndex?.Current?.Roots ?? Array.Empty<NexusRootInfo>()).Select(r => Norm(r.Path)), StringComparer.OrdinalIgnoreCase);

    private static string KeyOf(IEnumerable<string> roots) => string.Join("|", roots.Order(StringComparer.OrdinalIgnoreCase));

    private static string Norm(string root) => root.Trim().TrimEnd('\\') + "\\";

    private static bool SameSerial(string? a, string? b) => a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private DriveCatalog? CatalogOf(string serial)
    {
        lock (_gate)
        {
            return _catalogs.FirstOrDefault(c => SameSerial(c.Serial, serial));
        }
    }

    private bool HasCatalog(string serial) => CatalogOf(serial) != null;

    private DriveCatalog Decorate(DriveCatalog c) => c with
    {
        ConnectedAt = _connected.TryGetValue(c.Serial, out var now) ? now.Volume.Root : null,
        IsBuilding = SameSerial(_building, c.Serial),
    };

    private static string Describe(RemovableVolume v) => v.Label.Length > 0 ? $"{v.Label} ({v.Root.TrimEnd('\\')})" : v.Root.TrimEnd('\\');

    /// <summary>Runs the build on its own thread at background priority (lower CPU and disk priority).</summary>
    private static Task<T> LowPriority<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var background = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
            finally
            {
                if (background)
                {
                    SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
                }
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.Lowest,
            Name = "Drive catalog",
        };
        thread.Start();
        return done.Task;
    }

    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    private sealed class Connected(RemovableVolume volume, DateTime seenUtc)
    {
        public RemovableVolume Volume { get; set; } = volume;

        public DateTime LastPresentUtc { get; set; } = seenUtc;

        public DateTime LastTouchUtc { get; set; } = seenUtc;
    }
}
