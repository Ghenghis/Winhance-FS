using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>
/// Autopilot section (plan Z10, G5 to G7, G9, G12 to G14): the rules with their switch and state, what each matches
/// now, the watch-only report (seeing it is what lets a rule act), the action log with Undo and the five-minute check,
/// the rule editor (add, edit, remove), the profile picker and the memory caps and CPU limits per program.
/// </summary>
public partial class MemoryCleanerViewModel
{
    /// <summary>How far back the action log on the page goes.</summary>
    public static readonly TimeSpan AutopilotLogSpan = TimeSpan.FromDays(7);

    private int _autopilotLoading;
    private int _autopilotAgain;
    private bool _autopilotSubscribed;

    /// <summary>Memory Autopilot (set by the app; none in design mode and most tests).</summary>
    public IAutopilotService? Autopilot { get; init; }

    [ObservableProperty]
    private bool _isAutopilotSection;

    [ObservableProperty]
    private string _autopilotStatus = string.Empty;

    [ObservableProperty]
    private AutopilotRuleRow? _selectedAutopilotRule;

    [ObservableProperty]
    private string _autopilotReportTitle = "Select a rule to see its watch-only report.";

    [ObservableProperty]
    private string _autopilotMessage = string.Empty;

    public ObservableCollection<AutopilotRuleRow> AutopilotRuleRows { get; } = new();

    public ObservableCollection<AutopilotActionRow> AutopilotReport { get; } = new();

    public ObservableCollection<AutopilotActionRow> AutopilotActions { get; } = new();

    /// <summary>The rule being added or edited (null: the editor is closed and the report shows).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAutopilotEditorOpen), nameof(IsAutopilotReportShown))]
    private AutopilotRuleEditor? _autopilotEditor;

    public bool IsAutopilotEditorOpen => AutopilotEditor != null;

    public bool IsAutopilotReportShown => AutopilotEditor == null;

    /// <summary>The profile picker: "None" and every profile.</summary>
    public ObservableCollection<AutopilotProfileChoice> AutopilotProfiles { get; } = new();

    [ObservableProperty]
    private AutopilotProfileChoice? _selectedAutopilotProfile;

    /// <summary>Which profile is in effect and why ("In effect: Gaming, while a game is in front. Picked by hand: Work.").</summary>
    [ObservableProperty]
    private string _autopilotProfileText = string.Empty;

    [ObservableProperty]
    private bool _autopilotAutoSwitch;

    /// <summary>Memory caps and CPU limits set per program.</summary>
    public ObservableCollection<AutopilotLimitRow> AutopilotLimits { get; } = new();

    [ObservableProperty]
    private string _limitProgram = string.Empty;

    [ObservableProperty]
    private string _limitMemory = string.Empty;

    [ObservableProperty]
    private string _limitCpu = string.Empty;

    // Set while the page fills the picker, so that is not taken as the user picking a profile.
    private bool _fillingProfiles;

    partial void OnIsAutopilotSectionChanged(bool value)
    {
        if (value)
        {
            if (Autopilot != null && !_autopilotSubscribed)
            {
                _autopilotSubscribed = true;
                Autopilot.Changed += (_, _) =>
                {
                    if (IsAutopilotSection)
                    {
                        Dispatch(() => _ = RefreshAutopilotAsync());
                    }
                };
            }

            _ = RefreshAutopilotAsync();
        }
    }

    partial void OnSelectedAutopilotRuleChanged(AutopilotRuleRow? value) => _ = ShowAutopilotReportAsync(value);

    partial void OnSelectedAutopilotProfileChanged(AutopilotProfileChoice? value)
    {
        if (_fillingProfiles || value == null || Autopilot == null || value.Id == Autopilot.ChosenProfileId)
        {
            return;
        }

        _ = RunAutopilotChangeAsync(a => a.ChooseProfileAsync(value.Id));
    }

    /// <summary>Opens the editor for a new rule.</summary>
    [RelayCommand]
    private void NewAutopilotRule() => AutopilotEditor = new AutopilotRuleEditor(this, null);

    internal void EditAutopilotRule(AutopilotRule rule) => AutopilotEditor = new AutopilotRuleEditor(this, rule);

    [RelayCommand]
    private Task ToggleAutopilotAutoSwitchAsync() => RunAutopilotChangeAsync(a => a.SetAutoSwitchProfilesAsync(!a.AutoSwitchProfiles));

    /// <summary>Saves the rules' switches as they are now into the picked profile.</summary>
    [RelayCommand]
    private Task SaveSwitchesToProfileAsync()
    {
        var autopilot = Autopilot;
        var picked = autopilot?.Profiles.FirstOrDefault(p => p.Id == SelectedAutopilotProfile?.Id);
        if (autopilot == null || picked == null)
        {
            AutopilotMessage = "Pick a profile first.";
            return Task.CompletedTask;
        }

        var switches = autopilot.Rules.ToDictionary(r => r.Id, r => r.Enabled);
        return RunAutopilotChangeAsync(a => a.SaveProfileAsync(picked with { Rules = switches }));
    }

    /// <summary>Sets a memory cap and CPU limit for a program by name.</summary>
    [RelayCommand]
    private Task SetProgramLimitAsync()
    {
        if (!TryNumber(LimitMemory, out var memory) || !TryNumber(LimitCpu, out var cpu))
        {
            AutopilotMessage = "The cap and the limit are numbers (leave one empty for none).";
            return Task.CompletedTask;
        }

        return RunAutopilotChangeAsync(a => a.SetProgramLimitAsync(new AutopilotProgramLimit(LimitProgram, memory, cpu)));
    }

    /// <summary>Reads an optional number typed in this culture or with a dot; empty is null.</summary>
    internal static bool TryNumber(string? text, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        if (double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var v)
            || double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
        {
            value = v;
            return true;
        }

        return false;
    }

    [RelayCommand]
    public async Task RefreshAutopilotAsync()
    {
        if (Autopilot == null)
        {
            AutopilotStatus = "Autopilot is not available here.";
            return;
        }

        if (Interlocked.Exchange(ref _autopilotLoading, 1) == 1)
        {
            // A change while a refresh runs: that refresh runs once more when it is done (it may have read the old rules).
            Interlocked.Exchange(ref _autopilotAgain, 1);
            return;
        }

        try
        {
            do
            {
                Interlocked.Exchange(ref _autopilotAgain, 0);
                if (!await RefreshAutopilotOnceAsync())
                {
                    return;
                }
            }
            while (Interlocked.Exchange(ref _autopilotAgain, 0) == 1);
        }
        finally
        {
            Interlocked.Exchange(ref _autopilotLoading, 0);
        }
    }

    /// <summary>One refresh of the section; false when the page closed meanwhile.</summary>
    private async Task<bool> RefreshAutopilotOnceAsync()
    {
        var autopilot = Autopilot!;
        IReadOnlyList<AutopilotMatch> preview;
        try
        {
            preview = await autopilot.PreviewAsync(_pageCts.Token);
        }
        catch (OperationCanceledException)
        {
            return false;
        }

        var selected = SelectedAutopilotRule?.Rule.Id;

        // Values typed but not applied yet stay as typed while the saved rule is the same.
        var drafts = AutopilotRuleRows.ToDictionary(r => r.Rule.Id, r => r);
        AutopilotRuleRows.Clear();
        foreach (var rule in autopilot.Rules)
        {
            var row = new AutopilotRuleRow(this, rule, autopilot.StateOf(rule), preview.Where(m => m.RuleId == rule.Id).ToList(), autopilot.WatchPeriod);
            if (drafts.TryGetValue(rule.Id, out var old))
            {
                row.KeepDrafts(old);
            }

            AutopilotRuleRows.Add(row);
        }

        AutopilotActions.Clear();
        foreach (var record in autopilot.GetActions(DateTime.UtcNow - AutopilotLogSpan).Take(300))
        {
            AutopilotActions.Add(new AutopilotActionRow(this, record));
        }

        AutopilotStatus = autopilot.Status;
        FillProfiles(autopilot);
        AutopilotLimits.Clear();
        foreach (var limit in autopilot.ProgramLimits ?? Array.Empty<AutopilotProgramLimit>())
        {
            AutopilotLimits.Add(new AutopilotLimitRow(this, limit));
        }

        if (selected != null)
        {
            SetProperty(ref _selectedAutopilotRule, AutopilotRuleRows.FirstOrDefault(r => r.Rule.Id == selected), nameof(SelectedAutopilotRule));

            // A report on screen whose watch-only day just ended counts as shown, as when it is selected.
            if (IsAutopilotSection)
            {
                await ShowAutopilotReportAsync(SelectedAutopilotRule);
            }
            else
            {
                FillReport(SelectedAutopilotRule);
            }
        }

        return true;
    }

    /// <summary>Fills the profile picker and says which profile is in effect and why.</summary>
    private void FillProfiles(IAutopilotService autopilot)
    {
        var profiles = autopilot.Profiles ?? Array.Empty<AutopilotProfile>();
        _fillingProfiles = true;
        try
        {
            AutopilotProfiles.Clear();
            AutopilotProfiles.Add(new AutopilotProfileChoice(null, "None (rules as you set them)"));
            foreach (var p in profiles)
            {
                AutopilotProfiles.Add(new AutopilotProfileChoice(p.Id, p.Name + p.Trigger switch
                {
                    AutopilotProfileTrigger.GameInFront => " (by itself while a game is in front)",
                    AutopilotProfileTrigger.OnBattery => " (by itself on battery)",
                    AutopilotProfileTrigger.ProgramInFront => $" (by itself while {string.Join(" or ", p.Programs)} is in front)",
                    _ => string.Empty,
                }));
            }

            SelectedAutopilotProfile = AutopilotProfiles.FirstOrDefault(c => c.Id == autopilot.ChosenProfileId);
            AutopilotAutoSwitch = autopilot.AutoSwitchProfiles;
        }
        finally
        {
            _fillingProfiles = false;
        }

        var active = profiles.FirstOrDefault(p => p.Id == autopilot.ActiveProfileId);
        var chosen = profiles.FirstOrDefault(p => p.Id == autopilot.ChosenProfileId);
        AutopilotProfileText = (active == null ? "No profile is in effect." : $"In effect: {active.Name}.")
            + (chosen != null && chosen.Id != active?.Id ? $" Picked by hand: {chosen.Name} (in effect again when the automatic one ends)." : string.Empty)
            + (autopilot.AutoSwitchProfiles ? string.Empty : " Profiles do not switch by themselves.");
    }

    /// <summary>Shows a rule's watch-only report; once its watch-only day is over, this is what lets it act.</summary>
    private async Task ShowAutopilotReportAsync(AutopilotRuleRow? row)
    {
        var report = FillReport(row);
        if (row == null || Autopilot == null || report is not { Over: true } || row.State != AutopilotRuleState.ReportWaiting)
        {
            return;
        }

        var result = await Autopilot.MarkReportShownAsync(new[] { row.Rule.Id });
        if (!result.Ok)
        {
            AutopilotMessage = result.Message;
        }
    }

    private AutopilotWatchReport? FillReport(AutopilotRuleRow? row)
    {
        AutopilotReport.Clear();
        if (row == null || Autopilot == null)
        {
            AutopilotReportTitle = "Select a rule to see its watch-only report.";
            return null;
        }

        var report = Autopilot.GetWatchReport(row.Rule.Id);
        if (report == null)
        {
            AutopilotReportTitle = $"{row.Name}: no watch-only day yet (switch it on to start one).";
            return null;
        }

        foreach (var entry in report.WouldHave)
        {
            AutopilotReport.Add(new AutopilotActionRow(this, entry));
        }

        var day = $"{report.StartedUtc.ToLocalTime():g} to {report.EndsUtc.ToLocalTime():g}";
        AutopilotReportTitle = (report.Over ? $"{row.Name}: watch-only day {day} is over. " : $"{row.Name}: watching, {day}. ")
            + (report.WouldHave.Count == 0 ? "It would have done nothing." : $"It would have acted {report.WouldHave.Count} time(s):");
        return report;
    }

    internal async Task RunAutopilotChangeAsync(Func<IAutopilotService, Task<AutopilotChangeResult>> change)
    {
        if (Autopilot == null)
        {
            return;
        }

        try
        {
            var result = await change(Autopilot);
            AutopilotMessage = result.Message;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            AutopilotMessage = ex.Message;
        }

        await RefreshAutopilotAsync();
    }

    internal static string StateText(AutopilotRuleState state, AutopilotRule rule, TimeSpan watch, DateTime nowUtc) => state switch
    {
        AutopilotRuleState.Off => "Off",
        AutopilotRuleState.Watching => rule.WatchStartedUtc is { } s
            ? $"Watch only, {Math.Max(1, Math.Ceiling((s + watch - nowUtc).TotalHours)):0} h left"
            : "Watch only",
        AutopilotRuleState.ReportWaiting => "Watch only: day over, see its report",
        AutopilotRuleState.ReadyToAct => rule.Action == AutopilotActionKind.Restart && !rule.AllowRestart
            ? "Watch only: allow restarts to let it act"
            : rule.Action == AutopilotActionKind.End && !rule.AllowRestart
                ? "Watch only: allow ending to let it act"
                : "Watch only: can be let act",
        AutopilotRuleState.Acting => "Acting",
        _ => state.ToString(),
    };
}

/// <summary>One rule on the Autopilot section, with its switches and an editor for its values.</summary>
public partial class AutopilotRuleRow : ObservableObject
{
    private readonly MemoryCleanerViewModel _owner;

    public AutopilotRuleRow(MemoryCleanerViewModel owner, AutopilotRule rule, AutopilotRuleState state, IReadOnlyList<AutopilotMatch> matches, TimeSpan watch)
    {
        _owner = owner;
        Rule = rule;
        State = state;
        Matches = matches;
        StateText = MemoryCleanerViewModel.StateText(state, rule, watch, DateTime.UtcNow);
        Conditions = rule.Conditions.Select(c => new AutopilotConditionEdit(c)).ToList();
    }

    /// <summary>Takes over values typed in <paramref name="old"/> and not applied, where the saved value is still the same.</summary>
    internal void KeepDrafts(AutopilotRuleRow old)
    {
        if (old.Conditions.Count != Conditions.Count)
        {
            return;
        }

        for (var i = 0; i < Conditions.Count; i++)
        {
            if (old.Conditions[i].IsEdited && old.Conditions[i].Condition == Conditions[i].Condition)
            {
                Conditions[i].Value = old.Conditions[i].Value;
            }
        }
    }

    public AutopilotRule Rule { get; }

    public AutopilotRuleState State { get; }

    public IReadOnlyList<AutopilotMatch> Matches { get; }

    public string Name => Rule.Name;

    public string Summary => AutopilotRules.Describe(Rule);

    public bool Enabled => Rule.Enabled;

    public bool IsRestart => Rule.Action == AutopilotActionKind.Restart;

    public bool IsEnd => Rule.Action == AutopilotActionKind.End;

    public bool AllowRestart => Rule.AllowRestart;

    public bool IsActing => State == AutopilotRuleState.Acting;

    public bool CanLetAct => State == AutopilotRuleState.ReadyToAct && (!AutopilotRules.Ends(Rule.Action) || Rule.AllowRestart);

    /// <summary>A rule the user added: it can be removed (built-in ones only switched off).</summary>
    public bool IsUserRule => !Rule.BuiltIn;

    public string StateText { get; }

    public IReadOnlyList<AutopilotConditionEdit> Conditions { get; }

    /// <summary>The preview: what it matches now, and what it would leave alone and why.</summary>
    public string MatchText
    {
        get
        {
            if (!Rule.Enabled)
            {
                return string.Empty;
            }

            if (Matches.Count == 0)
            {
                return "Matches nothing now.";
            }

            var acted = Matches.Where(m => m.LeftAloneBecause == null).Select(m => $"{m.Program} ({m.ProcessId}, {MemoryCleanerViewModel.Size(m.PrivateBytes)})").ToList();
            var left = Matches.Where(m => m.LeftAloneBecause != null).Select(m => $"{m.Program}: {m.LeftAloneBecause}").ToList();
            var text = acted.Count == 0 ? "Matches now: nothing it may touch." : "Matches now: " + string.Join(", ", acted.Take(6)) + (acted.Count > 6 ? $" and {acted.Count - 6} more" : string.Empty) + ".";
            if (left.Count > 0)
            {
                text += " Left alone: " + string.Join("; ", left.Take(4)) + (left.Count > 4 ? $" and {left.Count - 4} more" : string.Empty) + ".";
            }

            return text;
        }
    }

    [RelayCommand]
    private Task ToggleEnabledAsync() => _owner.RunAutopilotChangeAsync(a => a.SetEnabledAsync(Rule.Id, !Rule.Enabled));

    [RelayCommand]
    private Task LetActAsync() => _owner.RunAutopilotChangeAsync(a => a.SetActingAsync(Rule.Id, true));

    [RelayCommand]
    private Task WatchOnlyAsync() => _owner.RunAutopilotChangeAsync(a => a.SetActingAsync(Rule.Id, false));

    [RelayCommand]
    private Task ToggleAllowRestartAsync() => _owner.RunAutopilotChangeAsync(a => a.SetAllowRestartAsync(Rule.Id, !Rule.AllowRestart));

    /// <summary>Opens the editor with this rule: its conditions and action can be changed (a change watches a new day).</summary>
    [RelayCommand]
    private void Edit() => _owner.EditAutopilotRule(Rule);

    /// <summary>Removes a rule the user added, after asking.</summary>
    [RelayCommand]
    private Task RemoveAsync()
    {
        if (!_owner.Confirm("Autopilot", $"Remove the rule \"{Rule.Name}\"? What it did stays in the action log, with its Undo."))
        {
            return Task.CompletedTask;
        }

        return _owner.RunAutopilotChangeAsync(a => a.RemoveRuleAsync(Rule.Id));
    }

    /// <summary>Saves the edited values; a changed rule watches for a new day before it can act.</summary>
    [RelayCommand]
    private Task ApplyAsync()
    {
        var conditions = new List<AutopilotCondition>();
        foreach (var edit in Conditions)
        {
            if (!edit.HasValue)
            {
                conditions.Add(edit.Condition);
                continue;
            }

            if (!double.TryParse(edit.Value, NumberStyles.Float, CultureInfo.CurrentCulture, out var value)
                && !double.TryParse(edit.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out value))
            {
                _owner.AutopilotMessage = $"\"{edit.Value}\" is not a number ({edit.Label}).";
                return Task.CompletedTask;
            }

            conditions.Add(edit.Condition with { Value = value });
        }

        return _owner.RunAutopilotChangeAsync(a => a.SaveRuleAsync(Rule with { Conditions = conditions }));
    }
}

/// <summary>One condition of a rule in the editor: its words, its value and the value's unit.</summary>
public partial class AutopilotConditionEdit : ObservableObject
{
    public AutopilotConditionEdit(AutopilotCondition condition)
    {
        Condition = condition;

        // The value exactly as saved (rounded text would be refused or saved as another value on the next Apply).
        Saved = condition.Value.ToString("R", CultureInfo.CurrentCulture);
        _value = Saved;
    }

    public AutopilotCondition Condition { get; }

    /// <summary>The saved value as text.</summary>
    public string Saved { get; }

    /// <summary>Whether a value was typed that is not applied yet.</summary>
    public bool IsEdited => HasValue && Value != Saved;

    public bool HasValue => AutopilotRules.HasValue(Condition.Kind);

    public string Label => AutopilotRules.Label(Condition.Kind);

    public string Unit => AutopilotRules.Unit(Condition.Kind);

    [ObservableProperty]
    private string _value;
}

/// <summary>One entry of the action log or the watch-only report.</summary>
public partial class AutopilotActionRow : ObservableObject
{
    private readonly MemoryCleanerViewModel _owner;

    public AutopilotActionRow(MemoryCleanerViewModel owner, AutopilotActionRecord record)
    {
        _owner = owner;
        Record = record;
    }

    public AutopilotActionRecord Record { get; }

    public string TimeText => Record.TimeUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public string ProgramText => $"{Record.Program} ({Record.ProcessId})";

    public string ActionText => Record.Action switch
    {
        AutopilotActionKind.Trim => "Trim",
        AutopilotActionKind.EfficiencyMode => "Efficiency mode",
        AutopilotActionKind.LowerPriority => "Lower priority",
        AutopilotActionKind.End => "End",
        AutopilotActionKind.MemoryCap => "Memory cap",
        AutopilotActionKind.CpuLimit => "CPU limit",
        AutopilotActionKind.BackgroundBalance => "Balance (game in front)",
        _ => "Restart",
    };

    /// <summary>What the check five minutes later found (plan G14).</summary>
    public string CheckText => Record.CheckResult
        ?? (Record.Status == AutopilotActionStatus.Done ? "Checked five minutes after it" : string.Empty);

    public string StatusText => Record.UndoneUtc != null
        ? "Undone"
        : Record.Status switch
        {
            AutopilotActionStatus.WouldHave => "Would have (watch only)",
            AutopilotActionStatus.Pending => "Running",
            AutopilotActionStatus.Done => "Done",
            AutopilotActionStatus.Failed => "Failed",
            _ => "Interrupted",
        };

    public string Before => Record.Before;

    public string After => Record.After;

    /// <summary>The result, the undo's result, and why there is no undo.</summary>
    public string ResultText => string.Join(". ", new[] { Record.Result, Record.UndoResult, Record.CanUndo ? null : Record.NoUndoReason }
        .Where(t => !string.IsNullOrEmpty(t)));

    public string RuleName => Record.RuleName;

    public bool CanUndo => Record.CanUndo;

    [RelayCommand]
    private Task UndoAsync() => _owner.RunAutopilotChangeAsync(a => a.UndoAsync(Record.Id));
}

/// <summary>One choice in a picker: a value and its words.</summary>
public sealed record AutopilotChoice<T>(T Value, string Label);

/// <summary>One profile in the picker (Id null: none).</summary>
public sealed record AutopilotProfileChoice(string? Id, string Name);

/// <summary>One program's cap and limit, with Remove.</summary>
public partial class AutopilotLimitRow : ObservableObject
{
    private readonly MemoryCleanerViewModel _owner;

    public AutopilotLimitRow(MemoryCleanerViewModel owner, AutopilotProgramLimit limit)
    {
        _owner = owner;
        Limit = limit;
    }

    public AutopilotProgramLimit Limit { get; }

    public string Program => Limit.Program;

    public string Text => string.Join(", ", new[]
    {
        Limit.MemoryCapMegabytes is { } mb ? $"memory at most {mb:0.#} MB" : null,
        Limit.CpuPercent is { } cpu ? $"CPU at most {cpu:0.#} %" : null,
    }.Where(t => t != null));

    [RelayCommand]
    private Task RemoveAsync() => _owner.RunAutopilotChangeAsync(a => a.RemoveProgramLimitAsync(Limit.Program));
}

/// <summary>
/// The rule editor (plan G5): a name, conditions picked from a list (memory over X, leaking, in the background for Y,
/// on battery, CPU over or under, a game in front), and an action (trim, Efficiency mode, lower priority, restart, end,
/// memory cap, CPU limit, balance while a game is in front). Preview shows what it would match now; Save adds or
/// changes the rule, which then watches for a day before it can act.
/// </summary>
public partial class AutopilotRuleEditor : ObservableObject
{
    private readonly MemoryCleanerViewModel _owner;
    private readonly AutopilotRule? _existing;

    public AutopilotRuleEditor(MemoryCleanerViewModel owner, AutopilotRule? existing)
    {
        _owner = owner;
        _existing = existing;
        _name = existing?.Name ?? string.Empty;
        _action = existing?.Action ?? AutopilotActionKind.Trim;
        _actionValue = existing is { } e && AutopilotRules.HasValue(e.Action) ? e.ActionValue.ToString("R", CultureInfo.CurrentCulture) : string.Empty;
        var conditions = existing?.Conditions ?? new[]
        {
            new AutopilotCondition(AutopilotConditionKind.MemoryOver, 500),
            new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 30),
        };
        foreach (var c in conditions)
        {
            Conditions.Add(new AutopilotConditionDraft(this, c));
        }
    }

    public static IReadOnlyList<AutopilotChoice<AutopilotConditionKind>> ConditionChoices { get; } =
        Enum.GetValues<AutopilotConditionKind>().Select(k => new AutopilotChoice<AutopilotConditionKind>(k, AutopilotRules.Label(k))).ToList();

    public static IReadOnlyList<AutopilotChoice<AutopilotActionKind>> ActionChoices { get; } =
        Enum.GetValues<AutopilotActionKind>().Select(k => new AutopilotChoice<AutopilotActionKind>(k, AutopilotRules.Label(k))).ToList();

    /// <summary>Whether it changes an existing rule (else it adds one).</summary>
    public bool IsEdit => _existing != null;

    public string Title => _existing == null ? "New rule" : $"Edit \"{_existing.Name}\"";

    public ObservableCollection<AutopilotConditionDraft> Conditions { get; } = new();

    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ActionHasValue), nameof(ActionUnit))]
    private AutopilotActionKind _action;

    [ObservableProperty]
    private string _actionValue;

    [ObservableProperty]
    private string _previewText = string.Empty;

    public bool ActionHasValue => AutopilotRules.HasValue(Action);

    public string ActionUnit => AutopilotRules.Unit(Action);

    [RelayCommand]
    private void AddCondition() => Conditions.Add(new AutopilotConditionDraft(this, new AutopilotCondition(AutopilotConditionKind.CpuOver, 10)));

    internal void Remove(AutopilotConditionDraft draft) => Conditions.Remove(draft);

    /// <summary>The rule as typed, or the reason it is not a rule yet.</summary>
    internal AutopilotRule? Build(out string? problem)
    {
        var conditions = new List<AutopilotCondition>();
        foreach (var draft in Conditions)
        {
            double value = 0;
            if (draft.HasValue)
            {
                if (!MemoryCleanerViewModel.TryNumber(draft.Value, out var typed) || typed == null)
                {
                    problem = $"\"{draft.Value}\" is not a number ({AutopilotRules.Label(draft.Kind)}).";
                    return null;
                }

                value = typed.Value;
            }

            conditions.Add(new AutopilotCondition(draft.Kind, value));
        }

        double actionValue = 0;
        if (ActionHasValue)
        {
            if (!MemoryCleanerViewModel.TryNumber(ActionValue, out var typed) || typed == null)
            {
                problem = $"Give the {(Action == AutopilotActionKind.MemoryCap ? "cap in MB" : "limit in %")}.";
                return null;
            }

            actionValue = typed.Value;
        }

        var name = Name.Trim();
        var rule = _existing != null
            ? _existing with { Name = name, Conditions = conditions, Action = Action, ActionValue = actionValue }
            : new AutopilotRule("user-" + Guid.NewGuid().ToString("N")[..12], name, conditions, Action) { ActionValue = actionValue };
        problem = AutopilotRules.Problem(rule);
        return problem == null ? rule : null;
    }

    /// <summary>Shows what the rule would match now, without saving it.</summary>
    [RelayCommand]
    private async Task PreviewAsync()
    {
        var rule = Build(out var problem);
        if (rule == null || _owner.Autopilot == null)
        {
            PreviewText = problem ?? string.Empty;
            return;
        }

        var matches = await _owner.Autopilot.PreviewRuleAsync(rule);
        var acted = matches.Where(m => m.LeftAloneBecause == null).Select(m => $"{m.Program} ({m.ProcessId})").ToList();
        var left = matches.Count - acted.Count;
        PreviewText = matches.Count == 0
            ? "It matches nothing now."
            : (acted.Count == 0 ? "It matches nothing it may touch now." : "It matches now: " + string.Join(", ", acted.Take(8)) + (acted.Count > 8 ? $" and {acted.Count - 8} more" : string.Empty) + ".")
                + (left > 0 ? $" {left} more left alone (Winhance, Windows or the program in front)." : string.Empty);
    }

    /// <summary>Adds or changes the rule; it watches for a day before it can act.</summary>
    [RelayCommand]
    private async Task SaveAsync()
    {
        var rule = Build(out var problem);
        if (rule == null || _owner.Autopilot == null)
        {
            _owner.AutopilotMessage = problem ?? string.Empty;
            return;
        }

        AutopilotChangeResult result;
        try
        {
            result = await _owner.Autopilot.SaveRuleAsync(rule);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            result = new AutopilotChangeResult(false, ex.Message);
        }

        _owner.AutopilotMessage = result.Message;
        if (result.Ok)
        {
            _owner.AutopilotEditor = null;
        }

        await _owner.RefreshAutopilotAsync();
    }

    [RelayCommand]
    private void Cancel() => _owner.AutopilotEditor = null;
}

/// <summary>One condition in the rule editor: its kind (picked from the list) and its value.</summary>
public partial class AutopilotConditionDraft : ObservableObject
{
    private readonly AutopilotRuleEditor _editor;

    public AutopilotConditionDraft(AutopilotRuleEditor editor, AutopilotCondition condition)
    {
        _editor = editor;
        _kind = condition.Kind;
        _value = AutopilotRules.HasValue(condition.Kind) ? condition.Value.ToString("R", CultureInfo.CurrentCulture) : string.Empty;
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValue), nameof(Unit))]
    private AutopilotConditionKind _kind;

    [ObservableProperty]
    private string _value;

    public bool HasValue => AutopilotRules.HasValue(Kind);

    public string Unit => AutopilotRules.Unit(Kind);

    [RelayCommand]
    private void Remove() => _editor.Remove(this);
}
