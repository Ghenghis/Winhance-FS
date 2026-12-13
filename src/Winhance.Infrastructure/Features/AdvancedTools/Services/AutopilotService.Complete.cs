using System.IO;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// The parts of Memory Autopilot added for the completion of plan G: removing rules and previewing one not saved yet
/// (G5), balancing put back when the game leaves (G9), caps and limits per program (G12), profiles (G13) and the check
/// five minutes after each action (G14). Everything here runs in the same hidden loop, without a window or a question.
/// </summary>
public sealed partial class AutopilotService
{
    /// <summary>The rule ID of a cap or limit set per program ("limit:chrome.exe").</summary>
    public static string LimitRuleId(string program) => "limit:" + program.ToLowerInvariant();

    /// <inheritdoc />
    public TimeSpan CheckAfter => CheckDelay;

    /// <inheritdoc />
    public IReadOnlyList<AutopilotProfile> Profiles => Read(d => (IReadOnlyList<AutopilotProfile>)d.Profiles.ToList());

    /// <inheritdoc />
    public string? ActiveProfileId => Read(d => d.ActiveProfile);

    /// <inheritdoc />
    public string? ChosenProfileId => Read(d => d.ChosenProfile);

    /// <inheritdoc />
    public bool AutoSwitchProfiles => Read(d => d.AutoSwitchProfiles);

    /// <inheritdoc />
    public IReadOnlyList<AutopilotProgramLimit> ProgramLimits => Read(d => (IReadOnlyList<AutopilotProgramLimit>)d.Limits.ToList());

    /// <inheritdoc />
    public DateTime? LastMatchedUtc(string ruleId) => Read(d => d.LastMatched.TryGetValue(ruleId, out var at) ? at : (DateTime?)null);

    // ---- Rules (G5) ----

    /// <inheritdoc />
    public async Task<AutopilotChangeResult> RemoveRuleAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ruleId);
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            if (_loadFailed)
            {
                return new AutopilotChangeResult(false, "Autopilot could not read its rules file; nothing is changed until it can.");
            }

            AutopilotRule? rule;
            int index;
            lock (_gate)
            {
                index = data.Rules.FindIndex(r => r.Id == ruleId);
                rule = index >= 0 ? data.Rules[index] : null;
            }

            if (rule == null)
            {
                return new AutopilotChangeResult(false, "That rule is not there.");
            }

            if (rule.BuiltIn)
            {
                return new AutopilotChangeResult(false, "A built-in rule can be switched off, not removed.");
            }

            bool? before;
            DateTime? matched;
            lock (_gate)
            {
                data.Rules.RemoveAt(index);
                before = data.BeforeProfile.TryGetValue(ruleId, out var b) ? b : null;
                matched = data.LastMatched.TryGetValue(ruleId, out var m) ? m : null;
                data.BeforeProfile.Remove(ruleId);
                data.LastMatched.Remove(ruleId);
            }

            if (Save())
            {
                _log?.Log(LogLevel.Info, $"Autopilot: rule \"{rule.Name}\" removed");
                result = new AutopilotChangeResult(true, "Removed. What it did stays in the action log, with its Undo.");
            }
            else
            {
                lock (_gate)
                {
                    data.Rules.Insert(Math.Min(index, data.Rules.Count), rule);
                    if (before is { } b)
                    {
                        data.BeforeProfile[ruleId] = b;
                    }

                    if (matched is { } m)
                    {
                        data.LastMatched[ruleId] = m;
                    }
                }

                result = new AutopilotChangeResult(false, "Not removed: Winhance could not write its Autopilot file.");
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
    public async Task<IReadOnlyList<AutopilotMatch>> PreviewRuleAsync(AutopilotRule rule, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        if (rule.Conditions == null)
        {
            return Array.Empty<AutopilotMatch>();
        }

        rule = AutopilotRules.Snapshot(rule) with { Enabled = true };
        if (AutopilotRules.Problem(rule) != null)
        {
            return Array.Empty<AutopilotMatch>();
        }

        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Loaded();
            if (_loadFailed)
            {
                return Array.Empty<AutopilotMatch>();
            }

            return (await LookAsync(cancellationToken, new[] { rule }).ConfigureAwait(false)).Matches;
        }
        finally
        {
            _op.Release();
        }
    }

    /// <summary>Notes when each rule matched (left alone or not), for "rules that never matched" (G14).</summary>
    private void NoteMatched(IReadOnlyList<AutopilotMatch> matches, DateTime now)
    {
        var data = Loaded();
        lock (_gate)
        {
            foreach (var ruleId in matches.Select(m => m.RuleId).Distinct())
            {
                // Saved with the next change; a rule's first match (or the first in an hour) is worth a save of its own.
                if (!data.LastMatched.TryGetValue(ruleId, out var last) || now - last >= TimeSpan.FromHours(1) || now < last)
                {
                    _unsaved = true;
                }

                data.LastMatched[ruleId] = now;
            }
        }
    }

    // ---- Balancing (G9) ----

    /// <summary>Puts back every balance still in effect (the game left the front, or Winhance closes); true when one was.</summary>
    private bool PutBackBalances(string reason)
    {
        var data = Loaded();
        var active = Read(d => d.Actions.Where(a => a.Action == AutopilotActionKind.BackgroundBalance && a.CanUndo).ToList());
        if (active.Count == 0)
        {
            return false;
        }

        var now = Now();
        foreach (var a in active)
        {
            var step = Actuator.RestoreBalance(a.ProcessId, a.CreateTime, a.PriorityBefore, a.IoPriorityBefore, a.MemoryPriorityBefore);
            Replace(data, step.Ok
                ? a with { UndoneUtc = now, UndoResult = $"{step.Message} ({reason})" }
                : a with { UndoResult = $"{step.Message}; tried again in a minute" });
            _log?.Log(step.Ok ? LogLevel.Info : LogLevel.Warning, $"Autopilot: {a.Program} ({a.ProcessId}) put back, {reason}: {step.Message}");
        }

        Save();
        return true;
    }

    /// <summary>When Winhance closes, what balancing lowered is put back: it lasts only while Winhance watches the game.</summary>
    private async Task PutBackOnStopAsync(CancellationToken ct)
    {
        lock (_gate)
        {
            if (_data == null || _loadFailed)
            {
                return;
            }
        }

        try
        {
            await _op.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return; // stopping in a hurry: the next start puts them back on its first look without a game
        }

        try
        {
            PutBackBalances("Winhance closed");
        }
        finally
        {
            _op.Release();
        }
    }

    // ---- The check five minutes later (G14) ----

    /// <summary>At most this many results are checked per look.</summary>
    private const int MaxChecksPerLook = 25;

    /// <summary>Checks each action done at least five minutes ago and not checked yet; true when one was.</summary>
    internal bool CheckResults()
    {
        var now = Now();
        var data = Loaded();
        var due = Read(d => d.Actions
            .Where(a => a.Status == AutopilotActionStatus.Done && a.CheckedUtc == null && now - a.TimeUtc >= CheckDelay)
            .Take(MaxChecksPerLook)
            .ToList());
        if (due.Count == 0)
        {
            return false;
        }

        foreach (var a in due)
        {
            Replace(data, Check(a, now));
        }

        Save();
        return true;
    }

    /// <summary>What an action returned five minutes later: memory now against before, and whether the program came back.</summary>
    private AutopilotActionRecord Check(AutopilotActionRecord a, DateTime now)
    {
        if (now - a.TimeUtc > CheckDelay + CheckLate)
        {
            return a with { CheckedUtc = now, CheckResult = "Not checked: Winhance was not running five minutes after it" };
        }

        if (AutopilotRules.Ends(a.Action))
        {
            var again = Actuator.Running(a.Program).Where(p => p.Id != a.ProcessId || p.CreateTime != a.CreateTime).ToList();
            var memory = again.Aggregate(0UL, (sum, p) => sum + p.WorkingSet);
            var returned = (long)a.MemoryBefore - (long)memory;
            var text = again.Count == 0
                ? $"Five minutes later it has not come back: {MemoryAdvisor.Format(a.MemoryBefore)} returned"
                : a.Action == AutopilotActionKind.Restart
                    ? $"Five minutes later it runs again: {MemoryAdvisor.Format(memory)} in RAM (was {MemoryAdvisor.Format(a.MemoryBefore)})"
                    : $"Five minutes later it was started again (by you or another program): {MemoryAdvisor.Format(memory)} in RAM";
            return a with { CheckedUtc = now, CameBack = again.Count > 0, MemoryChecked = memory, ReturnedBytes = returned, CheckResult = text };
        }

        var look = Actuator.Look(a.ProcessId, a.CreateTime);
        if (look == null)
        {
            return a with { CheckedUtc = now, CheckResult = "Five minutes later it had ended" };
        }

        var back = (long)a.MemoryBefore - (long)look.WorkingSet;
        var words = $"Five minutes later: {MemoryAdvisor.Format(look.WorkingSet)} in RAM (was {MemoryAdvisor.Format(a.MemoryBefore)})"
            + (back > 0 ? $", {MemoryAdvisor.Format((ulong)back)} returned" : back < 0 ? $", it took back {MemoryAdvisor.Format((ulong)-back)}" : string.Empty);
        if (a.Action is AutopilotActionKind.EfficiencyMode or AutopilotActionKind.LowerPriority or AutopilotActionKind.BackgroundBalance)
        {
            words += $"; {AutopilotActuator.PriorityName(look.Priority)}";
        }

        return a with { CheckedUtc = now, MemoryChecked = look.WorkingSet, ReturnedBytes = back, CheckResult = words };
    }

    // ---- Caps and limits per program (G12) ----

    /// <summary>Why a per-program limit cannot be kept as it is, or null.</summary>
    internal static string? LimitProblem(AutopilotProgramLimit limit)
    {
        if (string.IsNullOrWhiteSpace(limit.Program) || limit.Program.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return "Give the program's file name, for example chrome.exe.";
        }

        if (limit.MemoryCapMegabytes == null && limit.CpuPercent == null)
        {
            return "Give a memory cap, a CPU limit or both.";
        }

        if (limit.MemoryCapMegabytes is { } mb && (!double.IsFinite(mb) || mb < AutopilotRules.MinMemoryCapMegabytes || mb > AutopilotRules.MaxMemoryMegabytes))
        {
            return $"A memory cap is between {AutopilotRules.MinMemoryCapMegabytes:0} MB and {AutopilotRules.MaxMemoryMegabytes:0} MB.";
        }

        if (limit.CpuPercent is { } cpu && (!double.IsFinite(cpu) || cpu < 1 || cpu > 100))
        {
            return "A CPU limit is between 1 and 100 %.";
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<AutopilotChangeResult> SetProgramLimitAsync(AutopilotProgramLimit limit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(limit);
        var program = (limit.Program ?? string.Empty).Trim();
        if (program.Length > 0 && !program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            program += ".exe";
        }

        limit = limit with { Program = program };
        if (LimitProblem(limit) is { } problem)
        {
            return new AutopilotChangeResult(false, problem);
        }

        if (GuardReason(new AutopilotCandidate(program, int.MaxValue, 0, 0, null, false, TimeSpan.Zero)) is { } guard)
        {
            return new AutopilotChangeResult(false, $"Not set: {program} is left alone ({guard}).");
        }

        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            if (_loadFailed)
            {
                return new AutopilotChangeResult(false, "Autopilot could not read its rules file; nothing is changed until it can.");
            }

            AutopilotProgramLimit? old;
            lock (_gate)
            {
                old = data.Limits.FirstOrDefault(l => string.Equals(l.Program, program, StringComparison.OrdinalIgnoreCase));
                if (old != null)
                {
                    data.Limits.Remove(old);
                }

                data.Limits.Add(limit);
            }

            if (!Save())
            {
                lock (_gate)
                {
                    data.Limits.Remove(limit);
                    if (old != null)
                    {
                        data.Limits.Add(old);
                    }
                }

                return new AutopilotChangeResult(false, "Not set: Winhance could not write its Autopilot file.");
            }

            // A cap or limit taken away is lifted from the running copies now; a new or changed one applies on the next look.
            var lifted = new List<string>();
            if (limit.MemoryCapMegabytes == null)
            {
                lifted.AddRange(LiftLimits(data, program, AutopilotActionKind.MemoryCap, "the cap was taken off"));
            }

            if (limit.CpuPercent == null)
            {
                lifted.AddRange(LiftLimits(data, program, AutopilotActionKind.CpuLimit, "the limit was taken off"));
            }

            Save();
            _log?.Log(LogLevel.Info, $"Autopilot: limit for {program} set ({Describe(limit)})");
            result = new AutopilotChangeResult(true, $"Set: {Describe(limit)} for {program}. It applies to each running copy within a minute."
                + (lifted.Count > 0 ? " " + string.Join(" ", lifted) : string.Empty));
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    /// <inheritdoc />
    public async Task<AutopilotChangeResult> RemoveProgramLimitAsync(string program, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(program);
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            AutopilotProgramLimit? old;
            lock (_gate)
            {
                old = data.Limits.FirstOrDefault(l => string.Equals(l.Program, program.Trim(), StringComparison.OrdinalIgnoreCase));
                if (old != null)
                {
                    data.Limits.Remove(old);
                }
            }

            if (old == null)
            {
                return new AutopilotChangeResult(false, "There is no limit for that program.");
            }

            if (!Save())
            {
                lock (_gate)
                {
                    data.Limits.Add(old);
                }

                return new AutopilotChangeResult(false, "Not removed: Winhance could not write its Autopilot file.");
            }

            var lifted = LiftLimits(data, old.Program, AutopilotActionKind.MemoryCap, "the limit was removed")
                .Concat(LiftLimits(data, old.Program, AutopilotActionKind.CpuLimit, "the limit was removed"))
                .ToList();
            Save();
            _log?.Log(LogLevel.Info, $"Autopilot: limit for {old.Program} removed");
            result = new AutopilotChangeResult(true, "Removed." + (lifted.Count > 0 ? " " + string.Join(" ", lifted) : string.Empty));
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    /// <summary>Lifts one kind of per-program limit from every running copy that still has it; what happened, in words.</summary>
    private List<string> LiftLimits(Data data, string program, AutopilotActionKind kind, string reason)
    {
        var ruleId = LimitRuleId(program);
        var active = Read(d => d.Actions.Where(a => a.RuleId == ruleId && a.Action == kind && a.CanUndo).ToList());
        var said = new List<string>();
        var now = Now();
        foreach (var a in active)
        {
            var step = Actuator.Unlimit(a.ProcessId, a.CreateTime, kind);
            Replace(data, step.Ok ? a with { UndoneUtc = now, UndoResult = $"{step.Message} ({reason})" } : a with { UndoResult = step.Message });
            said.Add($"{a.Program} ({a.ProcessId}): {step.Message}.");
            _log?.Log(step.Ok ? LogLevel.Info : LogLevel.Warning, $"Autopilot: {Text(kind)} of {a.Program} ({a.ProcessId}): {step.Message}");
        }

        return said;
    }

    /// <summary>Applies the per-program caps and limits to running copies that do not have them yet; how many were applied.</summary>
    private async Task<int> ApplyProgramLimitsAsync(IReadOnlyList<AutopilotCandidate> candidates, CancellationToken ct)
    {
        var data = Loaded();
        var limits = Read(d => d.Limits.ToList());
        var done = 0;
        foreach (var limit in limits)
        {
            var ruleId = LimitRuleId(limit.Program);
            foreach (var c in candidates.Where(c => string.Equals(c.Name, limit.Program, StringComparison.OrdinalIgnoreCase)))
            {
                if (GuardReason(c) != null)
                {
                    continue;
                }

                foreach (var (kind, value) in new[] { (AutopilotActionKind.MemoryCap, limit.MemoryCapMegabytes), (AutopilotActionKind.CpuLimit, limit.CpuPercent) })
                {
                    if (value is not { } v || done >= MaxActionsPerLook)
                    {
                        continue;
                    }

                    var now = Now();
                    AutopilotActionRecord? current = null;
                    var skip = Read(d =>
                    {
                        current = d.Actions.LastOrDefault(a => a.RuleId == ruleId && a.Action == kind && a.ProcessId == c.Id && a.CreateTime == c.CreateTime && a.CanUndo);
                        return (current != null && current.LimitValue.Equals(v))
                            || d.OptOuts.Contains(OptOutKey(kind, c.Id, c.CreateTime))
                            || d.Actions.Any(a => a.RuleId == ruleId && a.Action == kind && a.ProcessId == c.Id && a.CreateTime == c.CreateTime
                                && a.Status == AutopilotActionStatus.Failed && a.LimitValue.Equals(v) && now - a.TimeUtc < RetryAfter);
                    });
                    if (skip)
                    {
                        continue;
                    }

                    var look = Actuator.Look(c.Id, c.CreateTime);
                    if (look == null)
                    {
                        continue;
                    }

                    var record = new AutopilotActionRecord(
                        Guid.NewGuid().ToString("N"), now, ruleId, $"Limit for {limit.Program}", kind, c.Name, c.Id, c.CreateTime, AutopilotActionStatus.Pending)
                    {
                        Before = BeforeText(kind, look, c.PrivateBytes),
                        MemoryBefore = look.WorkingSet,
                        LimitValue = v,
                        Result = "Starting",
                    };
                    var kept = Read(d => d.Actions.ToList());
                    Add(data, record);
                    if (!Save())
                    {
                        lock (_gate)
                        {
                            data.Actions.Clear();
                            data.Actions.AddRange(kept);
                        }

                        return done; // no action without its record
                    }

                    var step = await ActAsync(kind, v, c.Id, c.CreateTime, ct).ConfigureAwait(false);
                    Replace(data, Completed(record, step, " (set for this program by you)"));
                    if (step.Ok && current != null)
                    {
                        Replace(data, current with { UndoneUtc = now, UndoResult = "Replaced by the new value" });
                    }

                    Save();
                    _log?.Log(step.Ok ? LogLevel.Info : LogLevel.Warning, $"Autopilot: {Text(kind)} for {c.Name} ({c.Id}): {step.Message}");
                    done++;
                }
            }
        }

        return done;
    }

    private static string Describe(AutopilotProgramLimit limit) => string.Join(" and ", new[]
    {
        limit.MemoryCapMegabytes is { } mb ? $"memory cap {mb:0.#} MB" : null,
        limit.CpuPercent is { } cpu ? $"CPU limit {cpu:0.#} %" : null,
    }.Where(t => t != null));

    // ---- Profiles (G13) ----

    /// <summary>Why a profile cannot be kept as it is, or null.</summary>
    internal static string? ProfileProblem(AutopilotProfile profile)
    {
        if (string.IsNullOrWhiteSpace(profile.Id) || string.IsNullOrWhiteSpace(profile.Name))
        {
            return "A profile needs a name.";
        }

        if (profile.Rules == null || !Enum.IsDefined(profile.Trigger))
        {
            return "Autopilot does not know that profile's switches.";
        }

        if (profile.Trigger == AutopilotProfileTrigger.ProgramInFront && (profile.Programs == null || profile.Programs.Count == 0))
        {
            return "Name at least one program for \"while a program is in front\".";
        }

        return null;
    }

    /// <summary>A copy of a profile no caller can change afterwards.</summary>
    private static AutopilotProfile SnapshotProfile(AutopilotProfile p) => p with
    {
        Rules = new System.Collections.ObjectModel.ReadOnlyDictionary<string, bool>(new Dictionary<string, bool>(p.Rules)),
        Programs = Array.AsReadOnly((p.Programs ?? Array.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray()),
    };

    /// <inheritdoc />
    public Task<AutopilotChangeResult> ChooseProfileAsync(string? profileId, CancellationToken cancellationToken = default) =>
        ProfileChangeAsync(cancellationToken, data =>
        {
            if (profileId != null && data.Profiles.All(p => p.Id != profileId))
            {
                return "That profile is not there.";
            }

            data.ChosenProfile = profileId;
            return null;
        });

    /// <inheritdoc />
    public Task<AutopilotChangeResult> SetAutoSwitchProfilesAsync(bool on, CancellationToken cancellationToken = default) =>
        ProfileChangeAsync(cancellationToken, data =>
        {
            data.AutoSwitchProfiles = on;
            return null;
        });

    /// <inheritdoc />
    public Task<AutopilotChangeResult> SaveProfileAsync(AutopilotProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (ProfileProblem(profile) is { } problem)
        {
            return Task.FromResult(new AutopilotChangeResult(false, problem));
        }

        var copy = SnapshotProfile(profile);
        return ProfileChangeAsync(cancellationToken, data =>
        {
            var at = data.Profiles.FindIndex(p => p.Id == copy.Id);
            if (at >= 0)
            {
                data.Profiles[at] = copy with { BuiltIn = data.Profiles[at].BuiltIn };
            }
            else
            {
                data.Profiles.Add(copy with { BuiltIn = false });
            }

            if (data.ActiveProfile == copy.Id)
            {
                data.ActiveProfile = null; // applied again below with its new switches
            }

            return null;
        });
    }

    /// <summary>A change to the profiles under the lock, then the profile that should be in effect now is applied and saved.</summary>
    private async Task<AutopilotChangeResult> ProfileChangeAsync(CancellationToken ct, Func<Data, string?> change)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        AutopilotChangeResult result;
        try
        {
            var data = Loaded();
            if (_loadFailed)
            {
                return new AutopilotChangeResult(false, "Autopilot could not read its rules file; nothing is changed until it can.");
            }

            string? refused;
            lock (_gate)
            {
                refused = change(data);
            }

            if (refused != null)
            {
                return new AutopilotChangeResult(false, refused);
            }

            var frontPid = Actuator.ForegroundProcessId();
            SwitchProfile(_onBattery(), _gameInFront(), frontPid > 0 ? Actuator.ProcessName(frontPid) : null);
            var active = Read(d => d.Profiles.FirstOrDefault(p => p.Id == d.ActiveProfile));
            var chosen = Read(d => d.ChosenProfile);
            var text = active == null
                ? "Saved. No profile is in effect."
                : active.Id == chosen || active.Trigger == AutopilotProfileTrigger.Manual
                    ? $"Saved. {active.Name} is in effect."
                    : $"Saved. {active.Name} is in effect while {TriggerText(active)}; then {(chosen == null ? "the rules go back as they were" : Read(d => d.Profiles.FirstOrDefault(p => p.Id == chosen)?.Name) + " is")}.";
            result = Save()
                ? new AutopilotChangeResult(true, text)
                : new AutopilotChangeResult(false, "Changed for now, but that could not be saved yet. Winhance keeps trying.");
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    private static string TriggerText(AutopilotProfile p) => p.Trigger switch
    {
        AutopilotProfileTrigger.GameInFront => "a game is in front",
        AutopilotProfileTrigger.OnBattery => "the PC runs on battery",
        AutopilotProfileTrigger.ProgramInFront => string.Join(" or ", p.Programs) + " is in front",
        _ => "picked by hand",
    };

    /// <summary>The profile that should be in effect now, and why.</summary>
    private static (AutopilotProfile? Profile, string Why) Desired(Data data, bool battery, bool game, string? front)
    {
        if (data.AutoSwitchProfiles)
        {
            if (front != null && data.Profiles.FirstOrDefault(p => p.Trigger == AutopilotProfileTrigger.ProgramInFront
                && p.Programs.Contains(front, StringComparer.OrdinalIgnoreCase)) is { } program)
            {
                return (program, $"{front} is in front");
            }

            if (game && data.Profiles.FirstOrDefault(p => p.Trigger == AutopilotProfileTrigger.GameInFront) is { } gaming)
            {
                return (gaming, "a game is in front");
            }

            if (battery && data.Profiles.FirstOrDefault(p => p.Trigger == AutopilotProfileTrigger.OnBattery) is { } onBattery)
            {
                return (onBattery, "on battery");
            }
        }

        return (data.Profiles.FirstOrDefault(p => p.Id == data.ChosenProfile), "picked by hand");
    }

    /// <summary>
    /// Puts the profile that should be in effect into effect, quietly (a log line, no notice). Switching changes only
    /// the rules the new profile lists; leaving a profile puts back what it changed unless the next one lists it. A
    /// rule a profile turns off keeps whether it may act; one it turns on that never watched starts its watch-only day.
    /// True when anything changed.
    /// </summary>
    private bool SwitchProfile(bool battery, bool game, string? front)
    {
        var data = Loaded();
        if (_loadFailed)
        {
            return false;
        }

        var now = Now();
        AutopilotProfile? target;
        string why;
        int switched;
        lock (_gate)
        {
            (target, why) = Desired(data, battery, game, front);
            if (target?.Id == data.ActiveProfile)
            {
                return false;
            }

            switched = 0;
            void Set(string ruleId, bool on)
            {
                var at = data.Rules.FindIndex(r => r.Id == ruleId);
                if (at < 0)
                {
                    return;
                }

                var r = data.Rules[at];
                var next = on
                    ? AutopilotRules.Problem(r) == null ? r with { Enabled = true, WatchStartedUtc = r.WatchStartedUtc ?? now } : r
                    : r with { Enabled = false };
                if (next != r)
                {
                    data.Rules[at] = next;
                    switched++;
                }
            }

            // What the profile being left changed and the next one does not list goes back as it was.
            foreach (var (ruleId, before) in data.BeforeProfile.Where(b => target == null || !target.Rules.ContainsKey(b.Key)).ToList())
            {
                Set(ruleId, before);
                data.BeforeProfile.Remove(ruleId);
            }

            if (target != null)
            {
                foreach (var (ruleId, on) in target.Rules)
                {
                    if (data.Rules.FirstOrDefault(r => r.Id == ruleId) is { } rule && !data.BeforeProfile.ContainsKey(ruleId))
                    {
                        data.BeforeProfile[ruleId] = rule.Enabled;
                    }

                    Set(ruleId, on);
                }
            }

            data.ActiveProfile = target?.Id;
        }

        Save();
        _log?.Log(LogLevel.Info, target == null
            ? $"Autopilot: no profile in effect; {switched} rule switch(es) put back"
            : $"Autopilot: profile {target.Name} in effect ({why}); {switched} rule switch(es) changed");
        return true;
    }

    /// <summary>The user switched a rule by hand: leaving a profile no longer puts back its earlier switch.</summary>
    private void ForgetProfileSnapshot(string ruleId)
    {
        var data = Loaded();
        lock (_gate)
        {
            data.BeforeProfile.Remove(ruleId);
        }
    }
}
