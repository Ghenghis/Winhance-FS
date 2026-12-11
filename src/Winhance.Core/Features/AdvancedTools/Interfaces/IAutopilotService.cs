using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>
/// What a rule looks at (plan G5). A rule matches a program when all its conditions hold. New kinds (Z11 adds "while a
/// game or full-screen program is in front") are added here and answered in one place, the rule matcher.
/// </summary>
public enum AutopilotConditionKind
{
    /// <summary>Private memory over <see cref="AutopilotCondition.Value"/> megabytes.</summary>
    MemoryOver,

    /// <summary>Memory history found a steady growth (a leak, plan G4). No value.</summary>
    Leaking,

    /// <summary>Not in front for at least <see cref="AutopilotCondition.Value"/> minutes.</summary>
    InBackgroundFor,

    /// <summary>The PC runs on battery. No value.</summary>
    OnBattery,

    /// <summary>CPU over <see cref="AutopilotCondition.Value"/> percent on average over the last 5 minutes.</summary>
    CpuOver,

    /// <summary>CPU under <see cref="AutopilotCondition.Value"/> percent on average over the last 5 minutes (idle).</summary>
    CpuUnder,

    /// <summary>A game or another heavy full-screen program is in front (Foreground boost, plan Z11, G9). No value.</summary>
    GameInFront,
}

/// <summary>One condition of a rule; <see cref="Value"/> is in the unit its kind names (unused by some kinds).</summary>
public sealed record AutopilotCondition(AutopilotConditionKind Kind, double Value = 0);

/// <summary>What a rule does to a program it matches.</summary>
public enum AutopilotActionKind
{
    /// <summary>Moves its memory out of RAM (it reads pages back as it needs them). Nothing to undo.</summary>
    Trim,

    /// <summary>Efficiency mode, as in Task Manager: power throttling and the lowest priority. Undo restores both.</summary>
    EfficiencyMode,

    /// <summary>Priority Below normal. Undo restores the priority it had.</summary>
    LowerPriority,

    /// <summary>Ends a leaking program and starts it again; only with <see cref="AutopilotRule.AllowRestart"/>. Cannot be undone.</summary>
    Restart,
}

/// <summary>Where a rule is on its way from watching to acting (plan G6).</summary>
public enum AutopilotRuleState
{
    /// <summary>Switched off: it neither watches nor acts.</summary>
    Off,

    /// <summary>The watch-only day: it notes what it would have done and does nothing.</summary>
    Watching,

    /// <summary>The watch-only day is over; it keeps watching until its report has been shown.</summary>
    ReportWaiting,

    /// <summary>The report was shown: it keeps watching until the user lets it act.</summary>
    ReadyToAct,

    /// <summary>It acts.</summary>
    Acting,
}

/// <summary>
/// An Autopilot rule. A new or changed rule watches first (<see cref="WatchStartedUtc"/>); it can act only once its
/// watch-only day is over and the report was shown after that (<see cref="ReportShownUtc"/>), and the user switched it
/// to act (<see cref="Acting"/>).
/// </summary>
public sealed record AutopilotRule(string Id, string Name, IReadOnlyList<AutopilotCondition> Conditions, AutopilotActionKind Action)
{
    public bool Enabled { get; init; }

    public bool Acting { get; init; }

    /// <summary>The explicit opt-in a restart rule needs before it may act.</summary>
    public bool AllowRestart { get; init; }

    public bool BuiltIn { get; init; }

    /// <summary>When its watch-only day started (null: it never watched).</summary>
    public DateTime? WatchStartedUtc { get; init; }

    /// <summary>When its watch-only report was shown after the day was over (null: not yet).</summary>
    public DateTime? ReportShownUtc { get; init; }
}

/// <summary>Where an entry in the action log stands.</summary>
public enum AutopilotActionStatus
{
    /// <summary>Watch-only: what the rule would have done. Nothing was done.</summary>
    WouldHave,

    /// <summary>Recorded before acting; the result is not known yet.</summary>
    Pending,

    Done,

    Failed,

    /// <summary>Winhance stopped between recording the action and saving its result.</summary>
    Interrupted,
}

/// <summary>
/// One entry of the action log (plan G7): time, program, values before and after, result, and undo. The weekly report
/// (Z14) reads these through <see cref="IAutopilotService.GetActions"/>.
/// </summary>
public sealed record AutopilotActionRecord(
    string Id,
    DateTime TimeUtc,
    string RuleId,
    string RuleName,
    AutopilotActionKind Action,
    string Program,
    int ProcessId,
    long CreateTime,
    AutopilotActionStatus Status)
{
    /// <summary>The value before, in words ("Normal priority", "612 MB in RAM").</summary>
    public string Before { get; init; } = string.Empty;

    /// <summary>The value after, in words (empty for watch-only and failed entries).</summary>
    public string After { get; init; } = string.Empty;

    /// <summary>What happened, or why it was not done.</summary>
    public string Result { get; init; } = string.Empty;

    /// <summary>Priority class before (Windows' value), for undo.</summary>
    public uint PriorityBefore { get; init; }

    /// <summary>Efficiency mode before, for undo.</summary>
    public bool EfficiencyBefore { get; init; }

    /// <summary>Memory in RAM (working set) before and after, in bytes.</summary>
    public ulong MemoryBefore { get; init; }

    public ulong MemoryAfter { get; init; }

    /// <summary>When the undo was asked for (saved before it runs, so the rule never applies it to that program again).</summary>
    public DateTime? UndoRequestedUtc { get; init; }

    /// <summary>The action failed half way and left a change behind (Efficiency mode on) that Undo takes back.</summary>
    public bool PartlyDone { get; init; }

    public DateTime? UndoneUtc { get; init; }

    public string? UndoResult { get; init; }

    public bool WatchOnly => Status == AutopilotActionStatus.WouldHave;

    /// <summary>Whether Undo applies: a priority or Efficiency mode change that took effect (in full or in part) and is not undone yet.</summary>
    public bool CanUndo => Action is AutopilotActionKind.EfficiencyMode or AutopilotActionKind.LowerPriority
        && (Status is AutopilotActionStatus.Done or AutopilotActionStatus.Interrupted || (Status == AutopilotActionStatus.Failed && PartlyDone))
        && UndoneUtc == null;

    /// <summary>Why there is no undo, for entries without one.</summary>
    public string? NoUndoReason => Status == AutopilotActionStatus.WouldHave
        ? "Watch only: nothing was done"
        : Action switch
        {
            AutopilotActionKind.Trim => "Nothing to undo: the program reads its memory back as it needs it",
            AutopilotActionKind.Restart => "A restart cannot be undone",
            _ => null,
        };
}

/// <summary>A rule's watch-only report: what it would have done during its watch-only day.</summary>
public sealed record AutopilotWatchReport(string RuleId, DateTime StartedUtc, DateTime EndsUtc, bool Over, IReadOnlyList<AutopilotActionRecord> WouldHave);

/// <summary>A program a rule matches now (the preview), and why it would be left alone (null: it would act).</summary>
public sealed record AutopilotMatch(string RuleId, string Program, int ProcessId, ulong PrivateBytes, string? LeftAloneBecause);

/// <summary>The result of a change the user asked for.</summary>
public sealed record AutopilotChangeResult(bool Ok, string Message);

/// <summary>
/// Memory Autopilot (plan Z10, G5 to G7): rules the user can see and undo that trim, set Efficiency mode or lower the
/// priority of background programs, and restart a leaking program only where a rule explicitly allows it. Runs hidden
/// from the memory history samples; never touches Winhance, Windows' own processes or the program in front. Every rule
/// watches for a day first; nothing acts by default.
/// </summary>
public interface IAutopilotService
{
    /// <summary>Raised when rules, their states or the log change. May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>How long the watch-only period of a new or changed rule lasts (a day).</summary>
    TimeSpan WatchPeriod { get; }

    /// <summary>A line on what Autopilot is doing ("Watching 4 rules", "Waiting for memory history").</summary>
    string Status { get; }

    IReadOnlyList<AutopilotRule> Rules { get; }

    AutopilotRuleState StateOf(AutopilotRule rule);

    /// <summary>Turns a rule on (it watches first) or off.</summary>
    Task<AutopilotChangeResult> SetEnabledAsync(string ruleId, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Lets a rule act (refused before its watch-only day is over and its report was shown), or back to watch only.</summary>
    Task<AutopilotChangeResult> SetActingAsync(string ruleId, bool acting, CancellationToken cancellationToken = default);

    /// <summary>The explicit opt-in a restart rule needs before it may act.</summary>
    Task<AutopilotChangeResult> SetAllowRestartAsync(string ruleId, bool allow, CancellationToken cancellationToken = default);

    /// <summary>Adds a rule or changes one; a change to what it matches or does starts a new watch-only day.</summary>
    Task<AutopilotChangeResult> SaveRuleAsync(AutopilotRule rule, CancellationToken cancellationToken = default);

    /// <summary>The watch-only report of a rule (its current or last watch-only day).</summary>
    AutopilotWatchReport? GetWatchReport(string ruleId);

    /// <summary>Notes that the report of these rules was shown; counts only for rules whose watch-only day is over.</summary>
    Task<AutopilotChangeResult> MarkReportShownAsync(IEnumerable<string> ruleIds, CancellationToken cancellationToken = default);

    /// <summary>Every entry of the action log (done and would-have) since a time, newest first.</summary>
    IReadOnlyList<AutopilotActionRecord> GetActions(DateTime sinceUtc);

    /// <summary>What each switched-on rule matches now, from the latest memory history sample.</summary>
    Task<IReadOnlyList<AutopilotMatch>> PreviewAsync(CancellationToken cancellationToken = default);

    /// <summary>Restores priority and Efficiency mode as they were before the action.</summary>
    Task<AutopilotChangeResult> UndoAsync(string actionId, CancellationToken cancellationToken = default);
}
