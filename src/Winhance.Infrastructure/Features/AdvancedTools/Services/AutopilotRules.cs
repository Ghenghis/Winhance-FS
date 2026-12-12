using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>A program as Autopilot sees it in the latest memory history sample.</summary>
/// <param name="Name">Its file name ("chrome.exe").</param>
/// <param name="Id">Process ID.</param>
/// <param name="CreateTime">Start time (FILETIME); with the ID it identifies the process.</param>
/// <param name="PrivateBytes">Private memory now.</param>
/// <param name="CpuAverage">CPU over the last 5 minutes, or null when too few samples cover them.</param>
/// <param name="Leaking">Memory history found a steady growth.</param>
/// <param name="InBackground">How long it has not been in front (as far as Autopilot has seen).</param>
public sealed record AutopilotCandidate(string Name, int Id, long CreateTime, ulong PrivateBytes, double? CpuAverage, bool Leaking, TimeSpan InBackground);

/// <summary>What holds for the whole PC when rules are matched. Z11 adds "a game or full-screen program is in front".</summary>
public sealed record AutopilotContext(bool OnBattery, bool GameInFront = false);

/// <summary>Built-in rules, rule matching, checks of a rule and the words shown for it (plan G5).</summary>
public static class AutopilotRules
{
    private const double MB = 1024 * 1024;

    /// <summary>The longest "in the background for" a rule can ask for, in minutes (a week).</summary>
    public const double MaxBackgroundMinutes = 7 * 24 * 60;

    /// <summary>The highest "memory over" a rule can ask for, in MB (1 TB).</summary>
    public const double MaxMemoryMegabytes = 1024 * 1024;

    /// <summary>The lowest memory cap, in MB: under it almost any program fails at once.</summary>
    public const double MinMemoryCapMegabytes = 50;

    /// <summary>
    /// The rules Winhance comes with. All start switched on in watch-only: they note what they would have done for a
    /// day and do nothing. The restart rule also needs its own opt-in before it can act.
    /// </summary>
    public static IReadOnlyList<AutopilotRule> BuiltIn { get; } = new[]
    {
        new AutopilotRule(
            "trim-idle",
            "Trim idle background programs holding a lot of memory",
            Snapshot(new[]
            {
                new AutopilotCondition(AutopilotConditionKind.MemoryOver, 500),
                new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 30),
                new AutopilotCondition(AutopilotConditionKind.CpuUnder, 1),
            }),
            AutopilotActionKind.Trim) { Enabled = true, BuiltIn = true },
        new AutopilotRule(
            "efficiency-hogs",
            "Efficiency mode for busy background programs",
            Snapshot(new[]
            {
                new AutopilotCondition(AutopilotConditionKind.CpuOver, 15),
                new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 10),
            }),
            AutopilotActionKind.EfficiencyMode) { Enabled = true, BuiltIn = true },
        new AutopilotRule(
            "battery-priority",
            "Lower the priority of busy background programs on battery",
            Snapshot(new[]
            {
                new AutopilotCondition(AutopilotConditionKind.OnBattery),
                new AutopilotCondition(AutopilotConditionKind.CpuOver, 5),
                new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 5),
            }),
            AutopilotActionKind.LowerPriority) { Enabled = true, BuiltIn = true },
        new AutopilotRule(
            "restart-leaking",
            "Restart a leaking background program (only when you allow restarts)",
            Snapshot(new[]
            {
                new AutopilotCondition(AutopilotConditionKind.Leaking),
                new AutopilotCondition(AutopilotConditionKind.MemoryOver, 1024),
                new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 60),
            }),
            AutopilotActionKind.Restart) { Enabled = true, BuiltIn = true },
        new AutopilotRule(
            BalanceRuleId,
            "Lower busy background programs while a game is in front (put back when it leaves)",
            Snapshot(new[]
            {
                new AutopilotCondition(AutopilotConditionKind.GameInFront),
                new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 1),
                new AutopilotCondition(AutopilotConditionKind.CpuOver, 1),
            }),
            AutopilotActionKind.BackgroundBalance) { Enabled = true, BuiltIn = true },
    };

    /// <summary>The built-in foreground and background balancing rule (plan G9).</summary>
    public const string BalanceRuleId = "balance-game";

    /// <summary>
    /// The profiles Winhance comes with (plan G13). Each lists only the rules it switches; Gaming switches on by itself
    /// while a game is in front and Battery while on battery; Work and Quiet are picked by hand.
    /// </summary>
    public static IReadOnlyList<AutopilotProfile> BuiltInProfiles { get; } = new[]
    {
        new AutopilotProfile(
            "gaming",
            "Gaming",
            Switches((BalanceRuleId, true), ("efficiency-hogs", true), ("trim-idle", true), ("restart-leaking", false)),
            AutopilotProfileTrigger.GameInFront) { BuiltIn = true },
        new AutopilotProfile(
            "work",
            "Work",
            Switches((BalanceRuleId, false), ("efficiency-hogs", true), ("trim-idle", true), ("restart-leaking", true)),
            AutopilotProfileTrigger.Manual) { BuiltIn = true },
        new AutopilotProfile(
            "battery",
            "Battery",
            Switches(("battery-priority", true), ("efficiency-hogs", true), ("trim-idle", true)),
            AutopilotProfileTrigger.OnBattery) { BuiltIn = true },
        new AutopilotProfile(
            "quiet",
            "Quiet",
            Switches(("efficiency-hogs", true), ("battery-priority", true), ("trim-idle", false), ("restart-leaking", false), (BalanceRuleId, false)),
            AutopilotProfileTrigger.Manual) { BuiltIn = true },
    };

    /// <summary>A read-only rule-switch list for a profile.</summary>
    public static IReadOnlyDictionary<string, bool> Switches(params (string Rule, bool On)[] switches) =>
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, bool>(switches.ToDictionary(s => s.Rule, s => s.On));

    /// <summary>A copy of the conditions no caller can change afterwards (a rule's conditions are what was approved).</summary>
    public static IReadOnlyList<AutopilotCondition> Snapshot(IEnumerable<AutopilotCondition> conditions) =>
        Array.AsReadOnly(conditions.ToArray());

    /// <summary>A rule with a snapshot of its conditions.</summary>
    public static AutopilotRule Snapshot(AutopilotRule rule) => rule with { Conditions = Snapshot(rule.Conditions) };

    /// <summary>Whether a rule matches a program: it has conditions and every one holds.</summary>
    public static bool Matches(AutopilotRule rule, AutopilotCandidate candidate, AutopilotContext context) =>
        rule.Conditions.Count > 0 && rule.Conditions.All(c => Holds(c, candidate, context));

    /// <summary>Whether one condition holds. An unknown value (too few samples) never holds.</summary>
    public static bool Holds(AutopilotCondition condition, AutopilotCandidate candidate, AutopilotContext context) => condition.Kind switch
    {
        AutopilotConditionKind.MemoryOver => candidate.PrivateBytes > condition.Value * MB,
        AutopilotConditionKind.Leaking => candidate.Leaking,
        AutopilotConditionKind.InBackgroundFor => candidate.InBackground >= TimeSpan.FromMinutes(condition.Value),
        AutopilotConditionKind.OnBattery => context.OnBattery,
        AutopilotConditionKind.CpuOver => candidate.CpuAverage is { } cpu && cpu > condition.Value,
        AutopilotConditionKind.CpuUnder => candidate.CpuAverage is { } cpu && cpu < condition.Value,
        AutopilotConditionKind.GameInFront => context.GameInFront,
        _ => false,
    };

    /// <summary>Why a rule cannot be saved as it is, or null when it can.</summary>
    public static string? Problem(AutopilotRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Id) || string.IsNullOrWhiteSpace(rule.Name))
        {
            return "A rule needs a name.";
        }

        if (rule.Conditions.Count == 0)
        {
            return "A rule needs at least one condition.";
        }

        if (!rule.Conditions.Any(c => c.Kind is AutopilotConditionKind.InBackgroundFor))
        {
            return "A rule needs \"in the background for\": Autopilot never acts on the program you are using.";
        }

        if (!Enum.IsDefined(rule.Action))
        {
            return "Autopilot does not know that action.";
        }

        foreach (var c in rule.Conditions)
        {
            if (c == null || !Enum.IsDefined(c.Kind))
            {
                return "Autopilot does not know one of its conditions.";
            }

            if (!double.IsFinite(c.Value) || c.Value < 0 || (HasValue(c.Kind) && c.Value <= 0 && c.Kind != AutopilotConditionKind.InBackgroundFor))
            {
                return $"\"{Describe(c)}\" needs a value above zero.";
            }

            if (c.Kind is AutopilotConditionKind.CpuOver or AutopilotConditionKind.CpuUnder && c.Value > 100)
            {
                return "CPU is at most 100 %.";
            }

            if (c.Kind == AutopilotConditionKind.InBackgroundFor && c.Value > MaxBackgroundMinutes)
            {
                return $"\"In the background for\" is at most {MaxBackgroundMinutes:0} minutes (a week).";
            }

            if (c.Kind == AutopilotConditionKind.MemoryOver && c.Value > MaxMemoryMegabytes)
            {
                return $"\"Memory over\" is at most {MaxMemoryMegabytes:0} MB.";
            }
        }

        if (rule.Action == AutopilotActionKind.Restart && !rule.Conditions.Any(c => c.Kind == AutopilotConditionKind.Leaking))
        {
            return "Only a leaking program is ever restarted: a restart rule needs the \"leaking\" condition.";
        }

        if (!double.IsFinite(rule.ActionValue) || rule.ActionValue < 0)
        {
            return "The action's value must be a number of zero or more.";
        }

        if (rule.Action == AutopilotActionKind.MemoryCap && (rule.ActionValue < MinMemoryCapMegabytes || rule.ActionValue > MaxMemoryMegabytes))
        {
            return $"A memory cap is between {MinMemoryCapMegabytes:0} MB and {MaxMemoryMegabytes:0} MB.";
        }

        if (rule.Action == AutopilotActionKind.CpuLimit && (rule.ActionValue < 1 || rule.ActionValue > 100))
        {
            return "A CPU limit is between 1 and 100 %.";
        }

        if (rule.Action == AutopilotActionKind.BackgroundBalance && !rule.Conditions.Any(c => c.Kind == AutopilotConditionKind.GameInFront))
        {
            return "Balancing puts priorities back when the game leaves: it needs the \"game in front\" condition.";
        }

        return null;
    }

    /// <summary>Whether the action needs a value (<see cref="AutopilotRule.ActionValue"/>).</summary>
    public static bool HasValue(AutopilotActionKind action) => action is AutopilotActionKind.MemoryCap or AutopilotActionKind.CpuLimit;

    /// <summary>The unit of an action's value ("MB", "% CPU").</summary>
    public static string Unit(AutopilotActionKind action) => action switch
    {
        AutopilotActionKind.MemoryCap => "MB",
        AutopilotActionKind.CpuLimit => "% CPU",
        _ => string.Empty,
    };

    /// <summary>Whether the action ends a program (it needs the "allow ending and restarting" opt-in).</summary>
    public static bool Ends(AutopilotActionKind action) => action is AutopilotActionKind.Restart or AutopilotActionKind.End;

    /// <summary>Whether the condition kind takes a value.</summary>
    public static bool HasValue(AutopilotConditionKind kind) =>
        kind is not (AutopilotConditionKind.Leaking or AutopilotConditionKind.OnBattery or AutopilotConditionKind.GameInFront);

    /// <summary>The unit of a condition's value ("MB", "minutes", "%").</summary>
    public static string Unit(AutopilotConditionKind kind) => kind switch
    {
        AutopilotConditionKind.MemoryOver => "MB",
        AutopilotConditionKind.InBackgroundFor => "minutes",
        AutopilotConditionKind.CpuOver or AutopilotConditionKind.CpuUnder => "% CPU",
        _ => string.Empty,
    };

    public static string Describe(AutopilotCondition c) => c.Kind switch
    {
        AutopilotConditionKind.MemoryOver => $"memory over {c.Value:0.#} MB",
        AutopilotConditionKind.Leaking => "leaking (steady growth in memory history)",
        AutopilotConditionKind.InBackgroundFor => $"in the background for {c.Value:0.#} minutes",
        AutopilotConditionKind.OnBattery => "on battery",
        AutopilotConditionKind.CpuOver => $"CPU over {c.Value:0.#} % (5-minute average)",
        AutopilotConditionKind.CpuUnder => $"CPU under {c.Value:0.#} % (5-minute average)",
        AutopilotConditionKind.GameInFront => "while a game or full-screen program is in front",
        _ => c.Kind.ToString(),
    };

    public static string Describe(AutopilotActionKind action) => Describe(action, 0);

    public static string Describe(AutopilotActionKind action, double value) => action switch
    {
        AutopilotActionKind.Trim => "trim its memory",
        AutopilotActionKind.EfficiencyMode => "turn on Efficiency mode",
        AutopilotActionKind.LowerPriority => "lower its priority to Below normal",
        AutopilotActionKind.Restart => "restart it",
        AutopilotActionKind.End => "end it",
        AutopilotActionKind.MemoryCap => value > 0 ? $"cap its memory at {value:0.#} MB" : "cap its memory",
        AutopilotActionKind.CpuLimit => value > 0 ? $"limit its CPU to {value:0.#} %" : "limit its CPU",
        AutopilotActionKind.BackgroundBalance => "lower its CPU, disk and memory priority until the game leaves",
        _ => action.ToString(),
    };

    /// <summary>"When memory over 500 MB, ...: trim its memory".</summary>
    public static string Describe(AutopilotRule rule) =>
        "When " + string.Join(", ", rule.Conditions.Select(Describe)) + ": " + Describe(rule.Action, rule.ActionValue);

    /// <summary>Whether two versions of a rule match and do the same (a change here starts a new watch-only day).</summary>
    public static bool SameBehaviour(AutopilotRule a, AutopilotRule b) =>
        a.Action == b.Action && a.ActionValue.Equals(b.ActionValue) && a.Conditions.SequenceEqual(b.Conditions);

    /// <summary>The words for a condition kind in a picker ("Memory over").</summary>
    public static string Label(AutopilotConditionKind kind) => kind switch
    {
        AutopilotConditionKind.MemoryOver => "Memory over",
        AutopilotConditionKind.Leaking => "Leaking (steady growth in memory history)",
        AutopilotConditionKind.InBackgroundFor => "In the background for",
        AutopilotConditionKind.OnBattery => "On battery",
        AutopilotConditionKind.CpuOver => "CPU over (5-minute average)",
        AutopilotConditionKind.CpuUnder => "CPU under (5-minute average)",
        AutopilotConditionKind.GameInFront => "While a game or full-screen program is in front",
        _ => kind.ToString(),
    };

    /// <summary>The words for an action in a picker ("Trim memory").</summary>
    public static string Label(AutopilotActionKind action) => action switch
    {
        AutopilotActionKind.Trim => "Trim memory",
        AutopilotActionKind.EfficiencyMode => "Efficiency mode",
        AutopilotActionKind.LowerPriority => "Lower priority",
        AutopilotActionKind.Restart => "Restart (only if you allow it)",
        AutopilotActionKind.End => "End the program (only if you allow it)",
        AutopilotActionKind.MemoryCap => "Memory cap",
        AutopilotActionKind.CpuLimit => "CPU limit",
        AutopilotActionKind.BackgroundBalance => "Lower CPU, disk and memory priority while a game is in front",
        _ => action.ToString(),
    };
}
