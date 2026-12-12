using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>Timings of <see cref="AutopilotService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the app is shown before the first look.</param>
/// <param name="Evaluate">How often the rules are matched against the memory history.</param>
/// <param name="ForegroundPoll">How often the program in front is noted (for "in the background for").</param>
/// <param name="WatchPeriod">How long a new or changed rule only watches.</param>
/// <param name="LeakRefresh">How often the leak check runs over the last hours of history.</param>
public sealed record AutopilotTimings(TimeSpan StartDelay, TimeSpan Evaluate, TimeSpan ForegroundPoll, TimeSpan WatchPeriod, TimeSpan LeakRefresh)
{
    /// <summary>A minute after start, rules every minute, the front program every 5 s, a one-day watch, leaks every 10 minutes.</summary>
    public static AutopilotTimings Default { get; } = new(
        TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), TimeSpan.FromHours(24), TimeSpan.FromMinutes(10));
}

/// <summary>
/// Memory Autopilot (plan Z10, G5 to G7; see <see cref="IAutopilotService"/>). Every minute, hidden and silent (G0), the
/// switched-on rules are matched against the latest memory history sample (no second sampler: the history recorder's
/// 30-second samples, with its leak detection). A rule in watch-only notes what it would have done; a rule the user
/// let act does it: each action is written to the log before it runs and marked done only after it succeeded. Never
/// touches Winhance, Windows' own processes (the guard lists and the knowledge base), processes Windows marks critical
/// or protects, or the program in front. Pausing background work pauses it; <c>WINHANCE_AUTOPILOT=0</c> turns it off.
/// <para>Rules and log: <c>%LOCALAPPDATA%\Winhance\autopilot.json</c> (or <c>WINHANCE_AUTOPILOT_FILE</c>), saved with
/// <see cref="SettingsFile"/>.</para>
/// </summary>
public sealed class AutopilotService : IAutopilotService, IHostedService, IDisposable
{
    /// <summary>The log keeps this many entries at most (the oldest go first) ...</summary>
    public const int MaxLogEntries = 5000;

    /// <summary>... and drops entries older than this.</summary>
    public static readonly TimeSpan KeepLog = TimeSpan.FromDays(35);

    /// <summary>At most this many actions (or would-have entries) per look, so a busy minute never turns into a storm.</summary>
    public const int MaxActionsPerLook = 10;

    /// <summary>A program trimmed (or that would have been) is not trimmed again for this long.</summary>
    public static readonly TimeSpan TrimAgainAfter = TimeSpan.FromMinutes(30);

    /// <summary>A failed action is tried again on the same process after this long.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(30);

    /// <summary>The undo opt-outs kept at most (the oldest go first; their processes have long ended).</summary>
    public const int MaxOptOuts = 2000;

    /// <summary>A program is restarted at most once a day.</summary>
    public static readonly TimeSpan RestartAgainAfter = TimeSpan.FromHours(24);

    /// <summary>CPU is averaged over this much history.</summary>
    public static readonly TimeSpan CpuWindow = TimeSpan.FromMinutes(5);

    /// <summary>Programs never restarted, whatever a rule says (the desktop and taskbar).</summary>
    private static readonly HashSet<string> NeverRestart = new(StringComparer.OrdinalIgnoreCase) { "explorer.exe", "dwm.exe" };

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly IMemoryHistoryService? _history;
    private readonly string _stateFile;
    private readonly IProgramKnowledgeService _knowledge;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly AutopilotTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly Func<bool> _onBattery;

    // Foreground boost (Z11): whether a game or heavy full-screen program is in front, for the GameInFront condition.
    private readonly Func<bool> _gameInFront;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly Dictionary<string, DateTime> _lastInFront = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<(int, long)> _leaks = new();
    private DateTime? _leaksCheckedUtc;
    private DateTime? _watchingSinceUtc;
    private Data? _data;
    private Task? _loop;
    private string _status = "Autopilot starts a minute after Winhance.";
    private string _statusKey = string.Empty;
    private int _disposed;
    private volatile bool _unsaved;
    private volatile bool _loadFailed;

    /// <param name="history">The memory history recorder whose samples the rules are matched against.</param>
    /// <param name="stateFile">Where rules and log are kept; defaults to the per-user Winhance folder.</param>
    /// <param name="knowledge">What each program is (its guard list); defaults to the shared knowledge base.</param>
    /// <param name="notices">Says once that a watch-only report is ready.</param>
    /// <param name="log">Optional log.</param>
    /// <param name="timings">Optional timings.</param>
    /// <param name="clock">UTC now (tests move it).</param>
    /// <param name="work">Background work, for the app-shown wait and Pause.</param>
    /// <param name="onBattery">Whether the PC runs on battery (tests set it).</param>
    public AutopilotService(
        IMemoryHistoryService? history,
        string? stateFile = null,
        IProgramKnowledgeService? knowledge = null,
        INoticeService? notices = null,
        ILogService? log = null,
        AutopilotTimings? timings = null,
        Func<DateTime>? clock = null,
        IBackgroundWork? work = null,
        Func<bool>? onBattery = null,
        Func<bool>? gameInFront = null,
        IAutomaticFeatures? features = null)
    {
        _features = features;
        _history = history;
        _stateFile = stateFile ?? DefaultStateFile();
        _knowledge = knowledge ?? ProgramKnowledgeService.Shared;
        _notices = notices;
        _log = log;
        _timings = timings ?? AutopilotTimings.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
        _work = work;
        _onBattery = onBattery ?? MemoryHistoryService.OnBattery;
        _gameInFront = gameInFront ?? (() => false);
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether Autopilot runs (<c>WINHANCE_AUTOPILOT=0</c> turns it off).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_AUTOPILOT") is not "0";

    /// <summary>The rules and log file the app uses: <c>WINHANCE_AUTOPILOT_FILE</c>, else the per-user Winhance folder.</summary>
    public static string DefaultStateFile() =>
        Environment.GetEnvironmentVariable("WINHANCE_AUTOPILOT_FILE") is { Length: > 0 } file
            ? file
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "autopilot.json");

    /// <summary>Gets the background loop, once started (tests).</summary>
    internal Task? Loop => _loop;

    /// <summary>Gets the process operations (tests replace them).</summary>
    internal IAutopilotActuator Actuator { get; init; } = new AutopilotActuator();

    /// <inheritdoc />
    public TimeSpan WatchPeriod => _timings.WatchPeriod;

    /// <inheritdoc />
    public string Status
    {
        get
        {
            lock (_gate)
            {
                return Enabled ? _status : "Autopilot is turned off for this session (WINHANCE_AUTOPILOT=0).";
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<AutopilotRule> Rules => Read(d => (IReadOnlyList<AutopilotRule>)d.Rules.ToList());

    /// <summary>Since when the program in front has been noted (earlier, nothing is known about what was in front).</summary>
    internal DateTime? WatchingSinceUtc
    {
        get
        {
            lock (_gate)
            {
                return _watchingSinceUtc;
            }
        }

        set
        {
            lock (_gate)
            {
                _watchingSinceUtc = value;
                _lastInFront.Clear();
            }
        }
    }

    /// <inheritdoc />
    public AutopilotRuleState StateOf(AutopilotRule rule)
    {
        var now = Now();
        if (!rule.Enabled)
        {
            return AutopilotRuleState.Off;
        }

        if (rule.Acting && MayAct(rule, now))
        {
            return AutopilotRuleState.Acting;
        }

        if (rule.WatchStartedUtc is not { } started || now < started + WatchPeriod)
        {
            return AutopilotRuleState.Watching;
        }

        return ReportShownAfterWatch(rule) ? AutopilotRuleState.ReadyToAct : AutopilotRuleState.ReportWaiting;
    }

    /// <inheritdoc />
    public Task<AutopilotChangeResult> SetEnabledAsync(string ruleId, bool enabled, CancellationToken cancellationToken = default) =>
        ChangeAsync(ruleId, cancellationToken, rule =>
        {
            if (enabled)
            {
                // A rule that never watched starts its watch-only day now; one that did keeps it (it is the same rule).
                return (rule with { Enabled = true, WatchStartedUtc = rule.WatchStartedUtc ?? Now() }, null, true);
            }

            return (rule with { Enabled = false, Acting = false }, null, false);
        });

    /// <inheritdoc />
    public Task<AutopilotChangeResult> SetActingAsync(string ruleId, bool acting, CancellationToken cancellationToken = default) =>
        ChangeAsync(ruleId, cancellationToken, rule =>
        {
            if (!acting)
            {
                return (rule with { Acting = false }, null, false);
            }

            var now = Now();
            if (!rule.Enabled)
            {
                return (rule, "Switch the rule on first: it watches for a day before it can act.", true);
            }

            if (rule.WatchStartedUtc is not { } started || now < started + WatchPeriod)
            {
                var left = rule.WatchStartedUtc is { } s ? s + WatchPeriod - now : WatchPeriod;
                return (rule, $"It is still watching: its watch-only day ends in {Span(left)}. Nothing acts before that.", true);
            }

            if (!ReportShownAfterWatch(rule))
            {
                return (rule, "See its watch-only report first: it shows what the rule would have done.", true);
            }

            if (rule.Action == AutopilotActionKind.Restart && !rule.AllowRestart)
            {
                return (rule, "This rule restarts programs: tick \"Allow restarts\" first.", true);
            }

            return (rule with { Acting = true }, null, true);
        });

    /// <inheritdoc />
    public Task<AutopilotChangeResult> SetAllowRestartAsync(string ruleId, bool allow, CancellationToken cancellationToken = default) =>
        ChangeAsync(ruleId, cancellationToken, rule =>
        {
            if (rule.Action != AutopilotActionKind.Restart)
            {
                return (rule, "Only a restart rule has this switch.", allow);
            }

            // Taking the permission back also stops the rule acting.
            return allow ? (rule with { AllowRestart = true }, null, true) : (rule with { AllowRestart = false, Acting = false }, null, false);
        });

    /// <inheritdoc />
    public async Task<AutopilotChangeResult> SaveRuleAsync(AutopilotRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.Conditions == null)
        {
            return new AutopilotChangeResult(false, "A rule needs at least one condition.");
        }

        // What is checked is what is kept: a caller changing its list afterwards changes nothing here.
        rule = AutopilotRules.Snapshot(rule);
        if (AutopilotRules.Problem(rule) is { } problem)
        {
            return new AutopilotChangeResult(false, problem);
        }

        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            var now = Now();
            AutopilotRule? old;
            AutopilotRule saved;
            lock (_gate)
            {
                old = data.Rules.FirstOrDefault(r => r.Id == rule.Id);
                if (old == null)
                {
                    // A new rule watches first; its restart permission is given separately.
                    saved = rule with { Enabled = true, Acting = false, AllowRestart = false, BuiltIn = false, WatchStartedUtc = now, ReportShownUtc = null };
                    data.Rules.Add(saved);
                }
                else
                {
                    saved = AutopilotRules.SameBehaviour(old, rule)
                        ? old with { Name = rule.Name }
                        : old with
                        {
                            Name = rule.Name,
                            Conditions = rule.Conditions,
                            Action = rule.Action,
                            Enabled = true,
                            Acting = false,
                            AllowRestart = rule.Action == AutopilotActionKind.Restart && old.AllowRestart,
                            WatchStartedUtc = now,
                            ReportShownUtc = null,
                        };
                    data.Rules[data.Rules.IndexOf(old)] = saved;
                }
            }

            if (Save())
            {
                result = new AutopilotChangeResult(true, old == null || !AutopilotRules.SameBehaviour(old, saved)
                    ? "Saved. It watches for a day before it can act."
                    : "Saved.");
            }
            else
            {
                lock (_gate)
                {
                    if (old == null)
                    {
                        data.Rules.Remove(saved);
                    }
                    else
                    {
                        data.Rules[data.Rules.IndexOf(saved)] = old;
                    }
                }

                result = new AutopilotChangeResult(false, "Not saved: Winhance could not write its Autopilot file.");
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    /// <inheritdoc />
    public AutopilotWatchReport? GetWatchReport(string ruleId)
    {
        var now = Now();
        return Read(d =>
        {
            var rule = d.Rules.FirstOrDefault(r => r.Id == ruleId);
            if (rule?.WatchStartedUtc is not { } started)
            {
                return null;
            }

            var ends = started + WatchPeriod;
            var entries = d.Actions
                .Where(a => a.RuleId == ruleId && a.Status == AutopilotActionStatus.WouldHave && a.TimeUtc >= started && a.TimeUtc < ends)
                .Reverse()
                .ToList();
            return new AutopilotWatchReport(ruleId, started, ends, now >= ends, entries);
        });
    }

    /// <inheritdoc />
    public async Task<AutopilotChangeResult> MarkReportShownAsync(IEnumerable<string> ruleIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ruleIds);
        var ids = ruleIds.ToHashSet();
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        AutopilotChangeResult result;
        var changed = false;
        try
        {
            var data = Loaded();
            var now = Now();
            var before = new List<(int Index, AutopilotRule Rule)>();
            lock (_gate)
            {
                for (var i = 0; i < data.Rules.Count; i++)
                {
                    var rule = data.Rules[i];
                    // Only a report of a whole watch-only day counts; one shown while the rule still watches does not.
                    if (ids.Contains(rule.Id) && rule.WatchStartedUtc is { } s && now >= s + WatchPeriod && !ReportShownAfterWatch(rule))
                    {
                        before.Add((i, rule));
                        data.Rules[i] = rule with { ReportShownUtc = now };
                    }
                }
            }

            if (before.Count == 0)
            {
                result = new AutopilotChangeResult(true, "Nothing to note.");
            }
            else if (Save())
            {
                changed = true;
                result = new AutopilotChangeResult(true, "Report shown: the rule can be let act now.");
            }
            else
            {
                lock (_gate)
                {
                    foreach (var (index, rule) in before)
                    {
                        data.Rules[index] = rule;
                    }
                }

                result = new AutopilotChangeResult(false, "Winhance could not save that the report was shown; the rule keeps watching.");
            }
        }
        finally
        {
            _op.Release();
        }

        if (changed)
        {
            RaiseChanged();
        }

        return result;
    }

    /// <inheritdoc />
    public IReadOnlyList<AutopilotActionRecord> GetActions(DateTime sinceUtc)
    {
        var since = sinceUtc.Kind == DateTimeKind.Local ? sinceUtc.ToUniversalTime() : sinceUtc;
        return Read(d => (IReadOnlyList<AutopilotActionRecord>)d.Actions.Where(a => a.TimeUtc >= since).Reverse().ToList());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AutopilotMatch>> PreviewAsync(CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Loaded();
            if (_loadFailed)
            {
                return Array.Empty<AutopilotMatch>();
            }

            var look = await LookAsync(cancellationToken).ConfigureAwait(false);
            return look.Matches;
        }
        finally
        {
            _op.Release();
        }
    }

    /// <inheritdoc />
    public async Task<AutopilotChangeResult> UndoAsync(string actionId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(actionId);
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            var record = Read(d => d.Actions.FirstOrDefault(a => a.Id == actionId));
            if (record == null)
            {
                return new AutopilotChangeResult(false, "That action is not in the log.");
            }

            if (!record.CanUndo)
            {
                return new AutopilotChangeResult(false, record.UndoneUtc != null ? "It was undone already." : record.NoUndoReason ?? "There is nothing to undo.");
            }

            // The request is saved first: from then on no rule applies this action to that process again. Without
            // that record the program is not changed (a restart of Winhance would offer the same undo again).
            if (record.UndoRequestedUtc == null)
            {
                var original = record;
                var optOut = OptOutKey(record.Action, record.ProcessId, record.CreateTime);
                record = Replace(data, record with { UndoRequestedUtc = Now() });
                bool added;
                lock (_gate)
                {
                    added = !data.OptOuts.Contains(optOut);
                    if (added)
                    {
                        data.OptOuts.Add(optOut);
                        if (data.OptOuts.Count > MaxOptOuts)
                        {
                            data.OptOuts.RemoveRange(0, data.OptOuts.Count - MaxOptOuts);
                        }
                    }
                }

                if (!Save())
                {
                    Replace(data, original);
                    if (added)
                    {
                        lock (_gate)
                        {
                            data.OptOuts.Remove(optOut);
                        }
                    }

                    return new AutopilotChangeResult(false, "Not undone: Winhance could not save its Autopilot log, so the program was not changed. Try again.");
                }
            }

            var step = Actuator.Restore(record.ProcessId, record.CreateTime, record.Action, record.PriorityBefore, record.EfficiencyBefore);
            record = Replace(data, step.Ok
                ? record with { UndoneUtc = Now(), UndoResult = step.Message }
                : record with { UndoResult = step.Message });
            var saved = Save();
            _log?.Log(step.Ok ? LogLevel.Info : LogLevel.Warning, $"Autopilot: undo of {Text(record.Action)} for {record.Program} ({record.ProcessId}): {step.Message}");
            result = new AutopilotChangeResult(
                step.Ok,
                step.Message + (saved ? string.Empty : ". The log could not be saved yet; Winhance keeps trying."));
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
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

    /// <summary>Notes the program in front now (the loop calls this every few seconds; tests too).</summary>
    internal void NoteForeground()
    {
        var pid = Actuator.ForegroundProcessId();
        var name = pid > 0 ? Actuator.ProcessName(pid) : null;
        if (name == null)
        {
            return;
        }

        lock (_gate)
        {
            _lastInFront[name] = Now();
        }
    }

    /// <summary>One look: matches the rules against the latest sample and records or acts. Returns what matched.</summary>
    internal async Task<IReadOnlyList<AutopilotMatch>> EvaluateOnceAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        string statusBefore;
        lock (_gate)
        {
            statusBefore = _statusKey;
        }

        try
        {
            if (_unsaved)
            {
                Save(); // a change that could not be saved earlier
            }

            Loaded();
            if (_loadFailed)
            {
                SetStatus("Autopilot could not read its rules file; it does nothing until it can.");
                return Array.Empty<AutopilotMatch>();
            }

            changed |= AdvanceWatches();
            var look = await LookAsync(ct).ConfigureAwait(false);
            var done = 0;
            foreach (var target in look.Targets)
            {
                ct.ThrowIfCancellationRequested();
                if (done >= MaxActionsPerLook)
                {
                    break;
                }

                var outcome = await HandleAsync(target.Rule, target.Candidate, ct).ConfigureAwait(false);
                if (outcome == Outcome.Recorded)
                {
                    done++;
                    changed = true;
                }
                else if (outcome == Outcome.StopLook)
                {
                    changed = true;
                    break;
                }
            }

            return look.Matches;
        }
        finally
        {
            lock (_gate)
            {
                // A new kind of status (history came back, the rules file became readable) is news for the page too.
                changed |= _statusKey != statusBefore;
            }

            _op.Release();
            if (changed)
            {
                RaiseChanged();
            }
        }
    }

    private enum Outcome
    {
        Skipped,
        Recorded,
        StopLook,
    }

    /// <summary>Records what a watching rule would do, or does it for an acting rule (logged first).</summary>
    private async Task<Outcome> HandleAsync(AutopilotRule rule, AutopilotCandidate c, CancellationToken ct)
    {
        var data = Loaded();
        var now = Now();
        var acting = rule.Acting && MayAct(rule, now);
        if (HandledBefore(data, rule, c, acting, now))
        {
            return Outcome.Skipped;
        }

        var look = Actuator.Look(c.Id, c.CreateTime);
        if (look == null)
        {
            return Outcome.Skipped; // ended, or it cannot be read (then it cannot be changed either)
        }

        if (Unchanged(rule.Action, look) != null)
        {
            return Outcome.Skipped;
        }

        var before = rule.Action switch
        {
            AutopilotActionKind.Trim or AutopilotActionKind.Restart => $"{MemoryAdvisor.Format(look.WorkingSet)} in RAM ({MemoryAdvisor.Format(c.PrivateBytes)} private)",
            AutopilotActionKind.EfficiencyMode => AutopilotActuator.PriorityName(look.Priority) + (look.Efficiency ? ", Efficiency mode on" : ", Efficiency mode off"),
            _ => AutopilotActuator.PriorityName(look.Priority),
        };
        if (!Enum.IsDefined(rule.Action))
        {
            return Outcome.Skipped; // never matched (LookAsync skips such rules); never dispatched either
        }

        var record = new AutopilotActionRecord(
            Guid.NewGuid().ToString("N"), now, rule.Id, rule.Name, rule.Action, c.Name, c.Id, c.CreateTime,
            acting ? AutopilotActionStatus.Pending : AutopilotActionStatus.WouldHave)
        {
            Before = before,
            PriorityBefore = look.Priority,
            EfficiencyBefore = look.Efficiency,
            MemoryBefore = look.WorkingSet,
            Result = acting ? "Starting" : $"Watch only: would have {AutopilotRules.Describe(rule.Action)}",
        };

        // The log as it was, so a failed save of the record takes nothing older with it (Add drops the oldest).
        var kept = acting ? Read(d => d.Actions.ToList()) : null;
        Add(data, record);
        var saved = Save();
        if (!acting)
        {
            // Kept in memory when the save failed; the next look saves it.
            return Outcome.Recorded;
        }

        if (!saved)
        {
            // No action without its record: nothing is done while the log cannot be written.
            lock (_gate)
            {
                data.Actions.Clear();
                data.Actions.AddRange(kept!);
            }

            SetStatus("Autopilot did nothing: its action log could not be saved. It tries again in a minute.");
            _log?.Log(LogLevel.Warning, $"Autopilot: {Text(rule.Action)} for {c.Name} ({c.Id}) not done: the action log could not be saved");
            return Outcome.StopLook;
        }

        // The program in front is looked at again right before acting: the user may have switched to it meanwhile.
        var frontPid = Actuator.ForegroundProcessId();
        var frontName = frontPid > 0 ? Actuator.ProcessName(frontPid) : null;
        var step = frontPid == c.Id || (frontName != null && string.Equals(frontName, c.Name, StringComparison.OrdinalIgnoreCase))
            ? new AutopilotStepResult(false, "Not done: it came to the front")
            : rule.Action switch
            {
                AutopilotActionKind.Trim => Actuator.Trim(c.Id, c.CreateTime),
                AutopilotActionKind.EfficiencyMode => Actuator.SetEfficiency(c.Id, c.CreateTime),
                AutopilotActionKind.LowerPriority => Actuator.LowerPriority(c.Id, c.CreateTime),
                AutopilotActionKind.Restart => await Actuator.RestartAsync(c.Id, c.CreateTime, ct).ConfigureAwait(false),
                _ => new AutopilotStepResult(false, "Not done: Autopilot does not know that action"),
            };

        var after = !step.Ok
            ? string.Empty
            : rule.Action switch
            {
                AutopilotActionKind.Trim => $"{MemoryAdvisor.Format(step.MemoryAfter)} in RAM",
                AutopilotActionKind.EfficiencyMode => AutopilotActuator.PriorityName(step.PriorityAfter) + (step.EfficiencyAfter ? ", Efficiency mode on" : ", Efficiency mode off"),
                AutopilotActionKind.LowerPriority => AutopilotActuator.PriorityName(step.PriorityAfter),
                _ => "Started again",
            };
        Replace(data, record with
        {
            Status = step.Ok ? AutopilotActionStatus.Done : AutopilotActionStatus.Failed,
            After = after,
            Result = step.Message,
            PartlyDone = !step.Ok && step.PartlyDone,
            PriorityBefore = (step.Ok || step.PartlyDone) && rule.Action is AutopilotActionKind.EfficiencyMode or AutopilotActionKind.LowerPriority ? step.PriorityBefore : record.PriorityBefore,
            EfficiencyBefore = (step.Ok || step.PartlyDone) && rule.Action == AutopilotActionKind.EfficiencyMode ? step.EfficiencyBefore : record.EfficiencyBefore,
            MemoryBefore = step.MemoryBefore != 0 ? step.MemoryBefore : record.MemoryBefore,
            MemoryAfter = step.MemoryAfter,
        });
        Save(); // when it fails, the result stays in memory and the next look saves it
        _log?.Log(step.Ok ? LogLevel.Info : LogLevel.Warning, $"Autopilot ({rule.Name}): {Text(rule.Action)} for {c.Name} ({c.Id}): {step.Message}");
        return Outcome.Recorded;
    }

    /// <summary>Why a program is left as it is for this action (already so, or high priority on purpose), or null.</summary>
    private static string? Unchanged(AutopilotActionKind action, AutopilotProcessLook look)
    {
        var rank = AutopilotActuator.Rank(look.Priority);
        return action switch
        {
            AutopilotActionKind.EfficiencyMode when look.Efficiency => "Efficiency mode is on already",
            AutopilotActionKind.EfficiencyMode or AutopilotActionKind.LowerPriority when rank >= 4 => "it runs at high priority on purpose",
            AutopilotActionKind.LowerPriority when rank <= 1 => "its priority is low already",
            _ => null,
        };
    }

    /// <summary>
    /// Whether this rule already handled this program: a trim (or would-be trim) in the last 30 minutes; a priority or
    /// Efficiency mode change for this process at all (once undone it is never applied to that process again, kept
    /// apart from the log so it holds after the entry is gone); a restart of this program in the last day; a failure in
    /// the last 30 minutes. Watching and acting count separately, so a rule let act is not held back by what it only
    /// watched; would-have entries count only from the rule's current watch-only day on, and only the same action.
    /// </summary>
    private bool HandledBefore(Data data, AutopilotRule rule, AutopilotCandidate c, bool acting, DateTime now) => Read(_ =>
        (acting && data.OptOuts.Contains(OptOutKey(rule.Action, c.Id, c.CreateTime))) || data.Actions.Any(a =>
    {
        if (a.RuleId != rule.Id || a.Action != rule.Action || (a.Status == AutopilotActionStatus.WouldHave) == acting)
        {
            return false;
        }

        if (!acting && (rule.WatchStartedUtc is not { } watchStarted || a.TimeUtc < watchStarted))
        {
            return false; // noted for an earlier version of the rule: its report does not show it
        }

        if (rule.Action == AutopilotActionKind.Restart)
        {
            return string.Equals(a.Program, c.Name, StringComparison.OrdinalIgnoreCase) && now - a.TimeUtc < RestartAgainAfter;
        }

        if (a.ProcessId != c.Id || a.CreateTime != c.CreateTime)
        {
            return false;
        }

        if (a.Status == AutopilotActionStatus.Failed)
        {
            return now - a.TimeUtc < RetryAfter;
        }

        return rule.Action != AutopilotActionKind.Trim || now - a.TimeUtc < TrimAgainAfter;
    }));

    private sealed record Target(AutopilotRule Rule, AutopilotCandidate Candidate);

    private sealed record LookResult(IReadOnlyList<AutopilotMatch> Matches, IReadOnlyList<Target> Targets);

    /// <summary>Reads the history and matches every switched-on rule; what may be handled and the preview.</summary>
    private async Task<LookResult> LookAsync(CancellationToken ct)
    {
        var empty = new LookResult(Array.Empty<AutopilotMatch>(), Array.Empty<Target>());
        var rules = Read(d => d.Rules.Where(r => r.Enabled && AutopilotRules.Problem(r) == null).ToList());
        if (rules.Count == 0)
        {
            SetStatus("Every rule is off: Autopilot does nothing.");
            return empty;
        }

        if (_history == null)
        {
            SetStatus("Autopilot needs memory history, which is not available here.");
            return empty;
        }

        var now = Now();
        var nowLocal = now.ToLocalTime();
        var wantLeaks = rules.Any(r => r.Conditions.Any(c => c.Kind == AutopilotConditionKind.Leaking));
        var leakDue = wantLeaks && (_leaksCheckedUtc is not { } checkedAt || now - checkedAt >= _timings.LeakRefresh || now < checkedAt);
        var span = leakDue ? LeakDetector.Rules.Default.Window : TimeSpan.FromMinutes(10);
        MemoryHistoryRange range;
        try
        {
            range = await _history.ReadAsync(nowLocal - span, nowLocal, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatus($"Autopilot could not read the memory history ({ex.Message}); it tries again in a minute.");
            return empty;
        }

        var latest = range.Processes.SelectMany(p => p.Points.Count > 0 ? new[] { p.Points[^1].Time } : Array.Empty<DateTime>()).DefaultIfEmpty(DateTime.MinValue).Max();
        var stale = TimeSpan.FromTicks(Math.Max(_history.Interval.Ticks * 4, TimeSpan.FromMinutes(2).Ticks));
        if (latest == DateTime.MinValue || nowLocal - latest > stale)
        {
            // Without fresh samples nothing is judged (and nothing is marked as checked).
            SetStatus("Waiting for memory history: Autopilot works from its samples (Memory Cleaner > History records them).");
            return empty;
        }

        if (leakDue)
        {
            _leaks = _history.FindLeaks(range)
                .Where(l => l.Kind is LeakKind.Memory or LeakKind.Handles && l.Process != null)
                .Select(l => (l.Process!.Id, l.Process.CreateTime))
                .ToHashSet();
            _leaksCheckedUtc = now;
        }

        var context = new AutopilotContext(_onBattery(), _gameInFront());
        var foregroundPid = Actuator.ForegroundProcessId();
        var foregroundName = foregroundPid > 0 ? Actuator.ProcessName(foregroundPid) : null;
        if (foregroundName != null)
        {
            lock (_gate)
            {
                _lastInFront[foregroundName] = now;
            }
        }

        var candidates = new List<AutopilotCandidate>();
        foreach (var history in range.Processes)
        {
            if (history.Points.Count == 0 || (latest - history.Points[^1].Time).Duration() > TimeSpan.FromSeconds(1))
            {
                continue; // not in the latest sample: ended, or too small to be recorded now
            }

            var p = history.Process;
            var recent = history.Points.Where(x => x.Time >= latest - CpuWindow).ToList();
            double? cpu = recent.Count >= 3 && recent[^1].Time - recent[0].Time >= TimeSpan.FromMinutes(2) ? recent.Average(x => x.CpuPercent) : null;
            candidates.Add(new AutopilotCandidate(p.Name, p.Id, p.CreateTime, history.Points[^1].PrivateBytes, cpu, _leaks.Contains((p.Id, p.CreateTime)), InBackground(p, now)));
        }

        var matches = new List<AutopilotMatch>();
        var targets = new List<Target>();
        foreach (var rule in rules)
        {
            foreach (var c in candidates.Where(c => AutopilotRules.Matches(rule, c, context)).OrderByDescending(c => c.PrivateBytes))
            {
                var why = LeftAloneBecause(rule, c, foregroundPid, foregroundName);
                matches.Add(new AutopilotMatch(rule.Id, c.Name, c.Id, c.PrivateBytes, why));
                if (why == null)
                {
                    targets.Add(new Target(rule, c));
                }
            }
        }

        var acting = rules.Count(r => r.Acting && MayAct(r, now));
        SetStatus(
            acting == 0
                ? $"Watching with {rules.Count} rule(s), doing nothing yet. Last look {nowLocal:t}: {matches.Count} match(es)."
                : $"{acting} of {rules.Count} rule(s) act. Last look {nowLocal:t}: {matches.Count} match(es).",
            $"look {acting}/{rules.Count}");
        return new LookResult(matches, targets);
    }

    /// <summary>How long a program has not been in front, as far as Autopilot saw (never before it started watching).</summary>
    private TimeSpan InBackground(HistoryProcess p, DateTime now)
    {
        DateTime since;
        lock (_gate)
        {
            since = _lastInFront.TryGetValue(p.Name, out var front) ? front : _watchingSinceUtc ?? now;
        }

        if (p.CreateTime > 0)
        {
            var started = DateTime.FromFileTimeUtc(p.CreateTime);
            if (started > since)
            {
                since = started;
            }
        }

        return now > since ? now - since : TimeSpan.Zero;
    }

    /// <summary>Why a matching program is left alone (Winhance, Windows' own, the program in front), or null.</summary>
    internal string? LeftAloneBecause(AutopilotRule rule, AutopilotCandidate c, int foregroundPid, string? foregroundName)
    {
        if (c.Id <= 4 || c.Id == Environment.ProcessId || c.Name.StartsWith("Winhance", StringComparison.OrdinalIgnoreCase))
        {
            return "it is Winhance or Windows itself";
        }

        if (MemoryCleanerService.CoreSystemProcesses.Contains(c.Name))
        {
            return "Windows needs it";
        }

        if (_knowledge.DescribeProcess(c.Name).Verdict == SafetyVerdict.Never)
        {
            return "Windows needs it (knowledge base)";
        }

        if (c.Id == foregroundPid || (foregroundName != null && string.Equals(c.Name, foregroundName, StringComparison.OrdinalIgnoreCase)))
        {
            return "it is the program in front";
        }

        if (rule.Action == AutopilotActionKind.Restart && NeverRestart.Contains(c.Name))
        {
            return "the desktop is never restarted";
        }

        return null;
    }

    /// <summary>Posts one notice when watch-only days are over (once per watch-only day).</summary>
    private bool AdvanceWatches()
    {
        var now = Now();
        var data = Loaded();
        List<string> over;
        lock (_gate)
        {
            over = data.Rules
                .Where(r => r.Enabled && r.WatchStartedUtc is { } s && now >= s + WatchPeriod && !ReportShownAfterWatch(r))
                .Select(r => $"{r.Id}@{r.WatchStartedUtc!.Value.Ticks}")
                .Where(k => !data.Noticed.Contains(k))
                .ToList();
            if (over.Count == 0)
            {
                return false;
            }

            data.Noticed.AddRange(over);
            if (data.Noticed.Count > 200)
            {
                data.Noticed.RemoveRange(0, data.Noticed.Count - 200);
            }
        }

        Save();
        _log?.Log(LogLevel.Info, $"Autopilot: the watch-only day is over for {over.Count} rule(s); their report is ready");
        // Background work: the notice says it took the whole watch-only day, so it shows even when Winhance is in front.
        _notices?.Post(new Notice(
            NoticeKind.AutopilotReportReady,
            INoticeService.TitleOf(NoticeKind.AutopilotReportReady),
            over.Count == 1
                ? "A rule finished its watch-only day. See what it would have done in Memory Cleaner > Autopilot."
                : $"{over.Count} rules finished their watch-only day. See what they would have done in Memory Cleaner > Autopilot.",
            WatchPeriod));
        return true;
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            WatchingSinceUtc = Now();
            var lastLook = DateTime.MinValue;
            while (!ct.IsCancellationRequested)
            {
                // Only the user's Pause stops Autopilot. A hold while a game is in front does not: Autopilot reads the
                // history the recorder keeps taking, and its "a game is in front" rules exist for exactly that time.
                if (_work is { IsPausedByUser: true })
                {
                    SetStatus("Paused with the other background work.");
                    while (_work.IsPausedByUser)
                    {
                        await Task.Delay(_timings.ForegroundPoll, ct).ConfigureAwait(false);
                    }

                    // What was in front during the pause is unknown: background time counts again from now.
                    WatchingSinceUtc = Now();
                }

                // Off on the Automatic page: no rule watches or acts until it is on again.
                if (_features?.IsOn(AutomaticFeatureIds.Autopilot) == false)
                {
                    SetStatus("Off on the Automatic page.");
                    while (_features.IsOn(AutomaticFeatureIds.Autopilot) == false)
                    {
                        await Task.Delay(_timings.ForegroundPoll, ct).ConfigureAwait(false);
                    }

                    WatchingSinceUtc = Now();
                }

                try
                {
                    NoteForeground();
                    var now = Now();
                    if (now - lastLook >= _timings.Evaluate || now < lastLook)
                    {
                        lastLook = now;
                        await EvaluateOnceAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    // One failed look never ends the loop; the next look runs as usual.
                    _log?.Log(LogLevel.Warning, $"Autopilot: look failed: {ex.Message}");
                }

                await Task.Delay(_timings.ForegroundPoll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    private async Task<AutopilotChangeResult> ChangeAsync(string ruleId, CancellationToken ct, Func<AutopilotRule, (AutopilotRule Rule, string? Refused, bool RevertOnSaveFailure)> change)
    {
        ArgumentNullException.ThrowIfNull(ruleId);
        await _op.WaitAsync(ct).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            AutopilotRule? old;
            (AutopilotRule Rule, string? Refused, bool RevertOnSaveFailure) next;
            lock (_gate)
            {
                old = data.Rules.FirstOrDefault(r => r.Id == ruleId);
            }

            if (old == null)
            {
                return new AutopilotChangeResult(false, "That rule is not there.");
            }

            next = change(old);
            if (next.Refused != null)
            {
                return new AutopilotChangeResult(false, next.Refused);
            }

            if (next.Rule == old)
            {
                return new AutopilotChangeResult(true, "Nothing to change.");
            }

            lock (_gate)
            {
                data.Rules[data.Rules.IndexOf(old)] = next.Rule;
            }

            if (Save())
            {
                result = new AutopilotChangeResult(true, "Saved.");
            }
            else if (next.RevertOnSaveFailure)
            {
                // Something that would let a rule do more is not kept when it cannot be saved.
                lock (_gate)
                {
                    data.Rules[data.Rules.IndexOf(next.Rule)] = old;
                }

                result = new AutopilotChangeResult(false, "Not changed: Winhance could not write its Autopilot file.");
            }
            else
            {
                // Something that makes a rule do less holds now; the save is tried again on every look.
                result = new AutopilotChangeResult(false, "Changed for now, but that could not be saved yet. Winhance keeps trying.");
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    private bool MayAct(AutopilotRule rule, DateTime now) =>
        rule.Enabled
        && AutopilotRules.Problem(rule) == null
        && rule.WatchStartedUtc is { } s && now >= s + WatchPeriod
        && ReportShownAfterWatch(rule)
        && (rule.Action != AutopilotActionKind.Restart || rule.AllowRestart);

    private bool ReportShownAfterWatch(AutopilotRule rule) =>
        rule.WatchStartedUtc is { } s && rule.ReportShownUtc is { } shown && shown >= s + WatchPeriod;

    private DateTime Now() => DateTime.SpecifyKind(_clock(), DateTimeKind.Utc);

    /// <param name="text">What the page shows.</param>
    /// <param name="key">What kind of status it is (default: the text); a new kind is news for the page.</param>
    private void SetStatus(string text, string? key = null)
    {
        lock (_gate)
        {
            _status = text;
            _statusKey = key ?? text;
        }
    }

    private static string OptOutKey(AutopilotActionKind action, int pid, long createTime) => $"{action}:{pid}:{createTime}";

    private static string Text(AutopilotActionKind action) => action switch
    {
        AutopilotActionKind.Trim => "trim",
        AutopilotActionKind.EfficiencyMode => "Efficiency mode",
        AutopilotActionKind.LowerPriority => "lower priority",
        _ => "restart",
    };

    private static string Span(TimeSpan t) => t.TotalHours >= 1 ? $"{Math.Ceiling(t.TotalHours):0} hour(s)" : $"{Math.Max(1, Math.Ceiling(t.TotalMinutes)):0} minute(s)";

    private void Add(Data data, AutopilotActionRecord record)
    {
        lock (_gate)
        {
            data.Actions.Add(record);
            var cut = record.TimeUtc - KeepLog;
            data.Actions.RemoveAll(a => a.TimeUtc < cut && a.Status != AutopilotActionStatus.Pending);
            if (data.Actions.Count > MaxLogEntries)
            {
                data.Actions.RemoveRange(0, data.Actions.Count - MaxLogEntries);
            }
        }
    }

    private AutopilotActionRecord Replace(Data data, AutopilotActionRecord record)
    {
        lock (_gate)
        {
            var at = data.Actions.FindIndex(a => a.Id == record.Id);
            if (at >= 0)
            {
                data.Actions[at] = record;
            }
        }

        return record;
    }

    private T Read<T>(Func<Data, T> read)
    {
        var data = Loaded();
        lock (_gate)
        {
            return read(data);
        }
    }

    private Data Loaded()
    {
        lock (_gate)
        {
            if (_data != null)
            {
                return _data;
            }
        }

        Data? loaded = null;
        var readable = true;
        try
        {
            loaded = SettingsFile.Load(_stateFile, text => JsonSerializer.Deserialize<Data>(text, Json), _log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            readable = false;
            _log?.Log(LogLevel.Warning, $"Autopilot: rules not read ({ex.Message}); every rule only watches until they can be read");
        }

        var now = Now();
        var fresh = loaded == null;
        loaded ??= new Data();
        loaded.Rules ??= new List<AutopilotRule>();
        loaded.Actions ??= new List<AutopilotActionRecord>();
        loaded.Noticed ??= new List<string>();
        loaded.OptOuts ??= new List<string>();

        // Each rule keeps a snapshot of its conditions; one that cannot be checked (an unknown action, a value out of
        // range) is switched off and never matched or acted on.
        loaded.Rules = loaded.Rules
            .Where(r => r != null && r.Conditions != null && r.Conditions.All(c => c != null))
            .Select(r => AutopilotRules.Snapshot(r))
            .Select(r => AutopilotRules.Problem(r) == null ? r : r with { Enabled = false, Acting = false })
            .ToList();
        if (!readable)
        {
            // A locked file is never overwritten with defaults and nothing acts on rules not read: the built-in rules
            // are shown, switched off, and the file is read again next time.
            _loadFailed = true;
            loaded.Rules = AutopilotRules.BuiltIn.Select(r => r with { Enabled = false }).ToList();
            return loaded;
        }

        _loadFailed = false;

        // Built-in rules not in the file yet (first start, or a newer version added one) start watching now.
        foreach (var builtIn in AutopilotRules.BuiltIn.Where(b => loaded.Rules.All(r => r.Id != b.Id)))
        {
            loaded.Rules.Add(builtIn with { WatchStartedUtc = now });
        }

        // An action recorded but whose result was never saved: Winhance stopped in between. Its undo stays.
        for (var i = 0; i < loaded.Actions.Count; i++)
        {
            var a = loaded.Actions[i];
            if (a.UndoRequestedUtc != null && !loaded.OptOuts.Contains(OptOutKey(a.Action, a.ProcessId, a.CreateTime)))
            {
                loaded.OptOuts.Add(OptOutKey(a.Action, a.ProcessId, a.CreateTime)); // files from before the list
            }

            if (loaded.Actions[i].Status == AutopilotActionStatus.Pending)
            {
                loaded.Actions[i] = loaded.Actions[i] with
                {
                    Status = AutopilotActionStatus.Interrupted,
                    Result = "Winhance stopped before the result was saved",
                };
            }
        }

        lock (_gate)
        {
            if (_data != null)
            {
                return _data;
            }

            _data = loaded;
            _unsaved = fresh || _unsaved;
            return _data;
        }
    }

    /// <summary>Saves rules and log; false (logged) when they could not be saved.</summary>
    private bool Save()
    {
        string text;
        lock (_gate)
        {
            if (_data == null)
            {
                return false; // the file could not be read: it is never overwritten
            }

            text = JsonSerializer.Serialize(_data, Json);
        }

        try
        {
            SaveFile(_stateFile, text);
            _unsaved = false;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _unsaved = true; // tried again on the next look
            _log?.Log(LogLevel.Warning, $"Autopilot: rules and log not saved: {ex.Message}");
            return false;
        }
    }

    /// <summary>Writes the file (tests make it fail).</summary>
    internal Action<string, string> SaveFile { get; set; } = SettingsFile.Save;

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            _log?.Log(LogLevel.Warning, $"Autopilot: a listener failed: {ex.Message}");
        }
    }

    /// <summary>What is saved.</summary>
    private sealed class Data
    {
        public int Version { get; set; } = 1;

        public List<AutopilotRule> Rules { get; set; } = new();

        /// <summary>Oldest first.</summary>
        public List<AutopilotActionRecord> Actions { get; set; } = new();

        /// <summary>Watch-only days already announced ("rule@start ticks").</summary>
        public List<string> Noticed { get; set; } = new();

        /// <summary>Changes the user undid ("action:pid:start time"): never applied to that process again.</summary>
        public List<string> OptOuts { get; set; } = new();
    }
}
