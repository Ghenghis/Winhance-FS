using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Win32;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>Timings of <see cref="StartupWatchService"/>; tests use short ones.</summary>
/// <param name="StartDelay">After the app is shown, before the first check.</param>
/// <param name="MeasureAfterSignIn">A boot is measured this long after sign-in (so its startup programs have started;
/// no sooner than <see cref="StartupBootCost.StartWindow"/>, the time a program may take to count as started by it).</param>
/// <param name="Interval">Between checks for new items.</param>
public sealed record StartupWatchTimings(TimeSpan StartDelay, TimeSpan MeasureAfterSignIn, TimeSpan Interval)
{
    /// <summary>Plan G11: between looks at whether the startup programs are used (in front, a window, CPU).</summary>
    public TimeSpan UseInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>What is learnt about use is written at most this often (and whenever an item's verdict changes).</summary>
    public TimeSpan UseSaveEvery { get; init; } = TimeSpan.FromMinutes(15);

    /// <summary>One minute after the app is shown, the boot once its start window is over, new items every hour.</summary>
    public static StartupWatchTimings Default { get; } = new(TimeSpan.FromMinutes(1), StartupBootCost.StartWindow, TimeSpan.FromHours(1));
}

/// <summary>
/// Startup watch (2.2, plan Z12, G11). Task Manager says "High impact" with no numbers and never says when something
/// new starts with Windows. This lists every startup item (<see cref="StartupList"/>), and once per sign-in, five
/// minutes after it, reads each item's program from its own process counters: how long after sign-in it started, its
/// CPU time and its peak memory (<see cref="StartupBootCost"/>); items it cannot measure say why. After that, once a
/// minute, it notes whether each measured program is used (plan G11: one of its windows in front, a window at all, CPU
/// after its first minutes), so the page can say "costs 4 s at boot, never used". The last 10 boots are
/// kept (<see cref="StartupWatchState"/>). Every hour it lists the items again; an item that was not there before gets
/// one quiet notice naming it, its program and its publisher, once (several at once share one notice; the arguments,
/// which may hold secrets, are shown only on the Startup page, never kept in notices or logs). Turning an item off or on is the user's action
/// only (<see cref="SetEnabledAsync"/>), written the way Task Manager writes it, logged, and reverted in one click; no
/// item is ever deleted. No window, no question. <c>WINHANCE_STARTUP_WATCH=0</c> turns the background part off.
/// </summary>
public sealed class StartupWatchService : IStartupWatchService, IHostedService, IDisposable
{
    /// <summary>One new item gets its own notice; more at once get one notice naming them all (the notice bar shows
    /// one at a time, so a second notice would replace the first).</summary>
    public const int MaxNoticesEach = 1;

    /// <summary>An item is shown as new for this long after it appeared.</summary>
    public static readonly TimeSpan NewFor = TimeSpan.FromDays(7);

    /// <summary>Windows logs its boot event once the boot has settled, which on a busy PC takes over half an hour.</summary>
    internal static readonly TimeSpan BootEventWithin = TimeSpan.FromHours(2);

    /// <summary>Background notices: long enough to be shown even while Winhance is in front.</summary>
    private static readonly TimeSpan NoticeElapsed = TimeSpan.FromDays(1);

    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly IProgramKnowledgeService? _knowledge;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly string _path;
    private readonly Lazy<StartupLocations> _where;
    private readonly StartupWatchTimings _timings;
    private readonly IStartupProbe _probe;
    private readonly IStartupUseProbe _useProbe;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private StartupWatchState? _state;
    private Task? _loop;
    private Task? _useLoop;
    private DateTime _useSaved = DateTime.MinValue;
    private int _disposed;

    public StartupWatchService(
        INoticeService? notices,
        ILogService? log = null,
        IProgramKnowledgeService? knowledge = null,
        IBackgroundWork? work = null,
        string? stateFile = null,
        StartupLocations? locations = null,
        StartupWatchTimings? timings = null,
        IStartupProbe? probe = null,
        Func<DateTime>? utcNow = null,
        IAutomaticFeatures? features = null,
        IStartupUseProbe? useProbe = null)
    {
        _useProbe = useProbe ?? new SystemStartupUseProbe();
        _features = features;
        _notices = notices;
        _log = log;
        _knowledge = knowledge;
        _work = work;
        _path = stateFile ?? StartupWatchState.DefaultPath;
        _where = new Lazy<StartupLocations>(() => locations ?? StartupLocations.System());
        _timings = timings ?? StartupWatchTimings.Default;
        _probe = probe ?? new SystemStartupProbe();
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_STARTUP_WATCH") is not "0";

    /// <summary>Gets where the state is saved.</summary>
    public string StatePath => _path;

    public StartupWatchReport Current { get; private set; } = StartupWatchReport.Empty;

    public event EventHandler? Changed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled && _loop == null)
        {
            _loop = Task.Run(() => RunAsync(_stop.Token));
            _useLoop = Task.Run(() => UseLoopAsync(_stop.Token));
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
                await Task.WhenAll(_loop, _useLoop ?? Task.CompletedTask).WaitAsync(cancellationToken).ConfigureAwait(false);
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
                    if (_features?.IsOn(AutomaticFeatureIds.StartupWatch) != false)
                    {
                        await CheckNowAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A background job never shows an error; the next check tries again.
                    _log?.Log(LogLevel.Warning, $"Startup watch: check failed: {ex.Message}");
                }

                await Task.Delay(NextDelay(), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>
    /// Plan G11: once a minute, whether each measured startup program is used: one of its windows in front, a window
    /// at all, CPU time after its first minutes. Hidden and silent; skipped while paused or switched off.
    /// </summary>
    private async Task UseLoopAsync(CancellationToken ct)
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
                    if (_features?.IsOn(AutomaticFeatureIds.StartupWatch) != false)
                    {
                        await LookAtUseAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log?.Log(LogLevel.Warning, $"Startup watch: a look at startup programs in use failed: {ex.Message}");
                }

                await Task.Delay(_timings.UseInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>
    /// One look at whether this boot's startup programs are used (plan G11). True when an item's verdict changed (the
    /// page is told then). Only the programs this sign-in started are followed: one the user starts later by hand is
    /// another process. A gap between looks (Winhance closed, the PC asleep) counts as one interval.
    /// </summary>
    internal async Task<bool> LookAtUseAsync(CancellationToken cancellationToken = default)
    {
        bool changed;
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            changed = await Task.Run(LookAtUse, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }

        if (changed)
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }

        return changed;
    }

    private bool LookAtUse()
    {
        var state = LoadState();
        var signIn = _probe.SignInUtc();
        var boot = state.BootAt(signIn);
        var items = Current.Items.ToDictionary(r => r.Item.Key, r => r.Item, StringComparer.OrdinalIgnoreCase);
        if (boot == null || items.Count == 0)
        {
            return false;
        }

        var watched = boot.Costs.Where(c => c.Value.State == StartupCostState.Measured && items.ContainsKey(c.Key)).ToList();
        if (watched.Count == 0)
        {
            return false;
        }

        var now = _utcNow();
        var names = watched.Select(c => Path.GetFileName(items[c.Key].ProgramPath!)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var processes = _probe.Processes(names);
        var bootUtc = _probe.BootUtc();
        var front = _useProbe.ForegroundProcessId();
        var windows = _useProbe.ProcessesWithWindow();
        var uses = new Dictionary<string, StartupUse>(boot.Use ?? new Dictionary<string, StartupUse>(), StringComparer.OrdinalIgnoreCase);
        var verdictChanged = false;
        foreach (var (key, cost) in watched)
        {
            var mine = StartupBootCost.StartedBy(items[key], processes, signIn, bootUtc);
            var cpuNow = TimeSpan.FromTicks(mine.Sum(p => p.CpuTime?.Ticks ?? 0));
            var ids = mine.Select(p => p.Id).ToHashSet();
            uses.TryGetValue(key, out var before);
            var use = Step(before, cost, cpuNow, ids.Contains(front), ids.Overlaps(windows), now, _timings.UseInterval);
            uses[key] = use;
            verdictChanged |= before == null ? use.Verdict != StartupUseVerdict.NotKnownYet : before.Verdict != use.Verdict;
        }

        var index = state.Boots.IndexOf(boot);
        state.Boots[index] = boot with { Use = uses };
        if (verdictChanged || now - _useSaved >= _timings.UseSaveEvery)
        {
            if (TrySave(state) is { } problem)
            {
                _log?.Log(LogLevel.Warning, $"Startup watch: {problem}");
            }
            else
            {
                _useSaved = now;
            }
        }

        // The page reads the figures from the report; the item list itself did not change.
        var lastUse = state.Boots[^1].Use;
        Current = Current with
        {
            Items = Current.Items.Select(r => r with { LastUse = lastUse != null && lastUse.TryGetValue(r.Item.Key, out var u) ? u : null }).ToList(),
            Boots = state.Boots.ToList(),
        };
        return verdictChanged;
    }

    /// <summary>One look at an item's program added to what was seen before.</summary>
    /// <param name="before">What earlier looks saw; null at the first.</param>
    /// <param name="cost">Its boot cost (its CPU time then is where "after its start" begins).</param>
    /// <param name="cpuNow">CPU time its processes used so far.</param>
    internal static StartupUse Step(StartupUse? before, StartupCost cost, TimeSpan cpuNow, bool inFront, bool hasWindow, DateTime nowUtc, TimeSpan interval)
    {
        TimeSpan counted;
        if (before == null)
        {
            counted = interval;
        }
        else
        {
            var elapsed = nowUtc - before.LastLookUtc;
            counted = elapsed <= TimeSpan.Zero ? TimeSpan.Zero : elapsed > interval * 3 ? interval : elapsed;
        }

        var baseline = before?.CpuBaseline ?? cost.CpuTime ?? cpuNow;
        var after = cpuNow - baseline;
        var cpuAfter = before == null ? (after > TimeSpan.Zero ? after : TimeSpan.Zero) : (after > before.CpuAfterStart ? after : before.CpuAfterStart);
        return new StartupUse(
            (before?.Watched ?? TimeSpan.Zero) + counted,
            (before?.ForegroundTime ?? TimeSpan.Zero) + (inFront ? counted : TimeSpan.Zero),
            (before?.HadWindow ?? false) || hasWindow,
            cpuAfter)
        {
            CpuBaseline = baseline,
            LastLookUtc = nowUtc,
        };
    }

    /// <summary>The interval, or less when this boot is not measured yet and its time comes sooner.</summary>
    internal TimeSpan NextDelay()
    {
        try
        {
            var signIn = _probe.SignInUtc();
            if (Current.Boots.Any(b => (b.SignInUtc - signIn).Duration() < TimeSpan.FromSeconds(5)))
            {
                return _timings.Interval;
            }

            var due = signIn + _timings.MeasureAfterSignIn - _utcNow() + TimeSpan.FromSeconds(5);
            return due > TimeSpan.Zero && due < _timings.Interval ? due : _timings.Interval;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return _timings.Interval;
        }
    }

    public async Task<StartupWatchReport> CheckNowAsync(CancellationToken cancellationToken = default)
    {
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var report = await Task.Run(Check, cancellationToken).ConfigureAwait(false);
            Current = report;
        }
        finally
        {
            _one.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return Current;
    }

    /// <summary>Reads a <see cref="StartupApproved"/> value (tests make it fail or change it meanwhile).</summary>
    internal Func<RegistryKey, string, string, byte[]?> ReadApproved { get; set; } = StartupApproved.Read;

    private StartupWatchReport Check()
    {
        var now = _utcNow();
        var state = LoadState();
        if (Settle(state) && TrySave(state) is { } settleProblem)
        {
            _log?.Log(LogLevel.Warning, $"Startup watch: {settleProblem}");
        }

        var problems = new List<string>();
        var items = StartupList.Read(_where.Value, _knowledge, problems);
        var fresh = UpdateSeen(state, items, now);
        MeasureBoot(state, items, now, problems);

        foreach (var item in fresh)
        {
            state.Seen[item.Key].Notified = true;
        }

        var saveProblem = TrySave(state);
        if (saveProblem == null)
        {
            PostNotices(fresh);
        }
        else
        {
            // Not saved: no notice now (it would come again after a restart); the next check tries both again.
            foreach (var item in fresh)
            {
                state.Seen[item.Key].Notified = false;
            }

            problems.Add(saveProblem);
        }

        return BuildReport(state, items, now, problems);
    }

    /// <summary>Notes every item; returns those that need their "new" notice. At the first look nothing is new.</summary>
    private static List<StartupItem> UpdateSeen(StartupWatchState state, IReadOnlyList<StartupItem> items, DateTime now)
    {
        var first = state.FirstLookUtc == null;
        state.FirstLookUtc ??= now;
        var fresh = new List<StartupItem>();
        foreach (var item in items)
        {
            if (!state.Seen.TryGetValue(item.Key, out var seen))
            {
                seen = new SeenStartupItem { FirstSeenUtc = now, Notified = first };
                state.Seen[item.Key] = seen;
            }

            seen.Name = item.Name;
            if (now - seen.LastSeenUtc > TimeSpan.FromDays(1))
            {
                // Once a day is enough to know it is still there (and keeps the file unchanged in between).
                seen.LastSeenUtc = now;
            }
            if (!seen.Notified && now - seen.FirstSeenUtc < NewFor)
            {
                fresh.Add(item);
            }
        }

        state.Prune(now);
        return fresh;
    }

    /// <summary>Measures this sign-in's boot once, when it is due; fills in Windows' boot time when it is logged.</summary>
    private void MeasureBoot(StartupWatchState state, IReadOnlyList<StartupItem> items, DateTime now, List<string> problems)
    {
        DateTime signIn;
        try
        {
            signIn = _probe.SignInUtc();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            problems.Add($"The sign-in time could not be read, so this boot is not measured: {ex.Message}");
            return;
        }

        var boot = state.BootAt(signIn);
        if (boot == null && now >= signIn + _timings.MeasureAfterSignIn)
        {
            var names = items.Where(i => i.Enabled && StartupList.IsMeasurable(i.ProgramPath))
                .Select(i => Path.GetFileName(i.ProgramPath!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            IReadOnlyList<ProcessReading> processes;
            try
            {
                processes = names.Count == 0 ? Array.Empty<ProcessReading>() : _probe.Processes(names);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                problems.Add($"The running programs could not be read, so this boot is not measured: {ex.Message}");
                return;
            }

            var bootUtc = _probe.BootUtc();
            var costs = items.ToDictionary(
                i => i.Key,
                i => StartupBootCost.Measure(i, processes, signIn, now, bootUtc),
                StringComparer.OrdinalIgnoreCase);
            boot = new StartupBoot(signIn, now, null, costs);
            state.Boots.Add(boot);
            state.Boots.Sort((a, b) => a.SignInUtc.CompareTo(b.SignInUtc));
            var measured = costs.Values.Count(c => c.State == StartupCostState.Measured);
            _log?.Log(LogLevel.Info, $"Startup watch: measured the boot of {signIn.ToLocalTime():g}: {measured} of {costs.Count} startup items measured.");
        }

        // Windows logs the event after this boot started; one logged before it belongs to the boot before.
        if (boot is { BootDuration: null } && _probe.LastBootEvent() is { } logged
            && logged.LoggedUtc >= signIn - TimeSpan.FromMinutes(5) && logged.LoggedUtc <= signIn + BootEventWithin
            && logged.LoggedUtc >= _probe.BootUtc())
        {
            var index = state.Boots.IndexOf(boot);
            state.Boots[index] = boot with { BootDuration = logged.Duration };
        }
    }

    private void PostNotices(IReadOnlyList<StartupItem> fresh)
    {
        if (fresh.Count == 0)
        {
            return;
        }

        var notices = fresh.Count <= MaxNoticesEach
            ? fresh.Select(NewItemNotice).ToList()
            : new List<Notice> { ManyNewNotice(fresh) };
        foreach (var notice in notices)
        {
            _log?.Log(LogLevel.Info, $"Startup watch: {notice.Title}. {notice.Message}");
            _notices?.Post(notice);
        }
    }

    /// <summary>"New startup item: Foo": what runs (its program, without arguments), from where, who makes it.</summary>
    internal static Notice NewItemNotice(StartupItem item)
    {
        var message = $"{item.Name} now starts with Windows{(item.Enabled ? string.Empty : " (turned off)")}. "
            + $"Program: {item.ProgramPath ?? "unknown"}. Publisher: {item.Publisher ?? "unknown"}. Added in: {item.Location}. "
            + "Memory Cleaner → Startup shows its command, what it costs, and can turn it off.";
        var folder = item.ProgramPath is { } p && Path.GetDirectoryName(p) is { Length: > 0 } dir && Directory.Exists(dir) ? dir : null;
        return new Notice(NoticeKind.NewStartupItem, $"New startup item: {item.Name}", message, NoticeElapsed) { OpenPath = folder };
    }

    internal static Notice ManyNewNotice(IReadOnlyList<StartupItem> fresh)
    {
        var names = string.Join(", ", fresh.Select(i => $"{i.Name} ({i.Publisher ?? "publisher unknown"})"));
        return new Notice(
            NoticeKind.NewStartupItem,
            $"{fresh.Count} new startup items",
            $"These now start with Windows: {names}. Memory Cleaner → Startup shows their commands and costs, and can turn them off.",
            NoticeElapsed);
    }

    private StartupWatchReport BuildReport(StartupWatchState state, IReadOnlyList<StartupItem> items, DateTime now, IReadOnlyList<string> problems)
    {
        var boots = state.Boots.ToList();
        var reports = items.Select(item =>
        {
            var seen = state.Seen.TryGetValue(item.Key, out var s) ? s : new SeenStartupItem { FirstSeenUtc = now };
            var history = boots.Where(b => b.Costs.ContainsKey(item.Key)).Select(b => b.Costs[item.Key]).ToList();
            var last = boots.Count > 0 && boots[^1].Costs.TryGetValue(item.Key, out var c) ? c : null;
            var isNew = state.FirstLookUtc is { } first && seen.FirstSeenUtc > first && now - seen.FirstSeenUtc < NewFor;
            var use = boots.Count > 0 && boots[^1].Use is { } uses && uses.TryGetValue(item.Key, out var u) ? u : null;
            return new StartupItemReport(item, seen.FirstSeenUtc, isNew, last, history, StartupBootCost.TrendOf(history)) { LastUse = use };
        }).ToList();
        return new StartupWatchReport(reports, boots, state.Changes.Select(Copy).ToList(), now, problems.Count == 0 ? null : string.Join(" ", problems.Distinct()));
    }

    /// <summary>A change with its own byte arrays: what callers get can never change what a revert writes.</summary>
    private static StartupChange Copy(StartupChange change) => change with { Before = change.Before?.ToArray(), After = change.After?.ToArray() };

    // ---- Turning items off and on (the user's action only) ----

    public async Task<StartupChangeResult> SetEnabledAsync(string key, bool enabled, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        StartupChangeResult result;
        try
        {
            result = await Task.Run(() => SetEnabled(key, enabled), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private StartupChangeResult SetEnabled(string key, bool enabled)
    {
        if (StartupList.Toggleable(key) is not { } place)
        {
            return new StartupChangeResult(false, "Only Run items and Startup folder items can be turned off here; RunOnce values and scheduled tasks are listed only.", null);
        }

        var (spot, name) = place;
        var where = _where.Value;
        var root = StartupList.RootOf(where, spot);
        if (!Exists(where, spot, name))
        {
            return new StartupChangeResult(false, $"{name} is no longer there; nothing was changed.", null);
        }

        var state = LoadState();
        var display = state.Seen.TryGetValue(key, out var seen) && seen.Name.Length > 0 ? seen.Name : name;
        byte[]? before;
        try
        {
            before = ReadApproved(root, spot.ApprovedSub!, name);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return new StartupChangeResult(false, $"Could not read whether {display} is on: {ex.Message}", null);
        }

        if (StartupApproved.IsEnabled(before) == enabled)
        {
            // Changed elsewhere (Task Manager) since the page was filled: the page shows it as it is now.
            RefreshAfterChange(state);
            return new StartupChangeResult(true, $"{display} is already {(enabled ? "on" : "off")}.", null);
        }

        var after = enabled ? StartupApproved.EnabledValue() : StartupApproved.DisabledValue(_utcNow());
        var identity = StartupList.CommandOf(where, spot, name) is { } command ? StartupList.Fingerprint(command) : null;
        var change = new StartupChange(NewId(), _utcNow(), key, display, enabled, before, after, null, false, "pending", false) { Identity = identity };
        return Apply(state, root, spot, name, change, null, before);
    }

    public async Task<StartupChangeResult> RevertAsync(string changeId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(changeId);
        await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
        StartupChangeResult result;
        try
        {
            result = await Task.Run(() => Revert(changeId), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    private StartupChangeResult Revert(string changeId)
    {
        var state = LoadState();
        var change = state.Changes.LastOrDefault(c => c.Id == changeId);
        if (change is not { Done: true })
        {
            return new StartupChangeResult(false, "That change is not in the log, or it did not finish; there is nothing to put back.", null);
        }

        if (change.Reverted)
        {
            return new StartupChangeResult(false, $"The change to {change.Name} was already reverted.", null);
        }

        // Only the item's latest change can be put back; an older one would undo what was chosen after it.
        if (state.Changes.LastOrDefault(c => c.Done && string.Equals(c.Key, change.Key, StringComparison.OrdinalIgnoreCase)) is { } latest && latest.Id != change.Id)
        {
            return new StartupChangeResult(false, $"{change.Name} was changed again after that; only its latest change can be reverted.", null);
        }

        if (StartupList.Toggleable(change.Key) is not { } place)
        {
            return new StartupChangeResult(false, "That item cannot be changed here.", null);
        }

        var (spot, name) = place;
        var root = StartupList.RootOf(_where.Value, spot);

        // The value slot is the item's name; what runs from it may have been replaced (an installer writing a new
        // command, a new shortcut under the same name).
        var nowRuns = StartupList.CommandOf(_where.Value, spot, name);
        if (nowRuns == null)
        {
            return new StartupChangeResult(false, $"{change.Name} is no longer there; nothing was changed.", null);
        }

        if (change.Identity != null && StartupList.Fingerprint(nowRuns) != change.Identity)
        {
            return new StartupChangeResult(false, $"{change.Name} now runs something else than when it was changed; nothing was done.", null);
        }

        byte[]? current;
        try
        {
            current = ReadApproved(root, spot.ApprovedSub!, name);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            return new StartupChangeResult(false, $"Could not read whether {change.Name} is on: {ex.Message}", null);
        }

        if (!StartupApproved.Same(current, change.After))
        {
            return new StartupChangeResult(false, $"{change.Name} was changed since (in Task Manager, Settings or by another program); nothing was done.", null);
        }

        var revert = new StartupChange(NewId(), _utcNow(), change.Key, change.Name, StartupApproved.IsEnabled(change.Before), current, change.Before?.ToArray(), change.Id, false, "pending", false)
        {
            Identity = change.Identity ?? StartupList.Fingerprint(nowRuns),
        };
        return Apply(state, root, spot, name, revert, change, current);
    }

    /// <summary>
    /// Logs the change as pending and saves that first, writes the value, confirms it, then marks it done. The value is
    /// read again right before it is written: one changed meanwhile (Task Manager) is not overwritten. The registry has
    /// no compare-and-set, so a change landing between that read and the write is still possible (a very short window).
    /// </summary>
    private StartupChangeResult Apply(StartupWatchState state, RegistryKey root, StartupSpot spot, string name, StartupChange change, StartupChange? original, byte[]? expected)
    {
        var verb = original != null ? "revert" : change.Enable ? "turn on" : "turn off";
        state.Changes.Add(change);
        if (TrySave(state) is { } notSaved)
        {
            state.Changes.Remove(change);
            return new StartupChangeResult(false, $"Nothing was changed: the change log could not be saved ({notSaved}).", null);
        }

        bool ok;
        string result;
        try
        {
            if (!StartupApproved.Same(ReadApproved(root, spot.ApprovedSub!, name), expected))
            {
                ok = false;
                result = "not applied: it was changed elsewhere meanwhile";
            }
            else
            {
                StartupApproved.Write(root, spot.ApprovedSub!, name, change.After);
                try
                {
                    ok = StartupApproved.Same(ReadApproved(root, spot.ApprovedSub!, name), change.After);
                    result = ok ? "done" : "the value did not stay as written";
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    // Written, not confirmed: it stays pending and the next check confirms it (without writing again).
                    _log?.Log(LogLevel.Warning, $"Startup watch: {verb} {change.Name}: written, not confirmed yet: {ex.Message}");
                    TrySave(state);
                    RefreshAfterChange(state);
                    return new StartupChangeResult(false, $"{change.Name} was written but could not be read back ({ex.Message}); Winhance checks it again shortly.", Copy(change));
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            ok = false;
            result = ex.Message;
        }

        var done = change with { Done = ok, Result = result };
        state.Changes[state.Changes.IndexOf(change)] = done;
        if (ok && original != null && state.Changes.IndexOf(original) is var at && at >= 0)
        {
            state.Changes[at] = original with { Reverted = true };
        }

        _log?.Log(
            ok ? LogLevel.Info : LogLevel.Warning,
            $"Startup watch: {verb} {change.Name} ({spot.Label}, {name}): StartupApproved {Hex(change.Before)} -> {Hex(change.After)}: {result}.");
        var saveProblem = TrySave(state);
        RefreshAfterChange(state);

        if (!ok)
        {
            return new StartupChangeResult(false, $"Could not {verb} {change.Name}: {result}", Copy(done));
        }

        var message = original != null
            ? $"{change.Name} is back as it was ({(change.Enable ? "on" : "off")})."
            : change.Enable
                ? $"{change.Name} is turned on; it starts with Windows from the next sign-in."
                : $"{change.Name} is turned off; it will not start at the next sign-in. Revert puts it back.";
        if (saveProblem != null)
        {
            message += $" The change log could not be saved: {saveProblem}";
        }

        return new StartupChangeResult(true, message, Copy(done));
    }

    private void RefreshAfterChange(StartupWatchState state)
    {
        var problems = new List<string>();
        var items = StartupList.Read(_where.Value, _knowledge, problems);
        if (Current.Problem is { } earlier)
        {
            problems.Add(earlier);
        }

        Current = BuildReport(state, items, _utcNow(), problems);
    }

    private static bool Exists(StartupLocations where, StartupSpot spot, string name)
    {
        try
        {
            if (spot.IsFolder)
            {
                var folder = spot.UserFolder ? where.UserStartupFolder : where.CommonStartupFolder;
                return File.Exists(Path.Combine(folder, name));
            }

            using var key = StartupList.RootOf(where, spot).OpenSubKey(spot.RegistryPath!);
            return key?.GetValue(name) != null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException or ArgumentException)
        {
            return false;
        }
    }

    // ---- State ----

    /// <summary>Loads the state once; a change left pending by a stop is settled from what the registry holds now.</summary>
    private StartupWatchState LoadState()
    {
        if (_state != null)
        {
            return _state;
        }

        var state = StartupWatchState.Load(_path, _log);
        if (Settle(state) && TrySave(state) is { } problem)
        {
            _log?.Log(LogLevel.Warning, $"Startup watch: {problem}");
        }

        _state = state;
        return state;
    }

    /// <summary>
    /// Settles changes left pending (by a stop, or a write that could not be read back) from what the registry holds
    /// now; one whose value cannot be read stays pending for the next check. True when something was settled.
    /// </summary>
    private bool Settle(StartupWatchState state)
    {
        var settled = false;
        for (var i = 0; i < state.Changes.Count; i++)
        {
            var change = state.Changes[i];
            if (change.Done || change.Result != "pending")
            {
                continue;
            }

            var written = false;
            if (StartupList.Toggleable(change.Key) is { } place)
            {
                try
                {
                    written = StartupApproved.Same(ReadApproved(StartupList.RootOf(_where.Value, place.Spot), place.Spot.ApprovedSub!, place.Name), change.After);
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
                {
                    continue; // not known yet: asked again at the next check
                }
            }

            state.Changes[i] = change with
            {
                Done = written,
                Result = written ? "done (confirmed later)" : "did not finish (the value was not written)",
            };
            if (written && change.RevertOf != null && state.Changes.FindIndex(c => c.Id == change.RevertOf) is var at && at >= 0)
            {
                state.Changes[at] = state.Changes[at] with { Reverted = true };
            }

            settled = true;
        }

        return settled;
    }

    /// <summary>Saves; null when saved, otherwise what went wrong (logged).</summary>
    private string? TrySave(StartupWatchState state)
    {
        try
        {
            state.Save(_path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Startup watch: could not save {_path}: {ex.Message}");
            return $"The startup watch file could not be saved: {ex.Message}";
        }
    }

    private static string NewId() => Guid.NewGuid().ToString("N")[..12];

    private static string Hex(byte[]? value) => value == null ? "(none)" : Convert.ToHexString(value);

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
