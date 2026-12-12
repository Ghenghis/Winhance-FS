using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>Timings of <see cref="SelfMaintenanceService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the app starts before the first check.</param>
/// <param name="CheckEvery">How often it checks whether a run is due.</param>
/// <param name="IdleFor">How long the PC must have had no keyboard or mouse input.</param>
/// <param name="RunEvery">How long after a full run the next one is due.</param>
public sealed record SelfMaintenanceTimings(TimeSpan StartDelay, TimeSpan CheckEvery, TimeSpan IdleFor, TimeSpan RunEvery)
{
    /// <summary>Ten minutes after start, checked every five minutes; runs after ten idle minutes, once a day.</summary>
    public static SelfMaintenanceTimings Default { get; } =
        new(TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10), TimeSpan.FromHours(24));
}

/// <summary>
/// Self-maintenance (2.3, plan Z15). Once a day, while the PC is idle and on mains power, the app clears its own
/// leftovers, and nothing else:
/// <list type="number">
/// <item>its logs (<c>%LOCALAPPDATA%\Winhance\Logs\winhance_*.log</c>) older than 30 days, then the oldest ones while
/// all logs together are over 200 MB; never the newest log (the one being written) nor one written in the last
/// hour;</item>
/// <item>its leftovers in the temporary folder older than 2 days: update downloads, app downloads, driver copies,
/// installer and script files (see <see cref="TempFolderPatterns"/> and <see cref="TempFilePatterns"/>); the WIM
/// Utility working folder (<c>WinhanceWIM</c>) is the user's and is never touched;</item>
/// <item>index files the engine set aside in <c>%LOCALAPPDATA%\Winhance-FS</c> and its <c>catalogs</c> folder:
/// <c>*.damaged</c> older than 14 days and <c>*.tmp</c> (a save that never finished) older than a day.</item>
/// </list>
/// Each step stands alone: one that fails logs a warning and the next one runs. Files in use are left for next time.
/// Links inside the app's temporary folders are removed as links, never followed. No window, no question; every
/// action is logged, and the result goes to the Automatic page. It stops between files when background work is
/// paused or the PC goes on battery. <c>WINHANCE_SELF_MAINTENANCE=0</c> turns it off.
/// </summary>
public sealed class SelfMaintenanceService : ISelfMaintenanceService, IHostedService, IDisposable
{
    /// <summary>Logs older than this are deleted.</summary>
    public static readonly TimeSpan LogMaxAge = TimeSpan.FromDays(30);

    /// <summary>Logs written within this time are kept (they may still be written).</summary>
    public static readonly TimeSpan LogRecent = TimeSpan.FromHours(1);

    /// <summary>All logs together are kept under this size.</summary>
    public const long LogSizeCap = 200L * 1024 * 1024;

    /// <summary>Temporary leftovers younger than this are kept (an update or install may still use them).</summary>
    public static readonly TimeSpan TempMinAge = TimeSpan.FromDays(2);

    /// <summary>Damaged index files are kept this long, for a look.</summary>
    public static readonly TimeSpan DamagedMinAge = TimeSpan.FromDays(14);

    /// <summary>Half-written index files younger than this may be a save in progress.</summary>
    public static readonly TimeSpan TmpMinAge = TimeSpan.FromDays(1);

    /// <summary>Folders the app leaves in the temporary folder (top level only).</summary>
    public static readonly IReadOnlyList<string> TempFolderPatterns =
        new[] { "Winhance-FS-Update-*", "Winhance_*", "WinhanceDrivers_*", "WinhanceTemp" };

    /// <summary>Files the app leaves in the temporary folder (top level only).</summary>
    public static readonly IReadOnlyList<string> TempFilePatterns = new[] { "winhance_*.ps1", "winhance_*.reg" };

    /// <summary>The WIM Utility working folder: the user's, never cleared.</summary>
    public const string WimFolderName = "WinhanceWIM";

    private const string Title = "Self-maintenance";
    private const string LogPattern = "winhance_*.log";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private static readonly EnumerationOptions TopLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = 0,
        MatchType = MatchType.Simple,
    };

    private readonly ILogService? _log;
    private readonly IAutomaticFeatures? _features;
    private readonly IBackgroundWork? _work;
    private readonly SelfMaintenanceTimings _timings;
    private readonly string _logsFolder;
    private readonly string _tempFolder;
    private readonly string _indexFolder;
    private readonly Func<TimeSpan> _idleTime;
    private readonly Func<bool> _onAcPower;
    private readonly Func<DateTime> _utcNow;
    private readonly string _statePath;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _stateGate = new();
    private State? _state;
    private Task? _loop;
    private int _disposed;

    public SelfMaintenanceService(
        ILogService? log = null,
        IAutomaticFeatures? features = null,
        IBackgroundWork? work = null,
        SelfMaintenanceTimings? timings = null,
        string? logsFolder = null,
        string? tempFolder = null,
        string? indexFolder = null,
        Func<TimeSpan>? idleTime = null,
        Func<bool>? onAcPower = null,
        Func<DateTime>? utcNow = null,
        string? statePath = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _log = log;
        _features = features;
        _work = work;
        _timings = timings ?? SelfMaintenanceTimings.Default;
        _logsFolder = logsFolder ?? Path.Combine(local, "Winhance", "Logs");
        _tempFolder = tempFolder ?? Path.GetTempPath();
        _indexFolder = indexFolder ?? Path.Combine(local, "Winhance-FS");
        _idleTime = idleTime ?? IdleTime;
        _onAcPower = onAcPower ?? OnAcPower;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _statePath = statePath ?? Path.Combine(local, "Winhance", "self-maintenance.json");
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_SELF_MAINTENANCE") is not "0";

    /// <summary>Gets or sets the size all logs together are kept under (tests use a small one).</summary>
    internal long LogCap { get; set; } = LogSizeCap;

    public SelfMaintenanceResult? Last => LoadState().Last;

    /// <summary>When the last full run ended (UTC), or null before the first.</summary>
    public DateTime? LastRun => LoadState().LastRun;

    public event EventHandler? Changed;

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
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (_work != null)
                {
                    await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                }

                try
                {
                    await TickAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A background job never shows an error; the next check tries again.
                    _log?.Log(LogLevel.Warning, $"Self-maintenance: run failed: {ex.Message}");
                }

                await Task.Delay(_timings.CheckEvery, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>One check of the loop: runs when the switch is on, the PC is on mains power and idle, and the last
    /// full run is a day old. Returns whether it ran. Nothing touches the disk before the power check.</summary>
    internal async Task<bool> TickAsync(CancellationToken ct)
    {
        if (_features?.IsOn(AutomaticFeatureIds.SelfMaintenance) == false || !_onAcPower() || _idleTime() < _timings.IdleFor)
        {
            return false;
        }

        if (LoadState().LastRun is { } last)
        {
            var since = _utcNow() - last;
            if (since >= TimeSpan.Zero && since < _timings.RunEvery)
            {
                return false;
            }
        }

        if (!await _one.WaitAsync(0, ct).ConfigureAwait(false))
        {
            return false; // a run is going on
        }

        try
        {
            using var job = _work?.Begin(Title);
            var paused = job?.Paused ?? CancellationToken.None;
            _log?.Log(LogLevel.Info, "Self-maintenance: the PC is idle and on mains power; clearing the app's own leftovers.");
            var result = await Task.Run(
                () => Clear(() => ct.IsCancellationRequested || paused.IsCancellationRequested || !_onAcPower()),
                ct).ConfigureAwait(false);
            Finish(result);
            return true;
        }
        finally
        {
            _one.Release();
        }
    }

    public async Task<SelfMaintenanceResult> RunNowAsync(CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var job = _work?.Begin(Title);
            _log?.Log(LogLevel.Info, "Self-maintenance: clearing the app's own leftovers now (asked for).");
            var result = await Task.Run(() => Clear(() => cancellationToken.IsCancellationRequested), cancellationToken)
                .ConfigureAwait(false);
            Finish(result);
            return result;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>The three steps, each on its own; <paramref name="stop"/> is asked between files.</summary>
    private SelfMaintenanceResult Clear(Func<bool> stop)
    {
        var stopper = new Stopper(stop);
        var logs = Step("logs", ClearLogs, stopper);
        var temp = Step("temporary files", ClearTemp, stopper);
        var index = Step("index files", ClearIndexLeftovers, stopper);
        var complete = !stopper.Hit;
        return new SelfMaintenanceResult(
            _utcNow(),
            logs.Items + temp.Items + index.Items,
            logs.Bytes + temp.Bytes + index.Bytes,
            Describe(logs, temp, index, complete),
            logs,
            temp,
            index,
            complete);
    }

    private SelfMaintenanceStep Step(string what, Func<Stopper, SelfMaintenanceStep> step, Stopper stop)
    {
        if (stop.Now())
        {
            return SelfMaintenanceStep.None;
        }

        try
        {
            return step(stop);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Log(LogLevel.Warning, $"Self-maintenance: the {what} could not be checked: {ex.Message}");
            return new SelfMaintenanceStep(0, 0, 0, ex.Message);
        }
    }

    /// <summary>Step 1: logs older than 30 days, then the oldest while all logs are over the size cap.</summary>
    internal SelfMaintenanceStep ClearLogs(Stopper stop)
    {
        if (!Directory.Exists(_logsFolder))
        {
            return SelfMaintenanceStep.None;
        }

        var now = _utcNow();
        var files = new DirectoryInfo(_logsFolder).EnumerateFiles("*", TopLevel)
            .Where(f => FileSystemName.MatchesSimpleExpression(LogPattern, f.Name, ignoreCase: true))
            .OrderBy(f => f.LastWriteTimeUtc)
            .ToList();
        if (files.Count == 0)
        {
            return SelfMaintenanceStep.None;
        }

        var newest = files[^1];
        bool Kept(FileInfo f) => ReferenceEquals(f, newest) || f.LastWriteTimeUtc > now - LogRecent;

        int items = 0, skipped = 0;
        long bytes = 0, total = files.Sum(f => f.Length);
        var left = new List<FileInfo>();
        foreach (var file in files)
        {
            if (stop.Now())
            {
                return new SelfMaintenanceStep(items, bytes, skipped, null);
            }

            if (!Kept(file) && file.LastWriteTimeUtc < now - LogMaxAge)
            {
                var size = file.Length;
                if (TryDeleteFile(file, "old log"))
                {
                    items++;
                    bytes += size;
                    total -= size;
                }
                else
                {
                    skipped++;
                }

                continue;
            }

            left.Add(file);
        }

        foreach (var file in left)
        {
            if (total <= LogCap || stop.Now())
            {
                break;
            }

            if (Kept(file))
            {
                continue;
            }

            var size = file.Length;
            if (TryDeleteFile(file, $"log (all logs were over {SpaceWatchService.Size(LogCap)})"))
            {
                items++;
                bytes += size;
                total -= size;
            }
            else
            {
                skipped++;
            }
        }

        return new SelfMaintenanceStep(items, bytes, skipped, null);
    }

    /// <summary>Step 2: the app's own folders and files at the top of the temporary folder, older than 2 days.</summary>
    internal SelfMaintenanceStep ClearTemp(Stopper stop)
    {
        if (!Directory.Exists(_tempFolder))
        {
            return SelfMaintenanceStep.None;
        }

        var cutoff = _utcNow() - TempMinAge;
        int items = 0, skipped = 0;
        long bytes = 0;
        foreach (var entry in new DirectoryInfo(_tempFolder).EnumerateFileSystemInfos("*", TopLevel).ToList())
        {
            if (stop.Now())
            {
                break;
            }

            var isFolder = entry is DirectoryInfo;
            if (!IsAppTempEntry(entry.Name, isFolder) || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue; // not the app's, or a link the app never makes
            }

            if (!isFolder)
            {
                if (Newest(entry) >= cutoff)
                {
                    continue;
                }

                var size = ((FileInfo)entry).Length;
                if (TryDeleteFile((FileInfo)entry, "leftover temporary file"))
                {
                    items++;
                    bytes += size;
                }
                else
                {
                    skipped++;
                }

                continue;
            }

            var folder = (DirectoryInfo)entry;
            if (NewestInFolder(folder) >= cutoff)
            {
                continue; // still in use, or just made
            }

            var (files, freed, failed) = DeleteTree(folder, stop);
            bytes += freed;
            if (failed == 0 && !Directory.Exists(folder.FullName))
            {
                items++;
                _log?.Log(LogLevel.Info, $"Self-maintenance: deleted leftover temporary folder {folder.FullName} ({files} files, {SpaceWatchService.Size(freed)}).");
            }
            else
            {
                skipped++;
                _log?.Log(LogLevel.Info, $"Self-maintenance: left part of temporary folder {folder.FullName} ({failed} items in use or not accessible; {files} files, {SpaceWatchService.Size(freed)} deleted); tried again next time.");
            }
        }

        return new SelfMaintenanceStep(items, bytes, skipped, null);
    }

    /// <summary>Step 3: <c>*.damaged</c> older than 14 days and <c>*.tmp</c> older than a day, next to the indexes
    /// and in the catalogs folder.</summary>
    internal SelfMaintenanceStep ClearIndexLeftovers(Stopper stop)
    {
        var now = _utcNow();
        int items = 0, skipped = 0;
        long bytes = 0;
        foreach (var folder in new[] { _indexFolder, Path.Combine(_indexFolder, "catalogs") })
        {
            if (!Directory.Exists(folder))
            {
                continue;
            }

            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", TopLevel).ToList())
            {
                if (stop.Now())
                {
                    return new SelfMaintenanceStep(items, bytes, skipped, null);
                }

                var ext = file.Extension;
                var minAge = ext.Equals(".damaged", StringComparison.OrdinalIgnoreCase) ? DamagedMinAge
                    : ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ? TmpMinAge
                    : (TimeSpan?)null;
                if (minAge == null || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.LastWriteTimeUtc >= now - minAge.Value)
                {
                    continue;
                }

                var size = file.Length;
                if (TryDeleteFile(file, ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase) ? "half-written index file" : "damaged index file set aside"))
                {
                    items++;
                    bytes += size;
                }
                else
                {
                    skipped++;
                }
            }
        }

        return new SelfMaintenanceStep(items, bytes, skipped, null);
    }

    /// <summary>Whether a top-level entry of the temporary folder is one the app leaves there.</summary>
    internal static bool IsAppTempEntry(string name, bool isFolder)
    {
        if (name.Equals(WimFolderName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var patterns = isFolder ? TempFolderPatterns : TempFilePatterns;
        return patterns.Any(p => FileSystemName.MatchesSimpleExpression(p, name, ignoreCase: true));
    }

    /// <summary>The later of the entry's last write and creation times (an extracted file keeps an old write time
    /// but has a new creation time).</summary>
    private static DateTime Newest(FileSystemInfo entry) =>
        entry.LastWriteTimeUtc > entry.CreationTimeUtc ? entry.LastWriteTimeUtc : entry.CreationTimeUtc;

    /// <summary>The newest time of the folder and everything inside it (links are neither followed nor counted).</summary>
    private static DateTime NewestInFolder(DirectoryInfo folder)
    {
        var newest = Newest(folder);
        var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var entry in folder.EnumerateFileSystemInfos("*", all))
        {
            var time = Newest(entry);
            if (time > newest)
            {
                newest = time;
            }
        }

        return newest;
    }

    /// <summary>Deletes a folder file by file, so a file in use leaves only itself and its folders behind. Links
    /// are removed as links; what they point to is never touched.</summary>
    private (int Files, long Bytes, int Failed) DeleteTree(DirectoryInfo folder, Stopper stop)
    {
        int files = 0, failed = 0;
        long bytes = 0;
        foreach (var entry in folder.EnumerateFileSystemInfos("*", TopLevel).ToList())
        {
            if (stop.Now())
            {
                return (files, bytes, failed + 1);
            }

            try
            {
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (entry is DirectoryInfo)
                    {
                        Directory.Delete(entry.FullName, recursive: false); // removes the link only
                    }
                    else
                    {
                        File.Delete(entry.FullName);
                    }
                }
                else if (entry is DirectoryInfo sub)
                {
                    var (f, b, x) = DeleteTree(sub, stop);
                    files += f;
                    bytes += b;
                    failed += x;
                }
                else
                {
                    var file = (FileInfo)entry;
                    var size = file.Length;
                    ClearReadOnly(file);
                    file.Delete();
                    files++;
                    bytes += size;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        if (failed == 0)
        {
            try
            {
                folder.Delete(recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed++;
            }
        }

        return (files, bytes, failed);
    }

    /// <summary>Deletes one file and logs it; a file in use or not accessible is logged and left.</summary>
    private bool TryDeleteFile(FileInfo file, string what)
    {
        var size = file.Length;
        try
        {
            ClearReadOnly(file);
            file.Delete();
            _log?.Log(LogLevel.Info, $"Self-maintenance: deleted {what} {file.FullName} ({SpaceWatchService.Size(size)}).");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Info, $"Self-maintenance: left {what} {file.FullName}: {ex.Message} Tried again next time.");
            return false;
        }
    }

    private static void ClearReadOnly(FileInfo file)
    {
        if ((file.Attributes & FileAttributes.ReadOnly) != 0)
        {
            file.Attributes &= ~FileAttributes.ReadOnly;
        }
    }

    /// <summary>"Cleared 12 old logs (84 MB), 3 leftover temp items (1.2 GB)", or "Nothing to clear".</summary>
    internal static string Describe(SelfMaintenanceStep logs, SelfMaintenanceStep temp, SelfMaintenanceStep index, bool complete)
    {
        static string Count(int n, string one) => n == 1 ? $"1 {one}" : $"{n} {one}s";

        var parts = new List<string>();
        if (logs.Items > 0)
        {
            parts.Add($"{Count(logs.Items, "old log")} ({SpaceWatchService.Size(logs.Bytes)})");
        }

        if (temp.Items > 0 || temp.Bytes > 0)
        {
            parts.Add($"{Count(temp.Items, "leftover temp item")} ({SpaceWatchService.Size(temp.Bytes)})");
        }

        if (index.Items > 0)
        {
            parts.Add($"{Count(index.Items, "set-aside index file")} ({SpaceWatchService.Size(index.Bytes)})");
        }

        var text = parts.Count == 0 ? "Nothing to clear" : "Cleared " + string.Join(", ", parts);
        var skipped = logs.Skipped + temp.Skipped + index.Skipped;
        if (skipped > 0)
        {
            text += $"; {skipped} in use, left for next time";
        }

        var failed = new[] { ("logs", logs), ("temp files", temp), ("index files", index) }
            .Where(s => s.Item2.Problem != null)
            .Select(s => s.Item1)
            .ToList();
        if (failed.Count > 0)
        {
            text += $"; {string.Join(" and ", failed)} could not be checked";
        }

        if (!complete)
        {
            text += "; stopped early, the rest is done next time";
        }

        return text;
    }

    /// <summary>Remembers the run (a full run counts for the day), logs it, and tells the Automatic page.</summary>
    private void Finish(SelfMaintenanceResult result)
    {
        lock (_stateGate)
        {
            var state = LoadState();
            state.Last = result;
            if (result.Complete)
            {
                state.LastRun = result.Ran;
            }

            try
            {
                SettingsFile.Save(_statePath, JsonSerializer.Serialize(state, Json));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Log(LogLevel.Warning, $"Self-maintenance: the last run could not be remembered: {ex.Message}");
            }
        }

        _log?.Log(LogLevel.Info, $"Self-maintenance: {result.Summary}.");
        try
        {
            _features?.Report(AutomaticFeatureIds.SelfMaintenance, result.Summary);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Log(LogLevel.Warning, $"Self-maintenance: the result could not be shown: {ex.Message}");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private State LoadState()
    {
        lock (_stateGate)
        {
            if (_state != null)
            {
                return _state;
            }

            try
            {
                _state = SettingsFile.Load(_statePath, text => JsonSerializer.Deserialize<State>(text, Json), _log) ?? new State();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Log(LogLevel.Warning, $"Self-maintenance: the last run could not be read: {ex.Message}");
                _state = new State();
            }

            return _state;
        }
    }

    /// <summary>Time since the last keyboard or mouse input in this session.</summary>
    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Time)) : TimeSpan.Zero;
    }

    /// <summary>On mains power; an unknown state counts as mains (desktops without a battery).</summary>
    private static bool OnAcPower() => !(GetSystemPowerStatus(out var s) && s.ACLineStatus == 0);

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

    /// <summary>The last run, kept in <c>self-maintenance.json</c>.</summary>
    private sealed class State
    {
        public DateTime? LastRun { get; set; }

        public SelfMaintenanceResult? Last { get; set; }
    }

    /// <summary>Asks whether to stop, and remembers once it said yes.</summary>
    internal sealed class Stopper(Func<bool> stop)
    {
        public bool Hit { get; private set; }

        public bool Now() => Hit || (Hit = stop());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
