using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>A drive as Windows sees it now.</summary>
/// <param name="Id">The drive and its volume serial number ("E:\|1A2B3C4D"), so a different stick that gets the same
/// letter keeps its own history.</param>
public readonly record struct DriveNow(string Root, string Label, bool Removable, long Free, long Total, string Id);

/// <summary>
/// The all-drives dashboard (plan H4): every ready fixed and removable drive, fullest first, with how much its used
/// space grew since last week. Each read notes the day's reading in a small history
/// (<c>%LOCALAPPDATA%\Winhance\drive-weeks.json</c>: one reading a day for two weeks, then one a week, a year kept);
/// fixed drives also use Space watch's readings. The week's change is measured the way the weekly report does it
/// (<see cref="ReadingWindow.Pick{T}"/>). Nothing is scanned: free and total space come from Windows.
/// </summary>
public sealed class DriveDashboardService : IDriveDashboardService
{
    private readonly ILogService? _log;
    private readonly string _path;
    private readonly Func<IReadOnlyList<DriveNow>> _readDrives;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>>? _spaceWatch;
    private readonly SemaphoreSlim _one = new(1, 1);

    public DriveDashboardService(
        ILogService? log = null,
        string? path = null,
        Func<IReadOnlyList<DriveNow>>? readDrives = null,
        Func<DateTime>? utcNow = null,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>>>>? spaceWatchHistory = null)
    {
        _log = log;
        _path = path ?? DefaultPath;
        _readDrives = readDrives ?? ReadDrives;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _spaceWatch = spaceWatchHistory;
    }

    /// <summary>Gets <c>%LOCALAPPDATA%\Winhance\drive-weeks.json</c>, or the file in <c>WINHANCE_DRIVE_WEEKS</c> (UI sweeps
    /// keep their own).</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("WINHANCE_DRIVE_WEEKS") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "drive-weeks.json");

    /// <summary>The growth is measured over this period.</summary>
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    public async Task<IReadOnlyList<DriveUse>> ReadAsync(CancellationToken cancellationToken = default)
    {
        var watched = new Dictionary<string, IReadOnlyList<SpaceSample>>(StringComparer.OrdinalIgnoreCase);
        if (_spaceWatch != null)
        {
            try
            {
                foreach (var (root, samples) in await _spaceWatch(cancellationToken).ConfigureAwait(false))
                {
                    watched[root] = samples;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _log?.Log(LogLevel.Info, $"Drive dashboard: Space watch readings could not be read: {ex.Message}");
            }
        }

        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Read(watched), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private List<DriveUse> Read(IReadOnlyDictionary<string, IReadOnlyList<SpaceSample>> watched)
    {
        var now = _utcNow();
        var history = DriveWeekHistory.Load(_path, _log);
        var drives = _readDrives();
        var result = new List<DriveUse>();
        foreach (var d in drives)
        {
            var mine = history.Add(d.Id, new SpaceSample(now, d.Free, d.Total));
            var readings = !d.Removable && watched.TryGetValue(d.Root, out var extra)
                ? mine.Concat(extra.Where(s => s.Total == d.Total)).OrderBy(s => s.Time).ToList()
                : mine;
            var pick = ReadingWindow.Pick(readings, s => s.Time, now - Week, now);
            long? grown = null;
            DateTime? since = null;
            if (pick is { } window)
            {
                var (start, end) = window;
                grown = (end.Total - end.Free) - (start.Total - start.Free);
                since = start.Time;
            }

            result.Add(new DriveUse(d.Root, d.Label, d.Removable, d.Total, d.Free, grown, since));
        }

        history.Thin(now);
        try
        {
            history.Save(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Drive dashboard: could not save the drive history: {ex.Message}");
        }

        return Fullest(result);
    }

    /// <summary>Fullest first (by share used), then the larger used space, then the drive letter.</summary>
    public static List<DriveUse> Fullest(IEnumerable<DriveUse> drives) =>
        drives.OrderByDescending(d => d.UsedShare)
            .ThenByDescending(d => d.Used)
            .ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Every fixed and removable drive that is ready, with its free space (for the user) and size.</summary>
    private static IReadOnlyList<DriveNow> ReadDrives()
    {
        var drives = new List<DriveNow>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady && d.TotalSize > 0)
                {
                    var root = d.RootDirectory.FullName;
                    drives.Add(new DriveNow(root, d.VolumeLabel, d.DriveType == DriveType.Removable, d.AvailableFreeSpace, d.TotalSize, root + "|" + Serial(root)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A drive that went away or is locked (BitLocker): left out this time.
            }
        }

        return drives;
    }

    private static string Serial(string root) =>
        GetVolumeInformation(root, null, 0, out var serial, out _, out _, null, 0)
            ? serial.ToString("X8", CultureInfo.InvariantCulture)
            : "0";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformation(
        string root,
        StringBuilder? name,
        int nameSize,
        out uint serial,
        out uint maxComponent,
        out uint flags,
        StringBuilder? fileSystem,
        int fileSystemSize);
}

/// <summary>The used-space history behind the dashboard's "since last week" (saved with <see cref="SettingsFile"/>).</summary>
public sealed class DriveWeekHistory
{
    /// <summary>Readings per drive id ("C:\|1A2B3C4D"), oldest first.</summary>
    public Dictionary<string, List<SpaceSample>> Drives { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static DriveWeekHistory Load(string path, ILogService? log = null) =>
        SettingsFile.Load(path, Parse, log) ?? new DriveWeekHistory();

    /// <summary>Adds a reading (replacing one from the same day is left to <see cref="Thin"/>); returns the drive's
    /// readings, oldest first.</summary>
    public List<SpaceSample> Add(string id, SpaceSample sample)
    {
        if (!Drives.TryGetValue(id, out var list))
        {
            Drives[id] = list = new List<SpaceSample>();
        }

        list.Add(sample);
        list.Sort((a, b) => a.Time.CompareTo(b.Time));
        return list;
    }

    /// <summary>One reading a day for two weeks, then one a week, a year kept; drives without readings are dropped.</summary>
    public void Thin(DateTime nowUtc)
    {
        foreach (var id in Drives.Keys.ToList())
        {
            var kept = ReadingWindow.Thin(Drives[id], s => s.Time, nowUtc);
            if (kept.Count == 0)
            {
                Drives.Remove(id);
            }
            else
            {
                Drives[id] = kept;
            }
        }
    }

    public void Save(string path) => SettingsFile.Save(path, ToJson());

    /// <summary><c>{"version":1,"drives":{"C:\\|1A2B3C4D":[[unixSeconds,free,total],...]}}</c>.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteStartObject("drives");
            foreach (var (id, list) in Drives.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
            {
                w.WriteStartArray(id);
                foreach (var s in list)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(new DateTimeOffset(DateTime.SpecifyKind(s.Time, DateTimeKind.Utc)).ToUnixTimeSeconds());
                    w.WriteNumberValue(s.Free);
                    w.WriteNumberValue(s.Total);
                    w.WriteEndArray();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Reads <see cref="ToJson"/>'s text; null (or a throw) for text that is not a drive history.</summary>
    public static DriveWeekHistory? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("drives", out var drives) || drives.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var history = new DriveWeekHistory();
        foreach (var drive in drives.EnumerateObject())
        {
            var list = drive.Value.EnumerateArray()
                .Select(s => new SpaceSample(DateTimeOffset.FromUnixTimeSeconds(s[0].GetInt64()).UtcDateTime, s[1].GetInt64(), s[2].GetInt64()))
                .OrderBy(s => s.Time)
                .ToList();
            history.Drives[drive.Name] = list;
        }

        return history;
    }
}
