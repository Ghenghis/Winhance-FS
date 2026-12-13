using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// Memory Autopilot completion (plan G5, G7, G9, G12, G13, G14) on a fake history, fake process operations and a fake
/// clock: the rule editor's add, edit and remove with the dry-run gate, ending and its undo, caps and limits (by rule
/// and per program), balancing while a game is in front, profiles, and the check five minutes after each action.
/// <see cref="AutopilotLimitActuatorTests"/> runs the real operations against child processes the test starts.
/// </summary>
[Collection("Autopilot")]
public sealed class AutopilotCompletionTests : IDisposable
{
    private const ulong MB = 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-autopilot-g-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;
    private readonly AutopilotTests.FakeHistory _history = new();
    private readonly AutopilotTests.FakeActuator _actuator = new();
    private DateTime _now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);
    private bool _battery;
    private bool _game;

    public AutopilotCompletionTests()
    {
        _file = Path.Combine(_root, "autopilot.json");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, true);
        }
        catch (IOException)
        {
            // best effort
        }
    }

    private static AutopilotRule UserRule(string id, AutopilotActionKind action, double value = 0, params AutopilotCondition[] extra) =>
        new(id, "Mine " + id, new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 100), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 10) }.Concat(extra).ToList(), action)
        {
            ActionValue = value,
        };

    // ---- G5: rule editor (add, edit, remove) and the dry run ----

    [Fact]
    public async Task Rules_Are_Added_Edited_And_Removed_And_A_Built_In_Rule_Is_Only_Switched_Off()
    {
        var autopilot = New();
        await autopilot.EvaluateOnceAsync();

        var added = await autopilot.SaveRuleAsync(UserRule("mine", AutopilotActionKind.MemoryCap, 300));
        added.Message.Should().Contain("watches for a day");
        var rule = Rule(autopilot, "mine");
        rule.BuiltIn.Should().BeFalse();
        rule.ActionValue.Should().Be(300);
        autopilot.StateOf(rule).Should().Be(AutopilotRuleState.Watching);
        AutopilotRules.Describe(rule).Should().EndWith("cap its memory at 300 MB");

        _now = _now.AddHours(30);
        (await autopilot.SaveRuleAsync(rule with { ActionValue = 400 })).Message.Should().Contain("watches for a day", "a new cap is a new behaviour");
        Rule(autopilot, "mine").WatchStartedUtc.Should().Be(_now);
        Rule(autopilot, "mine").ActionValue.Should().Be(400);

        (await autopilot.SaveRuleAsync(Rule(autopilot, "mine") with { Action = AutopilotActionKind.CpuLimit, ActionValue = 25 })).Ok.Should().BeTrue();
        Rule(autopilot, "mine").Action.Should().Be(AutopilotActionKind.CpuLimit);

        (await autopilot.RemoveRuleAsync("trim-idle")).Message.Should().Contain("switched off, not removed");
        (await autopilot.RemoveRuleAsync("mine")).Ok.Should().BeTrue();
        autopilot.Rules.Should().NotContain(r => r.Id == "mine");
        New().Rules.Should().NotContain(r => r.Id == "mine", "the removal is saved");
        (await autopilot.RemoveRuleAsync("mine")).Ok.Should().BeFalse();
    }

    [Fact]
    public async Task A_New_Rule_Cannot_Act_Before_Its_Dry_Run_Is_Shown()
    {
        var autopilot = New();
        await autopilot.SetAutoSwitchProfilesAsync(false);
        Program("tray.exe", 500, bytes: 300 * MB, cpu: 0);
        (await autopilot.SaveRuleAsync(UserRule("ender", AutopilotActionKind.End))).Ok.Should().BeTrue();

        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().BeEmpty("a new rule only watches");
        autopilot.GetActions(DateTime.MinValue).Should().Contain(a => a.RuleId == "ender" && a.Status == AutopilotActionStatus.WouldHave);
        (await autopilot.SetActingAsync("ender", true)).Message.Should().Contain("still watching");

        _now = _now.AddHours(24);
        Refresh();
        (await autopilot.SetActingAsync("ender", true)).Message.Should().Contain("report", "the day is over but its report was not shown");
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().BeEmpty();

        (await autopilot.MarkReportShownAsync(new[] { "ender" })).Ok.Should().BeTrue();
        (await autopilot.SetActingAsync("ender", true)).Message.Should().Contain("Allow ending programs", "ending needs its own opt-in");
        (await autopilot.SetAllowRestartAsync("ender", true)).Ok.Should().BeTrue();
        (await autopilot.SetActingAsync("ender", true)).Ok.Should().BeTrue();

        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().Equal("end 500");
    }

    [Fact]
    public void The_New_Actions_Are_Checked_Before_They_Are_Saved()
    {
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.MemoryCap, 10)).Should().Contain("between 50 MB");
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.MemoryCap, 500)).Should().BeNull();
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.CpuLimit, 150)).Should().Contain("1 and 100");
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.CpuLimit, 20)).Should().BeNull();
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.BackgroundBalance)).Should().Contain("game in front");
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.BackgroundBalance, 0, new AutopilotCondition(AutopilotConditionKind.GameInFront))).Should().BeNull();
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.End)).Should().BeNull("an end needs no leak, only its opt-in");
        AutopilotRules.Problem(UserRule("a", AutopilotActionKind.Trim) with { ActionValue = double.NaN }).Should().NotBeNull();
        AutopilotRules.BuiltIn.Should().Contain(r => r.Id == AutopilotRules.BalanceRuleId).And.OnlyContain(r => AutopilotRules.Problem(r) == null);
    }

    [Fact]
    public async Task The_Preview_Of_A_Rule_Not_Saved_Shows_What_It_Would_Match_And_Changes_Nothing()
    {
        var autopilot = New();
        Program("big.exe", 500, bytes: 900 * MB, cpu: 0);
        Program("small.exe", 501, bytes: 50 * MB, cpu: 0);
        Program("csrss.exe", 502, bytes: 900 * MB, cpu: 0);
        await autopilot.EvaluateOnceAsync();
        var before = autopilot.GetActions(DateTime.MinValue).Count;

        var matches = await autopilot.PreviewRuleAsync(UserRule("draft", AutopilotActionKind.Trim));

        matches.Select(m => m.Program).Should().BeEquivalentTo("big.exe", "csrss.exe");
        matches.Single(m => m.Program == "csrss.exe").LeftAloneBecause.Should().Contain("Windows needs it");
        autopilot.Rules.Should().NotContain(r => r.Id == "draft");
        autopilot.GetActions(DateTime.MinValue).Should().HaveCount(before, "a preview records nothing");
        autopilot.LastMatchedUtc("draft").Should().BeNull();
        (await autopilot.PreviewRuleAsync(UserRule("bad", AutopilotActionKind.CpuLimit, 500))).Should().BeEmpty();
    }

    // ---- G7: Undo of an end starts the program again ----

    [Fact]
    public async Task Undo_Of_An_End_Starts_The_Program_Again_With_Its_Arguments_And_It_Is_Not_Ended_Again()
    {
        var autopilot = await Acting(UserRule("ender", AutopilotActionKind.End));
        Program("tray.exe", 500, bytes: 300 * MB, cpu: 0);
        await autopilot.EvaluateOnceAsync();
        var ended = autopilot.GetActions(DateTime.MinValue).Single(a => a.Action == AutopilotActionKind.End && a.Status == AutopilotActionStatus.Done);
        ended.CanUndo.Should().BeTrue();
        ended.ProgramPath.Should().Be(@"C:\Programs\p500.exe");

        var undo = await autopilot.UndoAsync(ended.Id);

        undo.Ok.Should().BeTrue(undo.Message);
        _actuator.Calls.Should().Equal("end 500", @"start C:\Programs\p500.exe --tray C:\Programs");
        autopilot.GetActions(DateTime.MinValue).Single(a => a.Id == ended.Id).CanUndo.Should().BeFalse();

        // It is back under a new ID: the user wanted it, so the rule does not end it again.
        _history.Processes.Clear();
        Program("tray.exe", 777, bytes: 300 * MB, cpu: 0, createTime: _now.AddHours(-1).ToFileTimeUtc());
        _now = _now.AddDays(2);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().NotContain("end 777");

        var unknown = new AutopilotActionRecord("x", _now, "r", "r", AutopilotActionKind.End, "a.exe", 1, 1, AutopilotActionStatus.Done);
        unknown.CanUndo.Should().BeFalse();
        unknown.NoUndoReason.Should().Contain("not known");
    }

    // ---- G12: caps and limits ----

    [Fact]
    public async Task A_Memory_Cap_Rule_Caps_The_Program_And_Undo_Lifts_It()
    {
        var autopilot = await Acting(UserRule("capper", AutopilotActionKind.MemoryCap, 200));
        Program("hog.exe", 500, bytes: 150 * MB, cpu: 0);

        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().Equal($"limit 500 MemoryCap {200.0 * MB}");
        var capped = autopilot.GetActions(DateTime.MinValue).Single(a => a.Action == AutopilotActionKind.MemoryCap && !a.WatchOnly);
        capped.After.Should().Be("Capped at 200 MB");
        capped.CanUndo.Should().BeTrue();
        (await autopilot.UndoAsync(capped.Id)).Ok.Should().BeTrue();
        _actuator.Calls.Should().EndWith("unlimit 500 MemoryCap");

        _now = _now.AddHours(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Count(c => c.StartsWith("limit")).Should().Be(1, "a cap the user lifted is not set again on that process");
    }

    [Fact]
    public async Task A_Cap_Windows_Cannot_Lift_Is_Explained_And_Its_Undo_Stays()
    {
        var autopilot = await Acting(UserRule("capper", AutopilotActionKind.CpuLimit, 20));
        Program("hog.exe", 500, bytes: 150 * MB, cpu: 0);
        await autopilot.EvaluateOnceAsync();
        var limited = autopilot.GetActions(DateTime.MinValue).Single(a => a.Action == AutopilotActionKind.CpuLimit && !a.WatchOnly);
        _actuator.UnlimitResult = new AutopilotStepResult(false, "Winhance no longer holds the job this limit is in. The limit ends when the program closes: close it and start it again to lift it now");

        var undo = await autopilot.UndoAsync(limited.Id);

        undo.Ok.Should().BeFalse();
        undo.Message.Should().Contain("close it and start it again");
        autopilot.GetActions(DateTime.MinValue).Single(a => a.Id == limited.Id).CanUndo.Should().BeTrue("it was not lifted; Undo can be tried again");
    }

    [Fact]
    public async Task Per_Program_Limits_Apply_To_Every_Copy_Once_And_Removing_Them_Lifts_Them()
    {
        var autopilot = New();
        await autopilot.SetAutoSwitchProfilesAsync(false);
        foreach (var rule in autopilot.Rules)
        {
            await autopilot.SetEnabledAsync(rule.Id, false);
        }

        Program("tool.exe", 500, bytes: 100 * MB, cpu: 3);
        Program("tool.exe", 501, bytes: 100 * MB, cpu: 3);
        Program("other.exe", 502, bytes: 100 * MB, cpu: 3);
        _actuator.Names[500] = "tool.exe";
        _actuator.Foreground = 500;

        (await autopilot.SetProgramLimitAsync(new AutopilotProgramLimit("csrss", 300, null))).Message.Should().Contain("left alone");
        (await autopilot.SetProgramLimitAsync(new AutopilotProgramLimit("tool", 10, null))).Message.Should().Contain("between 50 MB");
        (await autopilot.SetProgramLimitAsync(new AutopilotProgramLimit("tool", 300, 25))).Ok.Should().BeTrue();
        autopilot.ProgramLimits.Should().ContainSingle().Which.Program.Should().Be("tool.exe");

        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().BeEquivalentTo(
            $"limit 500 MemoryCap {300.0 * MB}", "limit 500 CpuLimit 25", $"limit 501 MemoryCap {300.0 * MB}", "limit 501 CpuLimit 25");
        autopilot.GetActions(DateTime.MinValue).Where(a => a.RuleId == AutopilotService.LimitRuleId("tool.exe")).Should().HaveCount(4)
            .And.OnlyContain(a => a.Status == AutopilotActionStatus.Done && a.Result.Contains("set for this program by you"));

        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().HaveCount(4, "each copy gets its limits once");

        // A new value is set again; the entry it replaces says so.
        (await autopilot.SetProgramLimitAsync(new AutopilotProgramLimit("tool.exe", 300, 50))).Ok.Should().BeTrue();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().Contain("limit 500 CpuLimit 50").And.Contain("limit 501 CpuLimit 50");
        autopilot.GetActions(DateTime.MinValue).Where(a => a.Action == AutopilotActionKind.CpuLimit && a.LimitValue == 25)
            .Should().OnlyContain(a => a.UndoResult == "Replaced by the new value");

        var removed = await autopilot.RemoveProgramLimitAsync("tool.exe");
        removed.Ok.Should().BeTrue();
        _actuator.Calls.Where(c => c.StartsWith("unlimit")).Should().BeEquivalentTo(
            "unlimit 500 MemoryCap", "unlimit 501 MemoryCap", "unlimit 500 CpuLimit", "unlimit 501 CpuLimit");
        autopilot.ProgramLimits.Should().BeEmpty();
    }

    // ---- G9: balancing while a game is in front ----

    [Fact]
    public async Task Background_Programs_Are_Lowered_While_A_Game_Is_In_Front_And_Put_Back_After()
    {
        var autopilot = await Acting(AutopilotRules.BuiltIn.Single(r => r.Id == AutopilotRules.BalanceRuleId));
        Program("game.exe", 400, bytes: 4000 * MB, cpu: 60);
        Program("sync.exe", 501, bytes: 200 * MB, cpu: 8);
        Program("indexer.exe", 502, bytes: 200 * MB, cpu: 5);
        Program("csrss.exe", 503, bytes: 50 * MB, cpu: 5);
        _actuator.Names[400] = "game.exe";
        _actuator.Foreground = 400;

        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().BeEmpty("no game is in front yet");

        _game = true;
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().BeEquivalentTo("balance 501", "balance 502");
        var lowered = autopilot.GetActions(DateTime.MinValue).Where(a => a.Action == AutopilotActionKind.BackgroundBalance && !a.WatchOnly).ToList();
        lowered.Should().HaveCount(2).And.OnlyContain(a => a.Result.Contains("while Test Game is in front") && a.Result.Contains("disk priority Low") && a.CanUndo);
        _actuator.Look(501, 0)!.Priority.Should().Be(AutopilotActuator.BelowNormalPriorityClass);

        // Still in front a minute later: nothing is lowered twice.
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().HaveCount(2);

        // The game leaves: both are put back, each entry says why.
        _game = false;
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Skip(2).Should().BeEquivalentTo("putback 501 32 2 5", "putback 502 32 2 5");
        _actuator.Look(501, 0)!.Priority.Should().Be(0x20u, "Normal priority again");
        autopilot.GetActions(DateTime.MinValue).Where(a => a.Action == AutopilotActionKind.BackgroundBalance && !a.WatchOnly)
            .Should().OnlyContain(a => a.UndoneUtc != null && a.UndoResult!.Contains("the game left the front"));

        // The next game lowers them again.
        _game = true;
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Count(c => c.StartsWith("balance")).Should().Be(4);
    }

    [Fact]
    public async Task Closing_Winhance_Puts_Back_What_Balancing_Lowered()
    {
        var autopilot = await Acting(AutopilotRules.BuiltIn.Single(r => r.Id == AutopilotRules.BalanceRuleId));
        Program("sync.exe", 501, bytes: 200 * MB, cpu: 8);
        _game = true;
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().Equal("balance 501");

        await autopilot.StopAsync(CancellationToken.None);

        _actuator.Calls.Should().Equal("balance 501", "putback 501 32 2 5");
        New().GetActions(DateTime.MinValue).Single(a => a.Action == AutopilotActionKind.BackgroundBalance && !a.WatchOnly).UndoResult.Should().Contain("Winhance closed");
    }

    // ---- G13: profiles ----

    [Fact]
    public async Task Switching_A_Profile_Changes_Only_What_It_Lists_And_Leaving_It_Puts_That_Back()
    {
        var autopilot = New();
        await autopilot.EvaluateOnceAsync();
        await autopilot.SaveRuleAsync(UserRule("mine", AutopilotActionKind.Trim));
        await autopilot.SetEnabledAsync("battery-priority", false);
        var before = autopilot.Rules.ToDictionary(r => r.Id, r => r);

        var profile = new AutopilotProfile("test", "Test", AutopilotRules.Switches(("trim-idle", false), ("battery-priority", true)), AutopilotProfileTrigger.Manual);
        (await autopilot.SaveProfileAsync(profile)).Ok.Should().BeTrue();
        (await autopilot.ChooseProfileAsync("test")).Message.Should().Contain("Test is in effect");

        autopilot.ActiveProfileId.Should().Be("test");
        Rule(autopilot, "trim-idle").Enabled.Should().BeFalse();
        Rule(autopilot, "battery-priority").Enabled.Should().BeTrue();
        foreach (var rule in autopilot.Rules.Where(r => r.Id is not ("trim-idle" or "battery-priority")))
        {
            rule.Should().Be(before[rule.Id], $"{rule.Id} is not listed by the profile");
        }

        (await autopilot.ChooseProfileAsync(null)).Ok.Should().BeTrue();
        autopilot.ActiveProfileId.Should().BeNull();
        autopilot.Rules.Should().BeEquivalentTo(before.Values, "leaving the profile puts back what it changed");
        (await autopilot.ChooseProfileAsync("nope")).Ok.Should().BeFalse();
    }

    [Fact]
    public async Task Profiles_Switch_By_Themselves_And_A_Rule_They_Turn_On_Still_Needs_Its_Dry_Run()
    {
        var autopilot = await Acting(UserRule("mine", AutopilotActionKind.Trim));
        Rule(autopilot, "restart-leaking").Enabled.Should().BeFalse("the setup switched the other rules off");
        autopilot.AutoSwitchProfiles.Should().BeTrue("profiles switch by themselves by default");

        // A game in front: Gaming switches on by itself, quietly; it lists the balance rule and restart-leaking off.
        _game = true;
        await autopilot.EvaluateOnceAsync();
        autopilot.ActiveProfileId.Should().Be("gaming");
        var balance = Rule(autopilot, AutopilotRules.BalanceRuleId);
        balance.Enabled.Should().BeTrue();
        autopilot.StateOf(balance).Should().NotBe(AutopilotRuleState.Acting, "a profile never lets a rule skip its dry run");
        Rule(autopilot, "mine").Should().Match<AutopilotRule>(r => r.Enabled && r.Acting, "Gaming does not list it");

        // The game leaves: no profile was picked by hand, so the switches go back as they were.
        _game = false;
        _now = _now.AddMinutes(1);
        await autopilot.EvaluateOnceAsync();
        autopilot.ActiveProfileId.Should().BeNull();
        Rule(autopilot, AutopilotRules.BalanceRuleId).Enabled.Should().BeFalse();

        // On battery: Battery. A program named by a profile in front wins over both.
        _battery = true;
        await autopilot.EvaluateOnceAsync();
        autopilot.ActiveProfileId.Should().Be("battery");
        await autopilot.SaveProfileAsync(new AutopilotProfile("editing", "Editing", AutopilotRules.Switches(("mine", false)), AutopilotProfileTrigger.ProgramInFront) { Programs = new[] { "editor.exe" } });
        _actuator.Names[42] = "editor.exe";
        _actuator.Foreground = 42;
        await autopilot.EvaluateOnceAsync();
        autopilot.ActiveProfileId.Should().Be("editing");
        Rule(autopilot, "mine").Enabled.Should().BeFalse();

        // The profile switched "mine" off; switched back on, it may act again as before (its dry run was shown).
        _actuator.Foreground = 0;
        await autopilot.EvaluateOnceAsync();
        autopilot.StateOf(Rule(autopilot, "mine")).Should().Be(AutopilotRuleState.Acting);

        // Picked by hand while on battery: Battery stays in effect until the PC is plugged in.
        (await autopilot.ChooseProfileAsync("quiet")).Message.Should().Contain("Battery is in effect");
        _battery = false;
        await autopilot.EvaluateOnceAsync();
        autopilot.ActiveProfileId.Should().Be("quiet");
        (await autopilot.SetAutoSwitchProfilesAsync(false)).Ok.Should().BeTrue();
        _game = true;
        await autopilot.EvaluateOnceAsync();
        autopilot.ActiveProfileId.Should().Be("quiet", "automatic switching is off");
    }

    // ---- G14: the check five minutes later ----

    [Fact]
    public async Task Each_Action_Is_Checked_Five_Minutes_Later()
    {
        var autopilot = await Acting(AutopilotRules.BuiltIn.Single(r => r.Id == "trim-idle"));
        Program("sleeper.exe", 500, bytes: 800 * MB, cpu: 0);
        _actuator.Looks[500] = new AutopilotProcessLook(0x20, false, 600 * MB);
        await autopilot.EvaluateOnceAsync();
        var trim = autopilot.GetActions(DateTime.MinValue).Single(a => a.Action == AutopilotActionKind.Trim && a.Status == AutopilotActionStatus.Done);
        trim.CheckedUtc.Should().BeNull();

        _now = _now.AddMinutes(4);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        autopilot.GetActions(DateTime.MinValue).Single(a => a.Id == trim.Id).CheckedUtc.Should().BeNull("not five minutes yet");

        _actuator.Looks[500] = new AutopilotProcessLook(0x20, false, 30 * MB);
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        var checkedTrim = autopilot.GetActions(DateTime.MinValue).Single(a => a.Id == trim.Id);
        checkedTrim.CheckedUtc.Should().Be(_now);
        checkedTrim.MemoryChecked.Should().Be(30 * MB);
        checkedTrim.ReturnedBytes.Should().Be((long)(70 * MB), "100 MB before (the trim's own reading), 30 MB five minutes later");
        checkedTrim.CheckResult.Should().Contain("70 MB returned");
        autopilot.LastMatchedUtc("trim-idle").Should().NotBeNull();
    }

    [Fact]
    public async Task The_Check_Says_Whether_An_Ended_Program_Came_Back()
    {
        var autopilot = await Acting(UserRule("ender", AutopilotActionKind.End));
        Program("tray.exe", 500, bytes: 300 * MB, cpu: 0);
        Program("helper.exe", 600, bytes: 300 * MB, cpu: 0);
        await autopilot.EvaluateOnceAsync();
        _actuator.Copies["helper.exe"] = new List<AutopilotRunning> { new(601, 99, 40 * MB, 40 * MB) };

        _history.Processes.Clear();
        _now = _now.AddMinutes(5);
        Program("idle.exe", 700, bytes: 1 * MB, cpu: 0);
        await autopilot.EvaluateOnceAsync();

        var log = autopilot.GetActions(DateTime.MinValue).Where(a => a.Action == AutopilotActionKind.End && a.Status == AutopilotActionStatus.Done).ToList();
        var tray = log.Single(a => a.Program == "tray.exe");
        tray.CameBack.Should().BeFalse();
        tray.ReturnedBytes.Should().Be((long)(100 * MB));
        tray.CheckResult.Should().Contain("has not come back");
        var helper = log.Single(a => a.Program == "helper.exe");
        helper.CameBack.Should().BeTrue();
        helper.MemoryChecked.Should().Be(40 * MB);
        helper.CheckResult.Should().Contain("started again");
    }

    [Fact]
    public async Task An_Action_Whose_Five_Minutes_Passed_While_Winhance_Was_Closed_Is_Not_Judged()
    {
        var autopilot = await Acting(AutopilotRules.BuiltIn.Single(r => r.Id == "trim-idle"));
        Program("sleeper.exe", 500, bytes: 800 * MB, cpu: 0);
        await autopilot.EvaluateOnceAsync();

        _now = _now.AddHours(3);
        Refresh();
        var reopened = New();
        await reopened.EvaluateOnceAsync();

        var trim = reopened.GetActions(DateTime.MinValue).Last(a => a.Action == AutopilotActionKind.Trim && a.Status == AutopilotActionStatus.Done);
        trim.CheckedUtc.Should().NotBeNull();
        trim.CheckResult.Should().Contain("Not checked");
        trim.ReturnedBytes.Should().Be(0);
    }

    [Fact]
    public async Task The_Weekly_Report_Adds_Memory_Returned_And_Rules_That_Never_Matched()
    {
        var now = new DateTime(2026, 12, 12, 12, 0, 0, DateTimeKind.Utc);
        AutopilotActionRecord Act(string id, AutopilotActionKind kind, long returned, bool? cameBack = null) =>
            new(id, now.AddDays(-1), "r", "rule", kind, "app.exe", 1, 1, AutopilotActionStatus.Done)
            {
                CheckedUtc = now.AddDays(-1).AddMinutes(5),
                MemoryChecked = 10 * MB,
                ReturnedBytes = returned,
                CameBack = cameBack,
            };
        var autopilot = new Mock<IAutopilotService>();
        autopilot.Setup(a => a.GetActions(It.IsAny<DateTime>())).Returns(new[]
        {
            Act("1", AutopilotActionKind.Trim, (long)(300 * MB)),
            Act("2", AutopilotActionKind.End, (long)(200 * MB), cameBack: true),
            Act("3", AutopilotActionKind.Trim, -(long)(50 * MB)),
            Act("4", AutopilotActionKind.LowerPriority, (long)(900 * MB)),
        });
        var quiet = new AutopilotRule("q", "Quiet rule", new[] { new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 1) }, AutopilotActionKind.Trim) { Enabled = true };
        var busy = quiet with { Id = "b", Name = "Busy rule" };
        var off = quiet with { Id = "o", Name = "Off rule", Enabled = false };
        autopilot.SetupGet(a => a.Rules).Returns(new[] { quiet, busy, off });
        autopilot.Setup(a => a.LastMatchedUtc("q")).Returns(now.AddDays(-20));
        autopilot.Setup(a => a.LastMatchedUtc("b")).Returns(now.AddDays(-1));

        var lines = (await new AutopilotReportSource(autopilot.Object).GetLinesAsync(now.AddDays(-7), now)).Select(l => l.Text).ToList();

        lines.Should().Contain(l => l.StartsWith("Memory returned, checked five minutes after each action: 500 MB (3 actions)"));
        lines.Should().Contain("1 program ended or restarted ran again five minutes later");
        lines.Should().Contain("1 rule never matched: Quiet rule");
    }

    // ---- Helpers ----

    private AutopilotService New(IAutopilotActuator? actuator = null) => new(
        _history,
        _file,
        timings: new AutopilotTimings(TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), TimeSpan.FromHours(24), TimeSpan.FromMinutes(10)),
        clock: () => _now,
        onBattery: () => _battery,
        gameInFront: () => _game,
        gameName: () => _game ? "Test Game" : null)
    {
        Actuator = actuator ?? _actuator,
        WatchingSinceUtc = _now.AddHours(-2),
    };

    /// <summary>A service where only <paramref name="rule"/> is on, through its watch-only day and report, and acting.</summary>
    private async Task<AutopilotService> Acting(AutopilotRule rule)
    {
        var setup = New();
        await setup.EvaluateOnceAsync();
        if (!rule.BuiltIn)
        {
            (await setup.SaveRuleAsync(rule)).Ok.Should().BeTrue();
        }

        foreach (var r in setup.Rules.Where(r => r.Id != rule.Id))
        {
            await setup.SetEnabledAsync(r.Id, false);
        }

        _now = _now.AddHours(24);
        (await setup.MarkReportShownAsync(new[] { rule.Id })).Ok.Should().BeTrue();
        if (AutopilotRules.Ends(rule.Action))
        {
            (await setup.SetAllowRestartAsync(rule.Id, true)).Ok.Should().BeTrue();
        }

        (await setup.SetActingAsync(rule.Id, true)).Ok.Should().BeTrue();
        var autopilot = New();
        autopilot.StateOf(Rule(autopilot, rule.Id)).Should().Be(AutopilotRuleState.Acting);
        return autopilot;
    }

    private static AutopilotRule Rule(AutopilotService autopilot, string id) => autopilot.Rules.Single(r => r.Id == id);

    private void Program(string name, int pid, ulong bytes, double cpu, long createTime = 0)
    {
        _history.Processes.Add((new HistoryProcess(name, pid, createTime == 0 ? _now.AddHours(-3).ToFileTimeUtc() : createTime), cpu, bytes));
        Refresh();
    }

    private void Refresh() => _history.Now = _now;
}
