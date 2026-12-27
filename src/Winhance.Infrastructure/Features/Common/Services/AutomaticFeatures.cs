using Winhance.Core.Features.Common.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Plan Z17 (C11, G15): the switch and last result of every automatic feature, remembered in
/// <c>%LOCALAPPDATA%\Winhance\automatic-features.json</c>, and a timed pause of all background work. A switch
/// change is saved at once; last results are saved at most every five minutes (and when the app closes), so a
/// feature that reports every minute does not write to the disk every minute. Thread-safe.
/// </summary>
public sealed class AutomaticFeatures : IAutomaticFeatures, IDisposable
{
    /// <summary>The features, in plan order: id, name, what it does by itself, where its results are.</summary>
    public static IReadOnlyList<(string Id, string Name, string What, string Where)> Catalog { get; } = new[]
    {
        (AutomaticFeatureIds.ContentIndex, "Search inside files stays current", "Saved documents become findable within a minute, without a Build click.", "Search → Inside files"),
        (AutomaticFeatureIds.IndexGuard, "Index self-check", "At start, the search indexes are checked; a damaged one is set aside and built again.", "Search"),
        (AutomaticFeatureIds.MemoryHistory, "Memory history and leaks", "Memory of every program is recorded every 30 s for 7 days; steady growth is flagged as a leak.", "Advanced Tools → Memory Cleaner"),
        (AutomaticFeatureIds.SpaceWatch, "Space watch", "Says days ahead when a drive will be full, and which folder grew fast.", "Space Recovery → Drive Atlas"),
        (AutomaticFeatureIds.DuplicateWatch, "Duplicate watch", "New downloads that are copies of files already on the PC are listed, never removed.", "Space Recovery → Duplicate Finder"),
        (AutomaticFeatureIds.DriveCatalog, "Offline drive catalog", "A USB drive is catalogued when plugged in and stays searchable after it is unplugged.", "Search → Catalogued drives"),
        (AutomaticFeatureIds.DeletedWatch, "Deleted-file safety net", "Files deleted in the last days are listed with their chance of recovery.", "Forensics → Recently deleted"),
        (AutomaticFeatureIds.DownloadsTidy, "Downloads tidy", "Sorts new downloads into folders by kind, with undo; it starts only after you accept its one-day trial.", "Smart Organizer → Downloads tidy"),
        (AutomaticFeatureIds.Autopilot, "Memory Autopilot", "Your rules trim memory, use Efficiency mode or lower the priority of background programs; each rule only watches for a day first.", "Advanced Tools → Memory Cleaner → Autopilot"),
        (AutomaticFeatureIds.ForegroundBoost, "Foreground boost", "Background work waits while a game or a full-screen program is in front.", "Settings"),
        (AutomaticFeatureIds.StartupWatch, "Startup watch", "Measures what each startup item cost at the last start and reports a new one the day it appears.", "Advanced Tools → Memory Cleaner → Startup"),
        (AutomaticFeatureIds.Tripwire, "Ransomware tripwire", "Raises an alert when many files are rewritten with random-looking contents in a short time.", "Forensics → Ransomware tripwire"),
        (AutomaticFeatureIds.WeeklyReport, "Weekly report", "Once a week: space returned, leaks found, what Autopilot did and undid.", "Space Recovery → Weekly report"),
        (AutomaticFeatureIds.SelfMaintenance, "Self-maintenance", "While the PC is idle on mains power, once a day: old Winhance logs, its leftover temporary folders and stale index copies are cleared.", "This page"),
        (AutomaticFeatureIds.HealthWatch, "Health watch", "Drive failure warnings, bad blocks and file-system errors raise one note that says what to back up first.", "This page"),
        (AutomaticFeatureIds.FolderRules, "Folder rules", "Your watch-folder rules move, copy or recycle matching files, with undo; each rule only shows what it would do until you accept its dry run.", "Smart Organizer → Folder rules"),
        (AutomaticFeatureIds.SearchAlerts, "Saved-search alerts", "A new file matching a saved search you asked to be told about raises one quiet notice.", "File Manager → Quick Access"),
        (AutomaticFeatureIds.AssistantProposals, "Assistant proposals", "Changes an assistant proposes are shown as a notice; nothing runs until you approve it.", "File Manager → notice → Assistant proposal"),
        (AutomaticFeatureIds.AgentWatch, "Agent watch", "Says once when a coding agent in a pinned project goes silent with locks, waits for something that will not come, or an evidence ledger is damaged.", "File Manager → Projects → Agents"),
    };

    private static readonly TimeSpan SaveResultsEvery = TimeSpan.FromMinutes(5);

    private readonly object _gate = new();
    private readonly string _file;
    private readonly IBackgroundWork? _work;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, Entry> _entries;
    private readonly Dictionary<string, (Func<bool> Get, Action<bool> Set)> _bound = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<Action<bool>>> _watchers = new(StringComparer.Ordinal);
    private readonly Timer _resumeTimer;
    private readonly Timer _saveTimer;
    private DateTime? _pausedUntil;
    private bool _dirty;
    private bool _saveQueued;
    private int _disposed;

    public AutomaticFeatures(IBackgroundWork? work = null, ILogService? log = null, string? stateFile = null, Func<DateTime>? utcNow = null)
    {
        _work = work;
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _file = stateFile ?? DefaultFile;
        _entries = Load(_file, log);
        _resumeTimer = new Timer(_ => ResumeIfDue(), null, Timeout.Infinite, Timeout.Infinite);
        _saveTimer = new Timer(_ => SaveResults(), null, Timeout.Infinite, Timeout.Infinite);
        if (_work != null)
        {
            _work.Changed += OnWorkChanged;
        }
    }

    /// <summary><c>%LOCALAPPDATA%\Winhance\automatic-features.json</c> (<c>WINHANCE_AUTOMATIC_FILE</c> in tests).</summary>
    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("WINHANCE_AUTOMATIC_FILE") is { Length: > 0 } f
            ? f
            : Path.Combine(AppDataPaths.Root, "automatic-features.json");

    public event EventHandler? Changed;

    public IReadOnlyList<AutomaticFeatureInfo> All
    {
        get
        {
            var list = new List<AutomaticFeatureInfo>(Catalog.Count);
            foreach (var (id, name, what, where) in Catalog)
            {
                Entry? e;
                lock (_gate)
                {
                    _entries.TryGetValue(id, out e);
                }

                list.Add(new AutomaticFeatureInfo(id, name, what, where, IsOn(id), e?.Result, e?.Ran));
            }

            return list;
        }
    }

    public DateTime? PausedUntil
    {
        get
        {
            lock (_gate)
            {
                return _pausedUntil;
            }
        }
    }

    /// <summary>Makes <paramref name="id"/>'s switch the feature's own setting (read and written through the
    /// delegates) instead of the stored one, for a feature that already had a switch elsewhere.</summary>
    public void Bind(string id, Func<bool> isOn, Action<bool> setOn)
    {
        ArgumentNullException.ThrowIfNull(isOn);
        ArgumentNullException.ThrowIfNull(setOn);
        lock (_gate)
        {
            _bound[id] = (isOn, setOn);
        }
    }

    /// <summary>Calls <paramref name="onChanged"/> with the new state each time <paramref name="id"/>'s switch is
    /// changed (for a feature that starts and stops rather than skipping its runs).</summary>
    public void Watch(string id, Action<bool> onChanged)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        lock (_gate)
        {
            if (!_watchers.TryGetValue(id, out var list))
            {
                _watchers[id] = list = new List<Action<bool>>();
            }

            list.Add(onChanged);
        }
    }

    public bool IsOn(string id)
    {
        Func<bool>? bound = null;
        lock (_gate)
        {
            if (_bound.TryGetValue(id, out var b))
            {
                bound = b.Get;
            }
            else
            {
                return !_entries.TryGetValue(id, out var e) || e.On != false;
            }
        }

        try
        {
            return bound();
        }
        catch (Exception ex)
        {
            _log?.Log(LogLevel.Warning, $"Automatic features: could not read the switch of {id}: {ex.Message}");
            return true;
        }
    }

    public void SetOn(string id, bool on)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Action<bool>? bound = null;
        Action<bool>[] watchers;
        lock (_gate)
        {
            if (_bound.TryGetValue(id, out var b))
            {
                bound = b.Set;
            }
            else
            {
                var e = Get(id);
                if (e.On == on || (e.On == null && on))
                {
                    return;
                }

                e.On = on;
                SaveLocked();
            }

            watchers = _watchers.TryGetValue(id, out var list) ? list.ToArray() : Array.Empty<Action<bool>>();
        }

        bound?.Invoke(on);
        _log?.Log(LogLevel.Info, $"Automatic features: {NameOf(id)} turned {(on ? "on" : "off")}.");
        foreach (var w in watchers)
        {
            try
            {
                w(on);
            }
            catch (Exception ex)
            {
                _log?.Log(LogLevel.Warning, $"Automatic features: {NameOf(id)} did not follow its switch: {ex.Message}");
            }
        }

        Raise();
    }

    public void Report(string id, string result)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (string.IsNullOrWhiteSpace(result))
        {
            return;
        }

        lock (_gate)
        {
            var e = Get(id);
            e.Result = result.Trim();
            e.Ran = _utcNow();
            _dirty = true;
            if (!_saveQueued && Volatile.Read(ref _disposed) == 0)
            {
                _saveQueued = true;
                _saveTimer.Change(SaveResultsEvery, Timeout.InfiniteTimeSpan);
            }
        }

        Raise();
    }

    public void PauseFor(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration));
        }

        var until = _utcNow() + duration;
        lock (_gate)
        {
            _pausedUntil = until;
        }

        _work?.Pause();
        _resumeTimer.Change(duration, Timeout.InfiniteTimeSpan);
        _log?.Log(LogLevel.Info, $"Automatic features: all background work paused until {until.ToLocalTime():t}.");
        Raise();
    }

    public void PauseUntilResumed()
    {
        lock (_gate)
        {
            _pausedUntil = null;
        }

        _resumeTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _work?.Pause();
        _log?.Log(LogLevel.Info, "Automatic features: all background work paused until resumed.");
        Raise();
    }

    public void ResumeAll()
    {
        lock (_gate)
        {
            _pausedUntil = null;
        }

        _resumeTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _work?.Resume();
        Raise();
    }

    /// <summary>Resumes when a timed pause is over (also called by its timer).</summary>
    internal void ResumeIfDue()
    {
        bool due;
        lock (_gate)
        {
            due = _pausedUntil is { } until && _utcNow() >= until;
        }

        if (due)
        {
            _log?.Log(LogLevel.Info, "Automatic features: the timed pause is over.");
            ResumeAll();
        }
    }

    /// <summary>Writes last results that are not saved yet (also called by the save timer).</summary>
    public void SaveResults()
    {
        lock (_gate)
        {
            _saveQueued = false;
            if (_dirty)
            {
                SaveLocked();
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_work != null)
        {
            _work.Changed -= OnWorkChanged;
        }

        _resumeTimer.Dispose();
        _saveTimer.Dispose();
        SaveResults();
    }

    /// <summary>A pause ended elsewhere (the strip's Resume button) also ends the timed one.</summary>
    private void OnWorkChanged(object? sender, EventArgs e)
    {
        bool ended;
        lock (_gate)
        {
            ended = _pausedUntil != null && _work is { IsPausedByUser: false };
            if (ended)
            {
                _pausedUntil = null;
            }
        }

        if (ended)
        {
            _resumeTimer.Change(Timeout.Infinite, Timeout.Infinite);
            Raise();
        }
    }

    private static string NameOf(string id) => Catalog.FirstOrDefault(c => c.Id == id).Name ?? id;

    private Entry Get(string id)
    {
        if (!_entries.TryGetValue(id, out var e))
        {
            _entries[id] = e = new Entry();
        }

        return e;
    }

    private void SaveLocked()
    {
        _dirty = false;
        try
        {
            SettingsFile.Save(_file, JsonSerializer.Serialize(_entries));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Automatic features: could not save {_file}: {ex.Message}");
        }
    }

    private static Dictionary<string, Entry> Load(string file, ILogService? log)
    {
        var loaded = SettingsFile.Load(file, j => JsonSerializer.Deserialize<Dictionary<string, Entry>>(j), log);
        return loaded == null
            ? new Dictionary<string, Entry>(StringComparer.Ordinal)
            : new Dictionary<string, Entry>(loaded.Where(p => p.Value != null), StringComparer.Ordinal);
    }

    private void Raise() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>What is stored per feature.</summary>
    public sealed class Entry
    {
        /// <summary>The switch; null when never changed (on).</summary>
        public bool? On { get; set; }

        public string? Result { get; set; }

        public DateTime? Ran { get; set; }
    }
}
