using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.AdvancedTools.Interfaces;

/// <summary>Where Windows keeps a startup item.</summary>
public enum StartupSource
{
    /// <summary>A value under a <c>Run</c> key (HKCU, HKLM or HKLM WOW6432Node).</summary>
    RunKey,

    /// <summary>A value under a <c>RunOnce</c> key: runs at the next sign-in only, then Windows removes it.</summary>
    RunOnceKey,

    /// <summary>A file or shortcut in a Startup folder (the user's or the one for all users).</summary>
    StartupFolder,

    /// <summary>A scheduled task with a sign-in or boot trigger.</summary>
    ScheduledTask,
}

/// <summary>A program that starts with Windows, as listed from the registry, the Startup folders and Task Scheduler.</summary>
/// <param name="Key">Stable identity: source, place and name (for example <c>run:hkcu:OneDrive</c>).</param>
/// <param name="Name">The value, file or task name.</param>
/// <param name="Command">What runs, environment variables expanded (shortcuts: target and arguments).</param>
/// <param name="ProgramPath">The program file the command starts, when one can be told; null otherwise.</param>
/// <param name="Location">Where it is kept, for people (<c>HKCU\...\Run</c>, a folder, <c>Task Scheduler \Foo</c>).</param>
/// <param name="AllUsers">Kept for every user (HKLM, the common Startup folder, a machine task).</param>
/// <param name="Enabled">Turned on: <c>Explorer\StartupApproved</c> for Run items and Startup folders, the task's own
/// switch for tasks.</param>
/// <param name="CanToggle">Can be turned off and on here the way Task Manager does it (Run keys and Startup folders;
/// RunOnce values and tasks are listed only).</param>
/// <param name="Publisher">Who makes the program, from the knowledge base or the program file; null when unknown.</param>
/// <param name="Description">What the program is, when known.</param>
public sealed record StartupItem(
    string Key,
    string Name,
    string Command,
    string? ProgramPath,
    StartupSource Source,
    string Location,
    bool AllUsers,
    bool Enabled,
    bool CanToggle,
    string? Publisher,
    string? Description);

/// <summary>How a startup item's boot cost came out.</summary>
public enum StartupCostState
{
    /// <summary>Its program was found running, started by this sign-in: the figures are measured.</summary>
    Measured,

    /// <summary>Its program was not running when measured: it finished already, failed, or never started.</summary>
    NotRunning,

    /// <summary>No single program can be told for it (it runs through rundll32, cmd, PowerShell, a script, a COM
    /// handler): its cost cannot be told apart from other work.</summary>
    NoProgram,

    /// <summary>Its program runs, but Windows would not let it be read.</summary>
    NoAccess,

    /// <summary>Turned off: it did not start.</summary>
    Disabled,
}

/// <summary>What one startup item cost on one boot.</summary>
/// <param name="StartedAfterSignIn">How long after sign-in its program started (negative: before, for boot tasks).</param>
/// <param name="CpuTime">CPU time its program used from its start until measured; null when measured more than half an
/// hour after sign-in (that would not be a boot cost any more).</param>
/// <param name="PeakMemory">The most memory (working set) its program held since it started, in bytes.</param>
/// <param name="MeasuredOver">From its program's start until the measurement.</param>
/// <param name="Processes">How many processes of its program were counted.</param>
public sealed record StartupCost(
    StartupCostState State,
    TimeSpan? StartedAfterSignIn,
    TimeSpan? CpuTime,
    long? PeakMemory,
    TimeSpan MeasuredOver,
    int Processes)
{
    public static StartupCost Of(StartupCostState state) => new(state, null, null, null, TimeSpan.Zero, 0);
}

/// <summary>One boot (one sign-in) and what each startup item cost on it.</summary>
/// <param name="SignInUtc">When the user signed in; identifies the boot.</param>
/// <param name="MeasuredUtc">When the programs were read.</param>
/// <param name="BootDuration">Windows' own boot time for this boot (Diagnostics-Performance event 100), when Windows
/// logged it.</param>
/// <param name="Costs">Cost per item key.</param>
public sealed record StartupBoot(
    DateTime SignInUtc,
    DateTime MeasuredUtc,
    TimeSpan? BootDuration,
    IReadOnlyDictionary<string, StartupCost> Costs)
{
    /// <summary>Plan G11: per item key, whether its program was used after it started on this boot (null before the
    /// first look, and in boots kept before this was watched).</summary>
    public IReadOnlyDictionary<string, StartupUse>? Use { get; init; }
}

/// <summary>Whether a startup item's program was used after it started.</summary>
public enum StartupUseVerdict
{
    /// <summary>Watched too briefly to tell, and nothing seen yet.</summary>
    NotKnownYet,

    /// <summary>One of its windows was in front: the user worked with it.</summary>
    Used,

    /// <summary>Never in front, but it showed a window or kept working (CPU) after its first minutes.</summary>
    BackgroundOnly,

    /// <summary>Watched for <see cref="StartupUse.NotUsedAfter"/> or more: never in front, no window, almost no CPU.</summary>
    NotUsed,
}

/// <summary>
/// What a startup item's program did after its first minutes on one boot (plan G11): how long it was watched, how long
/// one of its windows was in front, whether it showed a window at all, and the CPU time it used after its start was
/// measured. "Costs 4 s at boot, never used" is told from this.
/// </summary>
/// <param name="Watched">How long its program was watched in this session (looks while Winhance runs).</param>
/// <param name="ForegroundTime">How long one of its windows was in front, as sampled.</param>
/// <param name="HadWindow">It showed an app window at some point.</param>
/// <param name="CpuAfterStart">CPU time it used after the boot measurement (its start-up work is not counted).</param>
public sealed record StartupUse(TimeSpan Watched, TimeSpan ForegroundTime, bool HadWindow, TimeSpan CpuAfterStart)
{
    /// <summary>Watched this long with nothing seen: not used.</summary>
    public static readonly TimeSpan NotUsedAfter = TimeSpan.FromHours(1);

    /// <summary>CPU time after the start that counts as working in the background.</summary>
    public static readonly TimeSpan WorkingCpu = TimeSpan.FromSeconds(10);

    /// <summary>The CPU time its processes had used at the first look (what later CPU time is counted from).</summary>
    public TimeSpan CpuBaseline { get; init; }

    /// <summary>When it was last looked at.</summary>
    public DateTime LastLookUtc { get; init; }

    public StartupUseVerdict Verdict =>
        ForegroundTime > TimeSpan.Zero
            ? StartupUseVerdict.Used
            : HadWindow || CpuAfterStart >= WorkingCpu
                ? StartupUseVerdict.BackgroundOnly
                : Watched >= NotUsedAfter ? StartupUseVerdict.NotUsed : StartupUseVerdict.NotKnownYet;
}

/// <summary>Whether an item costs more or less than on the boots before.</summary>
public enum StartupTrend
{
    /// <summary>Fewer than two measured boots.</summary>
    Unknown,

    Steady,

    /// <summary>Holds clearly more memory or uses clearly more CPU than its average before (when it starts is shown, not compared).</summary>
    Heavier,

    Lighter,
}

/// <summary>A startup item with what it cost and since when it is there.</summary>
/// <param name="FirstSeenUtc">When the watch first saw it.</param>
/// <param name="IsNew">Appeared in the last 7 days (after the watch's first look).</param>
/// <param name="LastBoot">What it cost on the last measured boot; null before the first.</param>
/// <param name="Boots">Its cost on each kept boot, oldest first.</param>
public sealed record StartupItemReport(
    StartupItem Item,
    DateTime FirstSeenUtc,
    bool IsNew,
    StartupCost? LastBoot,
    IReadOnlyList<StartupCost> Boots,
    StartupTrend Trend)
{
    /// <summary>Plan G11: whether its program was used after it started on the last measured boot; null when not
    /// watched (not measured, or no look yet).</summary>
    public StartupUse? LastUse { get; init; }
}

/// <summary>One turn-off, turn-on or revert, as logged.</summary>
/// <param name="Id">Identifies the change (for a revert).</param>
/// <param name="Before">The <c>StartupApproved</c> value before (null: there was none).</param>
/// <param name="After">The value written (null: the value was removed, as before the first change).</param>
/// <param name="RevertOf">The change this one reverts, if any.</param>
/// <param name="Done">Written and confirmed; false while pending or when it failed.</param>
/// <param name="Result">"done", or what went wrong.</param>
/// <param name="Reverted">A later change reverted this one.</param>
public sealed record StartupChange(
    string Id,
    DateTime TimeUtc,
    string Key,
    string Name,
    bool Enable,
    byte[]? Before,
    byte[]? After,
    string? RevertOf,
    bool Done,
    string Result,
    bool Reverted)
{
    /// <summary>A fingerprint of what the item ran when it was changed (not the command itself); a revert is refused
    /// when the item now runs something else. Null in changes logged before it was kept.</summary>
    public string? Identity { get; init; }
}

/// <summary>What the startup watch knows now.</summary>
/// <param name="Problem">Why something could not be listed or measured (shown, never a dialog); null when all went well.</param>
public sealed record StartupWatchReport(
    IReadOnlyList<StartupItemReport> Items,
    IReadOnlyList<StartupBoot> Boots,
    IReadOnlyList<StartupChange> Changes,
    DateTime? Checked,
    string? Problem)
{
    public static StartupWatchReport Empty { get; } = new(
        Array.Empty<StartupItemReport>(), Array.Empty<StartupBoot>(), Array.Empty<StartupChange>(), null, null);
}

/// <summary>The outcome of turning an item off or on, or of a revert.</summary>
public sealed record StartupChangeResult(bool Succeeded, string Message, StartupChange? Change);

/// <summary>
/// Startup watch (2.2, plan Z12, G11): lists what starts with Windows, measures what each item cost on each boot (when
/// its program started after sign-in, its CPU time and peak memory) and whether it was used after that (in front, a
/// window, CPU after its first minutes), keeps the last 10 boots, and posts one quiet notice
/// the first time a new item appears. Turning an item off or on is the user's action only, done the way Task Manager
/// does it (<c>Explorer\StartupApproved</c>), logged and reverted in one click. Nothing is ever deleted.
/// </summary>
public interface IStartupWatchService
{
    /// <summary>Gets what the last check found (<see cref="StartupWatchReport.Empty"/> before the first).</summary>
    StartupWatchReport Current { get; }

    /// <summary>Raised after each check or change, on a worker thread.</summary>
    event EventHandler? Changed;

    /// <summary>Lists the items again, notices new ones and measures this boot when it is not measured yet.</summary>
    Task<StartupWatchReport> CheckNowAsync(CancellationToken cancellationToken = default);

    /// <summary>Turns an item off or on through <c>StartupApproved</c> (the user's action; never automatic).</summary>
    Task<StartupChangeResult> SetEnabledAsync(string key, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Puts back the value a logged change replaced.</summary>
    Task<StartupChangeResult> RevertAsync(string changeId, CancellationToken cancellationToken = default);
}
