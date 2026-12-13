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

    /// <summary>
    /// Ends the program; only with <see cref="AutopilotRule.AllowRestart"/> (the same opt-in: "allow ending and
    /// restarting"). Undo starts it again from the same program file with the same arguments and folder, when known.
    /// </summary>
    End,

    /// <summary>
    /// Caps its memory with a Windows job object at <see cref="AutopilotRule.ActionValue"/> MB: it cannot commit more
    /// (plan G12). Undo lifts the cap while Winhance still holds the job.
    /// </summary>
    MemoryCap,

    /// <summary>Limits its CPU with a Windows job object to <see cref="AutopilotRule.ActionValue"/> percent of the PC (plan G12).</summary>
    CpuLimit,

    /// <summary>
    /// Foreground and background balancing (plan G9): lower CPU, disk and memory priority while a game or heavy program
    /// is in front; put back by itself when it leaves (and by Undo).
    /// </summary>
    BackgroundBalance,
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

    /// <summary>The explicit opt-in a restart or end rule needs before it may act.</summary>
    public bool AllowRestart { get; init; }

    /// <summary>The value of the action: the cap in MB (<see cref="AutopilotActionKind.MemoryCap"/>) or the CPU limit in
    /// percent (<see cref="AutopilotActionKind.CpuLimit"/>); unused by the other actions.</summary>
    public double ActionValue { get; init; }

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

    /// <summary>Disk (I/O) priority before (Windows' value, 0 very low to 3 high), for undo of a balance (G9).</summary>
    public int IoPriorityBefore { get; init; }

    /// <summary>Memory priority before (Windows' value, 1 very low to 5 normal), for undo of a balance (G9).</summary>
    public uint MemoryPriorityBefore { get; init; }

    /// <summary>The program file of an ended program (null: not known), so Undo can start it again.</summary>
    public string? ProgramPath { get; init; }

    /// <summary>Its arguments, without the program file.</summary>
    public string? Arguments { get; init; }

    /// <summary>The folder it ran in.</summary>
    public string? WorkingFolder { get; init; }

    /// <summary>The cap in MB or the CPU limit in percent that was set, for <see cref="AutopilotActionKind.MemoryCap"/> and <see cref="AutopilotActionKind.CpuLimit"/>.</summary>
    public double LimitValue { get; init; }

    /// <summary>When the five-minute check ran (plan G14); null while it has not.</summary>
    public DateTime? CheckedUtc { get; init; }

    /// <summary>Memory in RAM at the check (bytes; for an ended or restarted program, what its new copy uses).</summary>
    public ulong MemoryChecked { get; init; }

    /// <summary>Memory the action gave back by the check (memory before minus memory at the check; negative: it grew).</summary>
    public long ReturnedBytes { get; init; }

    /// <summary>Whether an ended or restarted program runs again at the check (null: not such an action).</summary>
    public bool? CameBack { get; init; }

    /// <summary>What the check found, in words.</summary>
    public string? CheckResult { get; init; }

    public bool WatchOnly => Status == AutopilotActionStatus.WouldHave;

    /// <summary>
    /// Whether Undo applies: a change that took effect (in full or in part) and is not undone yet: priority, Efficiency
    /// mode, a balance, a cap or limit, and an ended program whose program file is known (Undo starts it again).
    /// </summary>
    public bool CanUndo => UndoneUtc == null && Action switch
    {
        AutopilotActionKind.EfficiencyMode or AutopilotActionKind.LowerPriority or AutopilotActionKind.BackgroundBalance
            or AutopilotActionKind.MemoryCap or AutopilotActionKind.CpuLimit =>
            Status is AutopilotActionStatus.Done or AutopilotActionStatus.Interrupted || (Status == AutopilotActionStatus.Failed && PartlyDone),
        AutopilotActionKind.End => Status == AutopilotActionStatus.Done && !string.IsNullOrEmpty(ProgramPath),
        _ => false,
    };

    /// <summary>Why there is no undo, for entries without one.</summary>
    public string? NoUndoReason => Status == AutopilotActionStatus.WouldHave
        ? "Watch only: nothing was done"
        : Action switch
        {
            AutopilotActionKind.Trim => "Nothing to undo: the program reads its memory back as it needs it",
            AutopilotActionKind.Restart => "A restart cannot be undone",
            AutopilotActionKind.End when Status != AutopilotActionStatus.Done => "It was not ended",
            AutopilotActionKind.End when string.IsNullOrEmpty(ProgramPath) => "Its program file is not known, so it cannot be started again from here",
            _ => null,
        };
}

/// <summary>A rule's watch-only report: what it would have done during its watch-only day.</summary>
public sealed record AutopilotWatchReport(string RuleId, DateTime StartedUtc, DateTime EndsUtc, bool Over, IReadOnlyList<AutopilotActionRecord> WouldHave);

/// <summary>A program a rule matches now (the preview), and why it would be left alone (null: it would act).</summary>
public sealed record AutopilotMatch(string RuleId, string Program, int ProcessId, ulong PrivateBytes, string? LeftAloneBecause);

/// <summary>The result of a change the user asked for.</summary>
public sealed record AutopilotChangeResult(bool Ok, string Message);

/// <summary>When a profile switches on by itself (plan G13).</summary>
public enum AutopilotProfileTrigger
{
    /// <summary>Only by hand.</summary>
    Manual,

    /// <summary>While a game or heavy full-screen program is in front.</summary>
    GameInFront,

    /// <summary>While the PC runs on battery.</summary>
    OnBattery,

    /// <summary>While one of <see cref="AutopilotProfile.Programs"/> is in front.</summary>
    ProgramInFront,
}

/// <summary>
/// A named set of rule switches (plan G13): switching to it turns the rules it lists on or off and changes nothing
/// else. A rule a profile turns on that never watched starts its watch-only day: a profile never lets a rule act
/// before its dry run was shown.
/// </summary>
/// <param name="Id">"gaming", "work", "battery", "quiet", or a user's own.</param>
/// <param name="Name">What the picker shows.</param>
/// <param name="Rules">Rule ID to on (true) or off (false); rules not listed are left as they are.</param>
/// <param name="Trigger">When it switches on by itself (only while automatic switching is on).</param>
public sealed record AutopilotProfile(string Id, string Name, IReadOnlyDictionary<string, bool> Rules, AutopilotProfileTrigger Trigger)
{
    /// <summary>Program file names ("game.exe") for <see cref="AutopilotProfileTrigger.ProgramInFront"/>.</summary>
    public IReadOnlyList<string> Programs { get; init; } = Array.Empty<string>();

    public bool BuiltIn { get; init; }
}

/// <summary>
/// A memory cap and CPU limit for one program (plan G12), set by the user for that program by name: applied to every
/// running copy and to each new one, from a Windows job object. Removing it lifts the limits Winhance still holds.
/// </summary>
/// <param name="Program">Its file name ("chrome.exe").</param>
/// <param name="MemoryCapMegabytes">The most private memory each process may commit (null: no cap).</param>
/// <param name="CpuPercent">The most CPU it may use, in percent of the whole PC (null: no limit).</param>
public sealed record AutopilotProgramLimit(string Program, double? MemoryCapMegabytes, double? CpuPercent);

/// <summary>
/// Memory Autopilot (plan Z10, G5 to G7, G9, G12 to G14): rules the user can add, see and undo that trim, set
/// Efficiency mode, lower the priority, cap the memory or limit the CPU of background programs, lower busy background
/// programs while a game is in front (put back when it leaves), and restart or end a program only where a rule
/// explicitly allows it. Profiles switch rules on and off by the program in front and the power state; caps and limits
/// can also be set per program; each action is checked five minutes later. Runs hidden from the memory history
/// samples; never touches Winhance, Windows' own processes or the program in front. Every rule watches for a day
/// first; nothing acts by default.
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

    /// <summary>
    /// Undoes an action: restores priority, Efficiency mode and a balance as they were, lifts a cap or limit, and
    /// starts an ended program again (same program file, arguments and folder).
    /// </summary>
    Task<AutopilotChangeResult> UndoAsync(string actionId, CancellationToken cancellationToken = default);

    /// <summary>Removes a rule the user added (built-in rules can only be switched off). Its log entries and their Undo stay.</summary>
    Task<AutopilotChangeResult> RemoveRuleAsync(string ruleId, CancellationToken cancellationToken = default);

    /// <summary>What a rule not saved yet would match now (the editor's preview); acts on nothing.</summary>
    Task<IReadOnlyList<AutopilotMatch>> PreviewRuleAsync(AutopilotRule rule, CancellationToken cancellationToken = default);

    /// <summary>When a rule last matched a program (left alone or not), or null when it never did since it was added.</summary>
    DateTime? LastMatchedUtc(string ruleId);

    /// <summary>How long after an action its result is checked (plan G14: five minutes).</summary>
    TimeSpan CheckAfter { get; }

    /// <summary>The profiles (plan G13): Gaming, Work, Battery, Quiet and any the user saved.</summary>
    IReadOnlyList<AutopilotProfile> Profiles { get; }

    /// <summary>The profile in effect now (null: none was applied yet).</summary>
    string? ActiveProfileId { get; }

    /// <summary>The profile picked by hand: in effect whenever no automatic one is (null: none).</summary>
    string? ChosenProfileId { get; }

    /// <summary>Whether profiles switch by themselves (by the program in front and the power state). On by default.</summary>
    bool AutoSwitchProfiles { get; }

    /// <summary>Picks a profile by hand (null: none) and applies it unless an automatic one is in effect.</summary>
    Task<AutopilotChangeResult> ChooseProfileAsync(string? profileId, CancellationToken cancellationToken = default);

    /// <summary>Turns automatic profile switching on or off.</summary>
    Task<AutopilotChangeResult> SetAutoSwitchProfilesAsync(bool on, CancellationToken cancellationToken = default);

    /// <summary>Adds or replaces a profile (its rule switches, trigger and programs).</summary>
    Task<AutopilotChangeResult> SaveProfileAsync(AutopilotProfile profile, CancellationToken cancellationToken = default);

    /// <summary>The memory caps and CPU limits set per program (plan G12).</summary>
    IReadOnlyList<AutopilotProgramLimit> ProgramLimits { get; }

    /// <summary>Sets (or replaces) a program's cap and limit; applied on the next look to each running copy.</summary>
    Task<AutopilotChangeResult> SetProgramLimitAsync(AutopilotProgramLimit limit, CancellationToken cancellationToken = default);

    /// <summary>Removes a program's cap and limit and lifts them from its running copies where Windows allows.</summary>
    Task<AutopilotChangeResult> RemoveProgramLimitAsync(string program, CancellationToken cancellationToken = default);
}
