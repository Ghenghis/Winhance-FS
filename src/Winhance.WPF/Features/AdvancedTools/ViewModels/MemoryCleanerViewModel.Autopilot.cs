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
/// Autopilot section (plan Z10, G5 to G7): the rules with their switch and state, what each matches now, the
/// watch-only report (seeing it is what lets a rule act), and the action log with Undo.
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

    public bool AllowRestart => Rule.AllowRestart;

    public bool IsActing => State == AutopilotRuleState.Acting;

    public bool CanLetAct => State == AutopilotRuleState.ReadyToAct && (!IsRestart || Rule.AllowRestart);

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

    public string Label => Condition.Kind switch
    {
        AutopilotConditionKind.MemoryOver => "Memory over",
        AutopilotConditionKind.Leaking => "Leaking (steady growth in memory history)",
        AutopilotConditionKind.InBackgroundFor => "In the background for",
        AutopilotConditionKind.OnBattery => "On battery",
        AutopilotConditionKind.CpuOver => "CPU over (5-minute average)",
        AutopilotConditionKind.CpuUnder => "CPU under (5-minute average)",
        AutopilotConditionKind.GameInFront => "While a game or full-screen program is in front",
        _ => Condition.Kind.ToString(),
    };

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
        _ => "Restart",
    };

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
