using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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

/// <summary>Timings of <see cref="DriveHealthService"/>; tests use short ones.</summary>
public sealed record DriveHealthTimings(TimeSpan StartDelay, TimeSpan Interval)
{
    /// <summary>Five minutes after start, then every 6 hours.</summary>
    public static DriveHealthTimings Default { get; } = new(TimeSpan.FromMinutes(5), TimeSpan.FromHours(6));
}

/// <summary>
/// Health watch (2.3, plan Z16). Windows reports drive failure late or not at all. Every 6 hours while the app runs
/// (the first check 5 minutes after start) it reads each disk's health and SMART verdict from WMI, failing-drive signs
/// from the System event log of the last 7 days (bad blocks, retries, resets, a damaged file system) and the dirty bit
/// of each NTFS volume (<see cref="DriveHealthReader"/>), and rates each disk (<see cref="DriveHealthRules"/>). A disk
/// that may fail gets one notice that names it and what to back up first, at most once in 3 days per disk (remembered
/// in <c>%LOCALAPPDATA%\Winhance\drive-health.json</c>). No window, no question, read-only; a log line per finding.
/// A drive whose health cannot be read is "unknown", never "healthy". <c>WINHANCE_HEALTH_WATCH=0</c> turns it off.
/// </summary>
public sealed class DriveHealthService : IDriveHealthService, IHostedService, IDisposable
{
    /// <summary>A disk gets at most one notice in this time.</summary>
    public static readonly TimeSpan NoticeEvery = TimeSpan.FromDays(3);

    /// <summary>Measuring the folders to back up stops after this long (the rest says "size unknown").</summary>
    public static readonly TimeSpan MeasureBudget = TimeSpan.FromSeconds(15);

    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly IAutomaticFeatures? _features;
    private readonly IBackgroundWork? _work;
    private readonly DriveHealthTimings _timings;
    private readonly string _statePath;
    private readonly Func<CancellationToken, DriveHealthInputs> _read;
    private readonly Func<DriveHealth, CancellationToken, IReadOnlyList<BackupCandidate>> _whatToBackUp;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _problemsLogged = new(StringComparer.Ordinal);
    private HealthState? _state;
    private Task? _loop;
    private int _disposed;

    /// <param name="read">Reads disks, volumes and events (the real <see cref="DriveHealthReader"/> by default).</param>
    /// <param name="whatToBackUp">The folders to back up first from a failing disk, measured (known folders and
    /// top-level folders of the disk by default).</param>
    public DriveHealthService(
        INoticeService? notices,
        ILogService? log = null,
        IAutomaticFeatures? features = null,
        IBackgroundWork? work = null,
        DriveHealthTimings? timings = null,
        string? statePath = null,
        Func<CancellationToken, DriveHealthInputs>? read = null,
        Func<DriveHealth, CancellationToken, IReadOnlyList<BackupCandidate>>? whatToBackUp = null,
        Func<DateTime>? utcNow = null)
    {
        _notices = notices;
        _log = log;
        _features = features;
        _work = work;
        _timings = timings ?? DriveHealthTimings.Default;
        _statePath = statePath ?? DefaultStatePath;
        _read = read ?? DriveHealthReader.Read;
        _whatToBackUp = whatToBackUp ?? WhatToBackUp;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_HEALTH_WATCH") is not "0";

    /// <summary><c>%LOCALAPPDATA%\Winhance\drive-health.json</c>.</summary>
    public static string DefaultStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "drive-health.json");

    public DriveHealthReport Current { get; private set; } = DriveHealthReport.Empty;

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

                if (_features?.IsOn(AutomaticFeatureIds.HealthWatch) != false)
                {
                    try
                    {
                        await CheckNowAsync(ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // A background job never shows an error; the next check tries again.
                        _log?.Log(LogLevel.Warning, $"Health watch: check failed: {ex.Message}");
                    }
                }

                await Task.Delay(_timings.Interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    public async Task<DriveHealthReport> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var report = await Task.Run(() => Check(cancellationToken), cancellationToken).ConfigureAwait(false);
            Current = report;
            _features?.Report(AutomaticFeatureIds.HealthWatch, DriveHealthRules.Summary(report));
            Changed?.Invoke(this, EventArgs.Empty);
            return report;
        }
        finally
        {
            _one.Release();
        }
    }

    private DriveHealthReport Check(CancellationToken ct)
    {
        var inputs = _read(ct);
        var now = _utcNow();
        foreach (var problem in inputs.Problems)
        {
            // What cannot be read (no SMART on NVMe, a VM) is noted once per run of the app, not every 6 hours.
            if (_problemsLogged.Add(problem))
            {
                _log?.Log(LogLevel.Info, $"Health watch: could not read {problem}");
            }
        }

        var report = DriveHealthRules.Build(inputs, now);
        foreach (var disk in report.Disks)
        {
            foreach (var sign in disk.State is DriveHealthState.Warning or DriveHealthState.Watch ? disk.Signs : Array.Empty<string>())
            {
                _log?.Log(
                    disk.State == DriveHealthState.Warning ? LogLevel.Warning : LogLevel.Info,
                    $"Health watch: {disk.Label} '{disk.Name}': {sign}");
            }
        }

        _log?.Log(LogLevel.Info, $"Health watch: {DriveHealthRules.Summary(report)}");

        var state = _state ??= LoadState();
        var changed = false;
        foreach (var disk in report.Disks.Where(d => d.State == DriveHealthState.Warning && d.Number != DriveHealth.UnnamedDisk))
        {
            var key = DriveHealthRules.DiskKey(disk);
            if (!MayNotify(state.Notified.TryGetValue(key, out var last) ? last : null, now))
            {
                continue;
            }

            IReadOnlyList<BackupCandidate> folders;
            try
            {
                folders = _whatToBackUp(disk, ct);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                folders = Array.Empty<BackupCandidate>();
            }

            var notice = DriveHealthRules.FailingNotice(disk, folders);
            _log?.Log(LogLevel.Warning, $"Health watch: {notice.Title}. {notice.Message}");
            _notices?.Post(notice);
            state.Notified[key] = now;
            changed = true;
        }

        foreach (var old in state.Notified.Where(kv => now - kv.Value > TimeSpan.FromDays(30)).Select(kv => kv.Key).ToList())
        {
            state.Notified.Remove(old);
            changed = true;
        }

        if (changed)
        {
            try
            {
                SettingsFile.Save(_statePath, JsonSerializer.Serialize(state));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Kept in memory; the next check writes it.
                _log?.Log(LogLevel.Warning, $"Health watch: could not save {Path.GetFileName(_statePath)}: {ex.Message}");
            }
        }

        return report;
    }

    /// <summary>A disk may get a notice when it never had one, or its last is <see cref="NoticeEvery"/> old.</summary>
    internal static bool MayNotify(DateTime? lastNotice, DateTime utcNow) =>
        lastNotice is not { } last || utcNow - last >= NoticeEvery;

    private HealthState LoadState()
    {
        try
        {
            return SettingsFile.Load(_statePath, text => JsonSerializer.Deserialize<HealthState>(text), _log) ?? new HealthState();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Health watch: could not read {Path.GetFileName(_statePath)}: {ex.Message}");
            return new HealthState();
        }
    }

    /// <summary>The user's known folders on the disk, or its top-level folders, measured within
    /// <see cref="MeasureBudget"/>, in backup order.</summary>
    private static IReadOnlyList<BackupCandidate> WhatToBackUp(DriveHealth disk, CancellationToken ct)
    {
        var deadline = Stopwatch.StartNew();
        var known = KnownFolders()
            .Where(k => !string.IsNullOrEmpty(k.Path) && Directory.Exists(k.Path))
            .Select(k => new BackupCandidate(k.Name, k.Path, null))
            .ToList();
        var order = DriveHealthRules.BackupOrder(disk.Letters, known, Array.Empty<BackupCandidate>());
        if (order.Count > 0)
        {
            return order.Select(f => f with { Size = Measure(f.Path, deadline, ct) }).ToList();
        }

        var top = new List<BackupCandidate>();
        foreach (var letter in disk.Letters)
        {
            try
            {
                foreach (var dir in new DirectoryInfo(letter + "\\").EnumerateDirectories())
                {
                    if ((dir.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) == 0
                        && !DriveHealthRules.SystemFolders.Contains(dir.Name))
                    {
                        top.Add(new BackupCandidate(dir.FullName, dir.FullName, null));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A volume that cannot be listed: nothing to name on it.
            }
        }

        return DriveHealthRules.BackupOrder(disk.Letters, Array.Empty<BackupCandidate>(), top.Select(f => f with { Size = Measure(f.Path, deadline, ct) }).ToList());
    }

    /// <summary>Documents, Desktop, Pictures, Videos, Music and Downloads of the user running the app.</summary>
    private static IEnumerable<(string Name, string Path)> KnownFolders()
    {
        yield return ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
        yield return ("Desktop", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        yield return ("Pictures", Environment.GetFolderPath(Environment.SpecialFolder.MyPictures));
        yield return ("Videos", Environment.GetFolderPath(Environment.SpecialFolder.MyVideos));
        yield return ("Music", Environment.GetFolderPath(Environment.SpecialFolder.MyMusic));
        yield return ("Downloads", DownloadsFolder());
    }

    private static string DownloadsFolder()
    {
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        if (SHGetKnownFolderPath(downloads, 0, IntPtr.Zero, out var ptr) == 0)
        {
            try
            {
                var path = Marshal.PtrToStringUni(ptr);
                if (!string.IsNullOrEmpty(path))
                {
                    return path;
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>The bytes in a folder, or null when measuring would go past the budget.</summary>
    private static long? Measure(string path, Stopwatch elapsed, CancellationToken ct)
    {
        if (elapsed.Elapsed >= MeasureBudget)
        {
            return null;
        }

        try
        {
            long total = 0;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
            };
            var seen = 0;
            foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", options))
            {
                total += file.Length;
                if (++seen % 1000 == 0 && (elapsed.Elapsed >= MeasureBudget || ct.IsCancellationRequested))
                {
                    return null;
                }
            }

            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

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

    /// <summary>When each disk last got a notice (UTC), by <see cref="DriveHealthRules.DiskKey"/>.</summary>
    private sealed class HealthState
    {
        public Dictionary<string, DateTime> Notified { get; set; } = new(StringComparer.Ordinal);
    }
}
