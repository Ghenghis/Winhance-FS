using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>One reading of the index for the space timeline: kinds per indexed drive or folder, and folder sizes.</summary>
public sealed class SpaceSnapshot
{
    public SpaceSnapshot(DateTime timeUtc)
    {
        TimeUtc = timeUtc;
    }

    public DateTime TimeUtc { get; }

    /// <summary>Per indexed root: per kind, bytes and files.</summary>
    public Dictionary<string, Dictionary<string, (long Size, long Files)>> Kinds { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Total bytes of the largest folders and the user's own folders (Downloads, Documents, ...).</summary>
    public Dictionary<string, long> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>The kept readings (<c>%LOCALAPPDATA%\Winhance\space-timeline.json</c>), saved with <see cref="SettingsFile"/>.</summary>
public sealed class SpaceTimelineStore
{
    public List<SpaceSnapshot> Snapshots { get; } = new();

    public static SpaceTimelineStore Load(string path, ILogService? log = null) =>
        SettingsFile.Load(path, Parse, log) ?? new SpaceTimelineStore();

    public void Add(SpaceSnapshot snapshot)
    {
        Snapshots.Add(snapshot);
        Snapshots.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
    }

    /// <summary>One reading a day for two weeks, then one a week, a year kept.</summary>
    public void Thin(DateTime nowUtc)
    {
        var kept = ReadingWindow.Thin(Snapshots, s => s.TimeUtc, nowUtc);
        Snapshots.Clear();
        Snapshots.AddRange(kept);
    }

    public void Save(string path) => SettingsFile.Save(path, ToJson());

    /// <summary><c>{"version":1,"snapshots":[{"t":unix,"kinds":{"C:\\":{"video":[bytes,files]}},"folders":{"C:\\Users\\me\\Downloads":bytes}}]}</c>.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteStartArray("snapshots");
            foreach (var s in Snapshots)
            {
                w.WriteStartObject();
                w.WriteNumber("t", new DateTimeOffset(DateTime.SpecifyKind(s.TimeUtc, DateTimeKind.Utc)).ToUnixTimeSeconds());
                w.WriteStartObject("kinds");
                foreach (var (root, kinds) in s.Kinds)
                {
                    w.WriteStartObject(root);
                    foreach (var (kind, (size, files)) in kinds)
                    {
                        w.WriteStartArray(kind);
                        w.WriteNumberValue(size);
                        w.WriteNumberValue(files);
                        w.WriteEndArray();
                    }

                    w.WriteEndObject();
                }

                w.WriteEndObject();
                w.WriteStartObject("folders");
                foreach (var (folder, size) in s.Folders)
                {
                    w.WriteNumber(folder, size);
                }

                w.WriteEndObject();
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static SpaceTimelineStore? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("snapshots", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var store = new SpaceTimelineStore();
        foreach (var s in list.EnumerateArray())
        {
            var snap = new SpaceSnapshot(DateTimeOffset.FromUnixTimeSeconds(s.GetProperty("t").GetInt64()).UtcDateTime);
            if (s.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Object)
            {
                foreach (var root in kinds.EnumerateObject())
                {
                    var map = new Dictionary<string, (long, long)>(StringComparer.OrdinalIgnoreCase);
                    foreach (var k in root.Value.EnumerateObject())
                    {
                        map[k.Name] = (k.Value[0].GetInt64(), k.Value[1].GetInt64());
                    }

                    snap.Kinds[root.Name] = map;
                }
            }

            if (s.TryGetProperty("folders", out var folders) && folders.ValueKind == JsonValueKind.Object)
            {
                foreach (var f in folders.EnumerateObject())
                {
                    snap.Folders[f.Name] = f.Value.GetInt64();
                }
            }

            store.Snapshots.Add(snap);
        }

        store.Snapshots.Sort((a, b) => a.TimeUtc.CompareTo(b.TimeUtc));
        return store;
    }
}

/// <summary>
/// Space timeline (plan H7): where space went, per week and per kind, and which folders grew, with the files. Once a
/// day while the app runs and the search index is loaded it notes a small reading of the index (kinds per drive from
/// <c>nexus_index_kinds</c>, the 200 largest folders and the user's own folders; some kilobytes); readings are thinned to
/// one a week after two weeks and kept a year. The files that made a folder grow come from the Activity log (exact),
/// or else from the index (the largest files changed in the period). The same daily round notes the drives' used space
/// for the all-drives dashboard. Quiet: no window, waits while background work is paused, follows Space watch's
/// switch on the Automatic page. <c>WINHANCE_SPACE_TIMELINE=0</c> turns the daily round off.
/// </summary>
public sealed class SpaceTimelineService : ISpaceTimelineService, IHostedService, IDisposable
{
    /// <summary>How many of the largest folders a reading keeps.</summary>
    public const int LargestFolders = 200;

    /// <summary>A folder is named when it grew at least this much in the period (1 GB).</summary>
    public const long MinGrowth = 1L << 30;

    /// <summary>Files named per folder.</summary>
    public const int TopFiles = 10;

    /// <summary>Weeks shown per kind.</summary>
    public const int WeeksShown = 8;

    private static readonly TimeSpan Every = TimeSpan.FromDays(1);
    private static readonly TimeSpan Check = TimeSpan.FromMinutes(30);

    private readonly INexusIndexerService? _index;
    private readonly ILogService? _log;
    private readonly IBackgroundWork? _work;
    private readonly IDriveDashboardService? _drives;
    private readonly IAutomaticFeatures? _features;
    private readonly string _path;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<IReadOnlyList<string>> _ownFolders;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private DateTime _drivesNoted;
    private Task? _loop;
    private int _disposed;

    public SpaceTimelineService(
        INexusIndexerService? index,
        ILogService? log = null,
        IBackgroundWork? work = null,
        IDriveDashboardService? drives = null,
        string? path = null,
        Func<DateTime>? utcNow = null,
        Func<IReadOnlyList<string>>? ownFolders = null,
        IAutomaticFeatures? features = null)
    {
        _index = index;
        _log = log;
        _work = work;
        _drives = drives;
        _features = features;
        _path = path ?? DefaultPath;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _ownFolders = ownFolders ?? OwnFolders;
    }

    /// <summary>Gets <c>%LOCALAPPDATA%\Winhance\space-timeline.json</c>, or the file in <c>WINHANCE_SPACE_TIMELINE_FILE</c>.</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("WINHANCE_SPACE_TIMELINE_FILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "space-timeline.json");

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_SPACE_TIMELINE") is not "0";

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
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // stopping
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (_work != null)
                {
                    await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                }

                if (_features?.IsOn(AutomaticFeatureIds.SpaceWatch) != false)
                {
                    await RoundAsync(ct).ConfigureAwait(false);
                }

                await Task.Delay(Check, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>The daily round: the drives' used space, then a reading of the index when one is due.</summary>
    private async Task RoundAsync(CancellationToken ct)
    {
        try
        {
            var now = _utcNow();
            if (_drives != null && now - _drivesNoted >= Every)
            {
                await _drives.ReadAsync(ct).ConfigureAwait(false);
                _drivesNoted = now;
            }

            await RecordAsync(Every, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A background job never shows an error; the next round tries again.
            _log?.Log(LogLevel.Warning, $"Space timeline: {ex.Message}");
        }
    }

    public async Task<bool> RecordAsync(TimeSpan every, CancellationToken cancellationToken = default)
    {
        if (_index is not { IsAvailable: true, HasIndex: true })
        {
            return false;
        }

        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _utcNow();
            var store = SpaceTimelineStore.Load(_path, _log);
            if (store.Snapshots.Count > 0 && now - store.Snapshots[^1].TimeUtc < every && store.Snapshots[^1].TimeUtc <= now)
            {
                return false;
            }

            using var job = _work?.Begin("Noting where space went");
            var snapshot = await TakeAsync(now, cancellationToken).ConfigureAwait(false);
            store.Add(snapshot);
            store.Thin(now);
            store.Save(_path);
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Info, $"Space timeline: no reading taken: {ex.Message}");
            return false;
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<SpaceSnapshot> TakeAsync(DateTime now, CancellationToken ct)
    {
        var snap = new SpaceSnapshot(now);
        var kinds = await _index!.GetKindsAsync(null, 1, ct).ConfigureAwait(false);
        foreach (var scope in kinds.Scopes)
        {
            snap.Kinds[scope.Path] = scope.Kinds.Where(k => k.Files > 0).ToDictionary(k => k.Kind, k => (k.Size, k.Files), StringComparer.OrdinalIgnoreCase);
        }

        var largest = await _index.GetFolderSizesAsync(null, largest: true, limit: LargestFolders, cancellationToken: ct).ConfigureAwait(false);
        foreach (var f in largest.Results.Where(r => r.IsDirectory))
        {
            snap.Folders[f.Path] = f.Size;
        }

        foreach (var folder in _ownFolders())
        {
            try
            {
                var report = await _index.GetFolderSizesAsync(folder, largest: false, limit: 1, cancellationToken: ct).ConfigureAwait(false);
                snap.Folders[report.Folder ?? folder] = report.Size;
            }
            catch (InvalidOperationException)
            {
                // not in the index
            }
        }

        return snap;
    }

    public async Task<SpaceTimeline> ReadAsync(TimeSpan period, CancellationToken cancellationToken = default)
    {
        await RecordAsync(TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
        SpaceTimelineStore store;
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            store = SpaceTimelineStore.Load(_path, _log);
        }
        finally
        {
            _one.Release();
        }

        var now = _utcNow();
        var snaps = store.Snapshots;
        var weeks = Weeks(snaps, now);
        if (snaps.Count == 0)
        {
            return new SpaceTimeline(period, null, null, weeks, Array.Empty<TimelineFolder>(), 0,
                "No readings yet. Once a day while the search index is loaded, the timeline notes where the space is; changes show from the second reading.");
        }

        if (ReadingWindow.Pick(snaps, s => s.TimeUtc, now - period, now) is not { } window)
        {
            return new SpaceTimeline(period, null, snaps[^1].TimeUtc, weeks, Array.Empty<TimelineFolder>(), snaps.Count,
                $"One reading so far ({snaps[^1].TimeUtc.ToLocalTime():d}); changes show from the next one.");
        }

        var (start, end) = window;
        var grown = GrownFolders(start, end);
        var folders = new List<TimelineFolder>();
        foreach (var (folder, by, sizeNow) in grown)
        {
            var (files, fromActivity) = await FilesAsync(folder, start.TimeUtc, end.TimeUtc, cancellationToken).ConfigureAwait(false);
            folders.Add(new TimelineFolder(folder, by, sizeNow, files, fromActivity));
        }

        var note = folders.Count == 0 ? $"No folder grew {Size(MinGrowth)} or more since {start.TimeUtc.ToLocalTime():d}." : null;
        return new SpaceTimeline(period, start.TimeUtc, end.TimeUtc, weeks, folders, snaps.Count, note);
    }

    /// <summary>
    /// Folders that grew at least <see cref="MinGrowth"/> between two readings, largest growth first. Drive roots are
    /// left out, and a folder is left out when a folder inside it accounts for most (80 %) of its growth: "Downloads
    /// grew 40 GB", not also "my user folder grew 40 GB".
    /// </summary>
    public static IReadOnlyList<(string Folder, long Grown, long SizeNow)> GrownFolders(SpaceSnapshot start, SpaceSnapshot end, long minGrowth = MinGrowth)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        var grew = end.Folders
            .Where(f => start.Folders.ContainsKey(f.Key) && !IsRoot(f.Key))
            .Select(f => (Folder: f.Key.TrimEnd('\\'), Grown: f.Value - start.Folders[f.Key], SizeNow: f.Value))
            .Where(f => f.Grown >= minGrowth)
            .OrderByDescending(f => f.Folder.Count(c => c == '\\'))
            .ToList();
        var kept = new List<(string Folder, long Grown, long SizeNow)>();
        foreach (var f in grew)
        {
            if (!kept.Any(k => k.Folder.StartsWith(f.Folder + "\\", StringComparison.OrdinalIgnoreCase) && k.Grown >= f.Grown * 0.8))
            {
                kept.Add(f);
            }
        }

        return kept.OrderByDescending(k => k.Grown).ThenBy(k => k.Folder, StringComparer.OrdinalIgnoreCase).Take(10).ToList();
    }

    /// <summary>Change per kind for each of the last <see cref="WeeksShown"/> weeks (newest first), over the roots in
    /// both readings of the week.</summary>
    public static IReadOnlyList<TimelineWeek> Weeks(IReadOnlyList<SpaceSnapshot> snaps, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(snaps);
        var weeks = new List<TimelineWeek>();
        var monday = ReadingWindow.WeekStart(nowUtc);
        for (var k = 0; k < WeeksShown; k++)
        {
            var from = monday.AddDays(-7 * k);
            var to = k == 0 ? nowUtc : from.AddDays(7).AddTicks(-1);
            if (ReadingWindow.Pick(snaps, s => s.TimeUtc, from, to) is not { } window)
            {
                continue;
            }

            var (start, end) = window;
            var change = new Dictionary<string, (long Size, long Files)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (root, kinds) in end.Kinds)
            {
                if (!start.Kinds.TryGetValue(root, out var before))
                {
                    continue;
                }

                foreach (var kind in kinds.Keys.Union(before.Keys, StringComparer.OrdinalIgnoreCase))
                {
                    kinds.TryGetValue(kind, out var a);
                    before.TryGetValue(kind, out var b);
                    change.TryGetValue(kind, out var c);
                    change[kind] = (c.Size + a.Size - b.Size, c.Files + a.Files - b.Files);
                }
            }

            weeks.Add(new TimelineWeek(
                start.TimeUtc,
                end.TimeUtc,
                change.Where(c => c.Value.Size != 0 || c.Value.Files != 0)
                    .OrderByDescending(c => Math.Abs(c.Value.Size))
                    .Select(c => new NexusKindTotal(c.Key, c.Value.Size, c.Value.Files))
                    .ToList()));
        }

        return weeks;
    }

    /// <summary>"Downloads grew 40 GB this month".</summary>
    public static string Sentence(TimelineFolder folder, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(folder);
        var name = Path.GetFileName(folder.Folder.TrimEnd('\\'));
        return $"{(name.Length > 0 ? name : folder.Folder)} {(folder.Grown >= 0 ? "grew" : "shrank")} {Size(Math.Abs(folder.Grown))} {PeriodText(period)}";
    }

    /// <summary>"today", "this week", "this month", "in the last 90 days".</summary>
    public static string PeriodText(TimeSpan period) => Math.Round(period.TotalDays) switch
    {
        <= 1 => "today",
        7 => "this week",
        >= 28 and <= 31 => "this month",
        var days => $"in the last {days:0} days",
    };

    /// <summary>"40 GB", "1.5 GB" (as Space watch writes sizes).</summary>
    public static string Size(long bytes) => SpaceWatchService.Size(bytes);

    /// <summary>The files that made <paramref name="folder"/> grow: from the Activity log when it reaches back, else
    /// the largest files changed in the period from the index.</summary>
    private async Task<(IReadOnlyList<GrownFile> Files, bool FromActivity)> FilesAsync(string folder, DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        if (_index is not { IsAvailable: true })
        {
            return (Array.Empty<GrownFile>(), false);
        }

        // Activity times are local.
        var fromLocal = DateTime.SpecifyKind(fromUtc, DateTimeKind.Utc).ToLocalTime();
        try
        {
            var report = await _index.GetActivityAsync(
                new NexusActivityQuery { Since = fromLocal - TimeSpan.FromDays(7), Under = folder, MyFilesOnly = false, Limit = 10_000 },
                ct).ConfigureAwait(false);
            var grown = FolderGrowthFinder.GrownFiles(report.Events, fromLocal)
                .Where(f => f.Grown > 0 && f.Path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                .Take(TopFiles)
                .ToList();
            if (grown.Count > 0)
            {
                return (grown, true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or JsonException or KeyNotFoundException)
        {
            _log?.Log(LogLevel.Info, $"Space timeline: the Activity log cannot be read: {ex.Message}");
        }

        if (!_index.HasIndex)
        {
            return (Array.Empty<GrownFile>(), false);
        }

        try
        {
            var toLocal = DateTime.SpecifyKind(toUtc, DateTimeKind.Utc).ToLocalTime();
            var query = string.Create(CultureInfo.InvariantCulture, $"\"{folder.TrimEnd('\\')}\\\" file: dm:{fromLocal:yyyy-MM-dd}..{toLocal.AddDays(1):yyyy-MM-dd}");
            var found = await _index.SearchAsync(query, TopFiles, ct, NexusSort.Size).ConfigureAwait(false);
            return (found.Results.Where(r => !r.IsDirectory).Select(r => new GrownFile(r.Path, r.Size, r.Size, false)).ToList(), false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            _log?.Log(LogLevel.Info, $"Space timeline: the index could not list the files: {ex.Message}");
            return (Array.Empty<GrownFile>(), false);
        }
    }

    private static bool IsRoot(string path) =>
        Path.GetPathRoot(path) is { } root && string.Equals(root.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    /// <summary>The user's own folders that exist: Downloads, Documents, Desktop, Pictures, Videos, Music.</summary>
    private static IReadOnlyList<string> OwnFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<string>
        {
            Path.Combine(profile, "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        };
        return list.Where(f => f.Length > 0 && Directory.Exists(f)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Safe to call more than once (registered as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
    }
}
