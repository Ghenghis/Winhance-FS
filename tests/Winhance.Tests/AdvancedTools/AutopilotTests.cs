using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// Memory Autopilot (plan Z10, G5 to G7): rule matching, the watch-only day and the gate before a rule can act, the
/// guard lists and the program in front, the action log (saved, interrupted, a failed save) and undo, the env switch.
/// The engine runs on a fake history and fake process operations here; <see cref="AutopilotActuatorTests"/> runs the
/// real operations against a child process the test starts.
/// </summary>
[Collection("Autopilot")]
public sealed class AutopilotTests : IDisposable
{
    private const ulong MB = 1024 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-autopilot-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;
    private readonly FakeHistory _history = new();
    private readonly FakeActuator _actuator = new();
    private readonly RecordingNotices _notices = new();
    private DateTime _now = new(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc);
    private bool _battery;

    public AutopilotTests()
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

    // ---- Rule matching (G5) ----

    [Fact]
    public void A_Rule_Matches_Only_When_Every_Condition_Holds()
    {
        var rule = new AutopilotRule("r", "r", new[]
        {
            new AutopilotCondition(AutopilotConditionKind.MemoryOver, 500),
            new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 30),
            new AutopilotCondition(AutopilotConditionKind.CpuUnder, 1),
        }, AutopilotActionKind.Trim);
        var idle = new AutopilotCandidate("app.exe", 10, 1, 600 * MB, 0.2, false, TimeSpan.FromMinutes(45));
        var context = new AutopilotContext(false);

        AutopilotRules.Matches(rule, idle, context).Should().BeTrue();
        AutopilotRules.Matches(rule, idle with { PrivateBytes = 400 * MB }, context).Should().BeFalse("memory under 500 MB");
        AutopilotRules.Matches(rule, idle with { InBackground = TimeSpan.FromMinutes(10) }, context).Should().BeFalse("in front 10 minutes ago");
        AutopilotRules.Matches(rule, idle with { CpuAverage = 7 }, context).Should().BeFalse("busy");
        AutopilotRules.Matches(rule, idle with { CpuAverage = null }, context).Should().BeFalse("CPU not known is never a match");
        AutopilotRules.Matches(rule with { Conditions = Array.Empty<AutopilotCondition>() }, idle, context).Should().BeFalse("a rule without conditions matches nothing");

        var battery = new AutopilotRule("b", "b", new[] { new AutopilotCondition(AutopilotConditionKind.OnBattery), new AutopilotCondition(AutopilotConditionKind.Leaking) }, AutopilotActionKind.Restart);
        AutopilotRules.Matches(battery, idle with { Leaking = true }, new AutopilotContext(true)).Should().BeTrue();
        AutopilotRules.Matches(battery, idle with { Leaking = true }, new AutopilotContext(false)).Should().BeFalse("plugged in");
        AutopilotRules.Matches(battery, idle, new AutopilotContext(true)).Should().BeFalse("not leaking");
        AutopilotRules.Holds(new AutopilotCondition(AutopilotConditionKind.CpuOver, 15), idle with { CpuAverage = 20 }, context).Should().BeTrue();
    }

    [Fact]
    public void The_Game_In_Front_Condition_Follows_Foreground_Boost()
    {
        var rule = new AutopilotRule("g", "g", new[]
        {
            new AutopilotCondition(AutopilotConditionKind.GameInFront),
            new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 5),
        }, AutopilotActionKind.LowerPriority);
        var hog = new AutopilotCandidate("app.exe", 10, 1, 600 * MB, 30, false, TimeSpan.FromMinutes(45));

        AutopilotRules.Matches(rule, hog, new AutopilotContext(false, GameInFront: true)).Should().BeTrue();
        AutopilotRules.Matches(rule, hog, new AutopilotContext(false)).Should().BeFalse("no game is in front");
        AutopilotRules.HasValue(AutopilotConditionKind.GameInFront).Should().BeFalse();
        AutopilotRules.Describe(rule.Conditions[0]).Should().Contain("game");
    }

    [Fact]
    public void A_Restart_Rule_Needs_The_Leaking_Condition_And_Every_Rule_A_Background_Time()
    {
        var restart = new AutopilotRule("x", "x", new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 100), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 60) }, AutopilotActionKind.Restart);
        AutopilotRules.Problem(restart).Should().Contain("leaking");
        AutopilotRules.Problem(restart with { Conditions = restart.Conditions.Append(new AutopilotCondition(AutopilotConditionKind.Leaking)).ToList() }).Should().BeNull();
        AutopilotRules.Problem(restart with { Action = AutopilotActionKind.Trim, Conditions = new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 100) } })
            .Should().Contain("in the background");
        AutopilotRules.Problem(restart with { Action = AutopilotActionKind.Trim, Conditions = new[] { new AutopilotCondition(AutopilotConditionKind.CpuOver, 150), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 5) } })
            .Should().Contain("100");
        AutopilotRules.BuiltIn.Should().OnlyContain(r => AutopilotRules.Problem(r) == null);
    }

    // ---- Watch-only first (G6) ----

    [Fact]
    public async Task Nothing_Acts_By_Default_Every_Built_In_Rule_Only_Watches()
    {
        var autopilot = New();
        Program("hog.exe", 500, bytes: 1500 * MB, cpu: 30, leaking: true);
        Program("sleeper.exe", 501, bytes: 800 * MB, cpu: 0);
        _battery = true;

        var matches = await autopilot.EvaluateOnceAsync();

        autopilot.Rules.Should().HaveCount(AutopilotRules.BuiltIn.Count).And.OnlyContain(r => r.Enabled && !r.Acting && r.WatchStartedUtc == _now);
        autopilot.Rules.Select(autopilot.StateOf).Should().OnlyContain(s => s == AutopilotRuleState.Watching);
        matches.Should().Contain(m => m.Program == "sleeper.exe" && m.RuleId == "trim-idle");
        matches.Should().Contain(m => m.Program == "hog.exe" && m.RuleId == "efficiency-hogs");
        matches.Should().Contain(m => m.Program == "hog.exe" && m.RuleId == "battery-priority");
        matches.Should().Contain(m => m.Program == "hog.exe" && m.RuleId == "restart-leaking");
        _actuator.Calls.Should().BeEmpty("watch-only rules do nothing");
        var log = autopilot.GetActions(DateTime.MinValue);
        log.Should().HaveCount(4).And.OnlyContain(a => a.Status == AutopilotActionStatus.WouldHave && !a.CanUndo);
        log.Single(a => a.RuleId == "efficiency-hogs").Before.Should().Be("Normal priority, Efficiency mode off");

        // The next look a minute later notes nothing new: each would-have action is noted once.
        _now = _now.AddMinutes(1);
        await autopilot.EvaluateOnceAsync();
        autopilot.GetActions(DateTime.MinValue).Should().HaveCount(4);
    }

    [Fact]
    public async Task A_Rule_Acts_Only_After_Its_Watch_Only_Day_And_Its_Report_Was_Shown()
    {
        var autopilot = New();
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        await autopilot.EvaluateOnceAsync();
        const string rule = "efficiency-hogs";

        (await autopilot.SetActingAsync(rule, true)).Ok.Should().BeFalse("it is still watching");
        (await autopilot.MarkReportShownAsync(new[] { rule })).Message.Should().Be("Nothing to note.", "a report shown during the watch-only day does not count");

        _now = _now.AddHours(24);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        autopilot.StateOf(Rule(autopilot, rule)).Should().Be(AutopilotRuleState.ReportWaiting);
        _notices.Notices.Should().ContainSingle("one quiet notice for every rule whose day ended")
            .Which.Kind.Should().Be(NoticeKind.AutopilotReportReady);
        _notices.Notices[0].Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(10), "a background notice must not be dropped as 'watched on screen'");
        _actuator.Calls.Should().BeEmpty();
        (await autopilot.SetActingAsync(rule, true)).Message.Should().Contain("report");

        var report = autopilot.GetWatchReport(rule)!;
        report.Over.Should().BeTrue();
        report.WouldHave.Should().ContainSingle().Which.Program.Should().Be("hog.exe");
        (await autopilot.MarkReportShownAsync(new[] { rule })).Ok.Should().BeTrue();
        autopilot.StateOf(Rule(autopilot, rule)).Should().Be(AutopilotRuleState.ReadyToAct);
        Rule(autopilot, "trim-idle").ReportShownUtc.Should().BeNull("only the rule whose report was shown");

        (await autopilot.SetActingAsync(rule, true)).Ok.Should().BeTrue();
        autopilot.StateOf(Rule(autopilot, rule)).Should().Be(AutopilotRuleState.Acting);
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().Equal("efficiency 500");
        var done = autopilot.GetActions(DateTime.MinValue).First(a => a.Status != AutopilotActionStatus.WouldHave);
        done.Status.Should().Be(AutopilotActionStatus.Done);
        done.Before.Should().Be("Normal priority, Efficiency mode off");
        done.After.Should().Be("Low priority, Efficiency mode on");
        done.CanUndo.Should().BeTrue();
        _notices.Notices.Should().HaveCount(1, "the day's notice is not repeated");
    }

    [Fact]
    public async Task Changing_What_A_Rule_Does_Starts_A_New_Watch_Only_Day()
    {
        var autopilot = New();
        await autopilot.EvaluateOnceAsync();
        _now = _now.AddHours(25);
        await autopilot.MarkReportShownAsync(new[] { "trim-idle" });
        (await autopilot.SetActingAsync("trim-idle", true)).Ok.Should().BeTrue();

        var renamed = Rule(autopilot, "trim-idle") with { Name = "Trim sleepers" };
        (await autopilot.SaveRuleAsync(renamed)).Ok.Should().BeTrue();
        autopilot.StateOf(Rule(autopilot, "trim-idle")).Should().Be(AutopilotRuleState.Acting, "a new name changes nothing it does");

        var changed = Rule(autopilot, "trim-idle");
        changed = changed with { Conditions = changed.Conditions.Select(c => c.Kind == AutopilotConditionKind.MemoryOver ? c with { Value = 200 } : c).ToList() };
        (await autopilot.SaveRuleAsync(changed)).Message.Should().Contain("watches for a day");
        var after = Rule(autopilot, "trim-idle");
        after.Acting.Should().BeFalse();
        after.WatchStartedUtc.Should().Be(_now);
        after.ReportShownUtc.Should().BeNull();
        autopilot.StateOf(after).Should().Be(AutopilotRuleState.Watching);

        var added = new AutopilotRule("mine", "Mine", new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 50), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 1) }, AutopilotActionKind.LowerPriority)
        {
            Acting = true,
            WatchStartedUtc = _now.AddDays(-5),
            ReportShownUtc = _now.AddDays(-1),
        };
        (await autopilot.SaveRuleAsync(added)).Ok.Should().BeTrue();
        autopilot.StateOf(Rule(autopilot, "mine")).Should().Be(AutopilotRuleState.Watching, "a new rule always watches first, whatever it was given");
    }

    [Fact]
    public async Task A_Restart_Rule_Acts_Only_With_Its_Own_Opt_In_And_Never_Restarts_Twice_A_Day()
    {
        var autopilot = New();
        Program("leaky.exe", 700, bytes: 2000 * MB, cpu: 2, leaking: true);
        await autopilot.EvaluateOnceAsync();
        _now = _now.AddHours(24);
        Refresh();
        await autopilot.MarkReportShownAsync(new[] { "restart-leaking" });

        (await autopilot.SetActingAsync("restart-leaking", true)).Message.Should().Contain("Allow restarts");
        (await autopilot.SetAllowRestartAsync("trim-idle", true)).Ok.Should().BeFalse("only a restart rule has the switch");
        (await autopilot.SetAllowRestartAsync("restart-leaking", true)).Ok.Should().BeTrue();
        (await autopilot.SetActingAsync("restart-leaking", true)).Ok.Should().BeTrue();

        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().Equal("restart 700");
        var restart = autopilot.GetActions(DateTime.MinValue).First(a => a.Action == AutopilotActionKind.Restart && !a.WatchOnly);
        restart.CanUndo.Should().BeFalse();
        restart.NoUndoReason.Should().Contain("cannot be undone");
        (await autopilot.UndoAsync(restart.Id)).Message.Should().Contain("cannot be undone");

        // The program came back with a new ID and still leaks: not restarted again the same day.
        _history.Processes.Clear();
        Program("leaky.exe", 701, bytes: 2000 * MB, cpu: 2, leaking: true);
        _now = _now.AddMinutes(30);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().Equal("restart 700");

        (await autopilot.SetAllowRestartAsync("restart-leaking", false)).Ok.Should().BeTrue();
        Rule(autopilot, "restart-leaking").Acting.Should().BeFalse("taking the permission back stops it acting");
    }

    // ---- Never Winhance, Windows or the program in front (risk rule 3) ----

    [Fact]
    public async Task Winhance_Windows_Own_Processes_And_The_Program_In_Front_Are_Left_Alone()
    {
        var autopilot = New();
        Program("Winhance.exe", 600, bytes: 900 * MB, cpu: 0);
        Program("Winhance-FS-MCP.exe", 601, bytes: 900 * MB, cpu: 0);
        Program("csrss.exe", 602, bytes: 900 * MB, cpu: 0);
        Program("svchost.exe", 603, bytes: 900 * MB, cpu: 0);
        Program("lsass.exe", 604, bytes: 900 * MB, cpu: 0);
        Program("editor.exe", 605, bytes: 900 * MB, cpu: 0);
        Program("browser.exe", 606, bytes: 900 * MB, cpu: 0);
        Program("browser.exe", 607, bytes: 900 * MB, cpu: 0);
        Program("sleeper.exe", 608, bytes: 900 * MB, cpu: 0);
        Program("me.exe", Environment.ProcessId, bytes: 900 * MB, cpu: 0);
        _actuator.Names[605] = "editor.exe";
        _actuator.Foreground = 605;
        _actuator.Names[606] = "browser.exe";

        // A rule that also matches the program in front (it was never in the background), so the guard has to decide.
        var all = new AutopilotRule("all", "All", new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 100), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 0) }, AutopilotActionKind.Trim);
        (await autopilot.SaveRuleAsync(all)).Ok.Should().BeTrue();

        var matches = (await autopilot.EvaluateOnceAsync()).Where(m => m.RuleId == "all").ToList();

        matches.Should().HaveCount(10, "every program matches the rule; the guard decides");
        matches.Where(m => m.LeftAloneBecause == null).Select(m => m.Program).Should().BeEquivalentTo(new[] { "browser.exe", "browser.exe", "sleeper.exe" });
        matches.Single(m => m.Program == "Winhance.exe").LeftAloneBecause.Should().Contain("Winhance");
        matches.Single(m => m.Program == "Winhance-FS-MCP.exe").LeftAloneBecause.Should().Contain("Winhance");
        matches.Single(m => m.ProcessId == Environment.ProcessId).LeftAloneBecause.Should().Contain("Winhance");
        matches.Single(m => m.Program == "csrss.exe").LeftAloneBecause.Should().Contain("Windows needs it");
        matches.Single(m => m.Program == "svchost.exe").LeftAloneBecause.Should().Contain("Windows needs it");
        matches.Single(m => m.Program == "lsass.exe").LeftAloneBecause.Should().Contain("Windows needs it");
        matches.Single(m => m.Program == "editor.exe").LeftAloneBecause.Should().Be("it is the program in front");
        matches.Where(m => m.Program == "browser.exe").Should().OnlyContain(m => m.LeftAloneBecause == null, "the browser is not in front");
        autopilot.GetActions(DateTime.MinValue).Where(a => a.RuleId == "all").Select(a => a.Program).Should().BeEquivalentTo(new[] { "sleeper.exe", "browser.exe", "browser.exe" });

        // Every process of the program in front counts as in front (browser helpers share the window's work).
        _actuator.Foreground = 606;
        _now = _now.AddMinutes(1);
        Refresh();
        var again = (await autopilot.EvaluateOnceAsync()).Where(m => m.RuleId == "all" && m.Program == "browser.exe").ToList();
        again.Should().HaveCount(2).And.OnlyContain(m => m.LeftAloneBecause == "it is the program in front");
    }

    [Fact]
    public async Task A_Program_Used_Recently_Is_Not_In_The_Background_Yet()
    {
        var autopilot = New();
        Program("tool.exe", 800, bytes: 900 * MB, cpu: 0);
        _actuator.Names[800] = "tool.exe";
        _actuator.Foreground = 800;
        autopilot.NoteForeground();
        _actuator.Foreground = 0;

        _now = _now.AddMinutes(20);
        Refresh();
        (await autopilot.EvaluateOnceAsync()).Should().NotContain(m => m.RuleId == "trim-idle", "in front 20 minutes ago, the rule wants 30");

        _now = _now.AddMinutes(11);
        Refresh();
        (await autopilot.EvaluateOnceAsync()).Should().Contain(m => m.RuleId == "trim-idle" && m.Program == "tool.exe");

        // Before Autopilot started watching, nothing is known about what was in front: never counted as background.
        autopilot.WatchingSinceUtc = _now;
        (await autopilot.EvaluateOnceAsync()).Should().NotContain(m => m.RuleId == "trim-idle");
    }

    [Fact]
    public async Task Without_Fresh_History_Nothing_Is_Judged()
    {
        var autopilot = New();
        Program("sleeper.exe", 501, bytes: 800 * MB, cpu: 0);
        _now = _now.AddMinutes(10); // the newest sample is 10 minutes old: the recorder is off

        var matches = await autopilot.EvaluateOnceAsync();

        matches.Should().BeEmpty();
        autopilot.GetActions(DateTime.MinValue).Should().BeEmpty();
        autopilot.Status.Should().Contain("Waiting for memory history");
    }

    // ---- Action log and undo (G7) ----

    [Fact]
    public async Task Undo_Restores_What_Was_There_Before_And_Is_Never_Applied_Again()
    {
        var autopilot = await Acting("battery-priority");
        _battery = true;
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        _actuator.Looks[500] = new AutopilotProcessLook(AutopilotActuator.AboveNormalPriorityClass, false, 100 * MB);
        await autopilot.EvaluateOnceAsync();
        var done = autopilot.GetActions(DateTime.MinValue).Single(a => a.Status == AutopilotActionStatus.Done);
        done.PriorityBefore.Should().Be(AutopilotActuator.AboveNormalPriorityClass);
        done.Before.Should().Be("Above normal priority");

        var undo = await autopilot.UndoAsync(done.Id);

        undo.Ok.Should().BeTrue();
        _actuator.Calls.Should().Equal("lower 500", $"restore 500 LowerPriority {AutopilotActuator.AboveNormalPriorityClass} False");
        var undone = autopilot.GetActions(DateTime.MinValue).Single(a => a.Id == done.Id);
        undone.UndoneUtc.Should().Be(_now);
        undone.CanUndo.Should().BeFalse();
        (await autopilot.UndoAsync(done.Id)).Message.Should().Contain("undone already");

        _now = _now.AddHours(2);
        Refresh();
        _actuator.Looks[500] = new AutopilotProcessLook(AutopilotActuator.AboveNormalPriorityClass, false, 100 * MB);
        await autopilot.EvaluateOnceAsync();
        _actuator.Calls.Should().HaveCount(2, "what the user undid is not done to that program again");
    }

    [Fact]
    public async Task The_Log_Survives_A_Restart_And_An_Action_Cut_Short_Keeps_Its_Undo()
    {
        var autopilot = await Acting("efficiency-hogs");
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        await autopilot.EvaluateOnceAsync();
        autopilot.GetActions(DateTime.MinValue).Should().Contain(a => a.Status == AutopilotActionStatus.Done);

        // Winhance stops after the record was written and before its result was: the record says so, and Undo stays.
        var cut = new FakeActuator { OnAct = () => throw new OperationCanceledException() };
        var cutShort = New(cut);
        Program("busy.exe", 501, bytes: 300 * MB, cpu: 30);
        _now = _now.AddMinutes(1);
        Refresh();
        await FluentActions.Awaiting(() => cutShort.EvaluateOnceAsync()).Should().ThrowAsync<OperationCanceledException>();

        var reopened = New();
        var log = reopened.GetActions(DateTime.MinValue);
        log.Should().Contain(a => a.Program == "hog.exe" && a.Status == AutopilotActionStatus.Done);
        var interrupted = log.Single(a => a.Program == "busy.exe" && !a.WatchOnly);
        interrupted.Status.Should().Be(AutopilotActionStatus.Interrupted);
        interrupted.CanUndo.Should().BeTrue();
        reopened.StateOf(Rule(reopened, "efficiency-hogs")).Should().Be(AutopilotRuleState.Acting, "rules come back as saved");
        reopened.GetActions(_now.AddMinutes(-1)).Should().OnlyContain(a => a.TimeUtc >= _now.AddMinutes(-1), "GetActions reads from a time on (the weekly report uses it)");
    }

    [Fact]
    public async Task Nothing_Is_Done_While_The_Log_Cannot_Be_Saved()
    {
        var autopilot = await Acting("efficiency-hogs");
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        autopilot.SaveFile = (_, _) => throw new IOException("disk full");

        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().BeEmpty("no action without its record");
        autopilot.GetActions(DateTime.MinValue).Should().NotContain(a => a.RuleId == "efficiency-hogs" && !a.WatchOnly);
        autopilot.Status.Should().Contain("could not be saved");

        // Letting a rule do more is not kept when it cannot be saved; doing less holds and is retried.
        (await autopilot.SetEnabledAsync("trim-idle", true)).Should().Match<AutopilotChangeResult>(r => !r.Ok && r.Message.Contains("could not write"));
        Rule(autopilot, "trim-idle").Enabled.Should().BeFalse();
        var off = await autopilot.SetActingAsync("efficiency-hogs", false);
        off.Ok.Should().BeFalse();
        off.Message.Should().Contain("keeps trying");
        Rule(autopilot, "efficiency-hogs").Acting.Should().BeFalse();

        // Once the disk takes it again, the next look saves it.
        autopilot.SaveFile = Infrastructure.Features.Common.Services.SettingsFile.Save;
        await autopilot.EvaluateOnceAsync();
        Rule(New(), "efficiency-hogs").Acting.Should().BeFalse("watch only came back from the file after a restart");
    }

    [Fact]
    public async Task A_Rules_File_That_Cannot_Be_Read_Is_Never_Overwritten_And_Nothing_Acts()
    {
        var autopilot = await Acting("efficiency-hogs");
        var before = File.ReadAllText(_file);
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);

        using (new FileStream(_file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var locked = New();
            (await locked.EvaluateOnceAsync()).Should().BeEmpty();
            locked.Rules.Should().OnlyContain(r => !r.Enabled);
            locked.Status.Should().Contain("could not read");
        }

        _actuator.Calls.Should().BeEmpty();
        File.ReadAllText(_file).Should().Be(before);
    }

    // ---- Env switch ----

    [Fact]
    public async Task WINHANCE_AUTOPILOT_0_Turns_It_Off()
    {
        var saved = Environment.GetEnvironmentVariable("WINHANCE_AUTOPILOT");
        try
        {
            Environment.SetEnvironmentVariable("WINHANCE_AUTOPILOT", "0");
            AutopilotService.Enabled.Should().BeFalse();
            using var off = New();
            await off.StartAsync(CancellationToken.None);
            off.Loop.Should().BeNull("nothing runs in the background");
            off.Status.Should().Contain("WINHANCE_AUTOPILOT=0");

            Environment.SetEnvironmentVariable("WINHANCE_AUTOPILOT", null);
            AutopilotService.Enabled.Should().BeTrue();
            using var on = New();
            await on.StartAsync(CancellationToken.None);
            on.Loop.Should().NotBeNull();
            await on.StopAsync(CancellationToken.None);
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_AUTOPILOT", saved);
        }
    }

    [Fact]
    public void The_State_File_Follows_WINHANCE_AUTOPILOT_FILE()
    {
        var saved = Environment.GetEnvironmentVariable("WINHANCE_AUTOPILOT_FILE");
        try
        {
            Environment.SetEnvironmentVariable("WINHANCE_AUTOPILOT_FILE", _file);
            AutopilotService.DefaultStateFile().Should().Be(_file);
            Environment.SetEnvironmentVariable("WINHANCE_AUTOPILOT_FILE", null);
            AutopilotService.DefaultStateFile().Should().EndWith(Path.Combine("Winhance", "autopilot.json"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_AUTOPILOT_FILE", saved);
        }
    }

    // ---- Real process operations through the engine ----

    [Fact]
    public async Task An_Acting_Rule_Lowers_A_Child_Process_And_Undo_Restores_It()
    {
        using var child = AutopilotActuatorTests.StartChild();
        try
        {
            _now = DateTime.UtcNow; // the child's real start time must lie before the clock
            var raw = MemoryNative.ReadProcesses().Single(p => p.Id == child.Id);
            var autopilot = await Acting("battery-priority", new AutopilotActuator(start: (_, _, _) => throw new InvalidOperationException("never started")));
            _battery = true;
            Program(raw.Name, child.Id, bytes: 50 * MB, cpu: 30, createTime: raw.CreateTime);

            await autopilot.EvaluateOnceAsync();

            child.Refresh();
            child.PriorityClass.Should().Be(ProcessPriorityClass.BelowNormal);
            var done = autopilot.GetActions(DateTime.MinValue).Single(a => a.Status == AutopilotActionStatus.Done);
            done.Before.Should().Be("Normal priority");
            done.After.Should().Be("Below normal priority");

            (await autopilot.UndoAsync(done.Id)).Ok.Should().BeTrue();
            child.Refresh();
            child.PriorityClass.Should().Be(ProcessPriorityClass.Normal);
        }
        finally
        {
            AutopilotActuatorTests.Kill(child);
        }
    }

    // ---- Review fixes (PR #23) ----

    [Fact]
    public void A_Rule_With_A_Value_That_Cannot_Be_Evaluated_Or_An_Unknown_Action_Is_Refused()
    {
        var rule = new AutopilotRule("r", "r", new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 500), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 30) }, AutopilotActionKind.Trim);
        AutopilotRules.Problem(rule).Should().BeNull();
        AutopilotRules.Problem(rule with { Conditions = new[] { rule.Conditions[0], new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 1e12) } })
            .Should().Contain("at most", "TimeSpan.FromMinutes would overflow");
        AutopilotRules.Problem(rule with { Conditions = new[] { rule.Conditions[0], new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 0) } }).Should().BeNull("0 minutes stays valid");
        AutopilotRules.Problem(rule with { Conditions = new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, double.PositiveInfinity), rule.Conditions[1] } })
            .Should().NotBeNull("infinity cannot be saved");
        AutopilotRules.Problem(rule with { Conditions = new[] { new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, double.PositiveInfinity) } })
            .Should().NotBeNull();
        AutopilotRules.Problem(rule with { Action = (AutopilotActionKind)99 }).Should().Contain("does not know");
    }

    [Theory]
    [InlineData("Action", "99")]
    [InlineData("Minutes", "1000000000000")]
    public async Task A_Rule_In_The_File_That_Cannot_Be_Checked_Is_Switched_Off_And_Never_Acts(string what, string value)
    {
        await Acting("efficiency-hogs");
        var root = JsonNode.Parse(File.ReadAllText(_file))!;
        var rule = root["Rules"]!.AsArray().Single(r => (string?)r!["Id"] == "efficiency-hogs")!;
        if (what == "Action")
        {
            rule["Action"] = JsonValue.Create(int.Parse(value)); // a number the enum does not define
        }
        else
        {
            rule["Conditions"]!.AsArray().Single(c => (string?)c!["Kind"] == "InBackgroundFor")!["Value"] = JsonValue.Create(double.Parse(value));
        }

        File.WriteAllText(_file, root.ToJsonString());
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30, leaking: true);
        var autopilot = New();

        var matches = await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().BeEmpty("an unknown action is never dispatched (it used to restart)");
        matches.Should().NotContain(m => m.RuleId == "efficiency-hogs");
        Rule(autopilot, "efficiency-hogs").Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_Changed_Watching_Rule_Notes_Again_What_It_Would_Do()
    {
        var autopilot = New();
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        await autopilot.EvaluateOnceAsync();
        autopilot.GetWatchReport("efficiency-hogs")!.WouldHave.Should().ContainSingle();

        _now = _now.AddMinutes(1);
        Refresh();
        var edited = Rule(autopilot, "efficiency-hogs");
        edited = edited with { Conditions = edited.Conditions.Select(c => c.Kind == AutopilotConditionKind.CpuOver ? c with { Value = 20 } : c).ToList() };
        (await autopilot.SaveRuleAsync(edited)).Ok.Should().BeTrue();
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();

        autopilot.GetWatchReport("efficiency-hogs")!.WouldHave.Should().ContainSingle("the new watch-only day has its own entries")
            .Which.TimeUtc.Should().Be(_now);
    }

    [Fact]
    public async Task A_Program_Brought_To_The_Front_While_Its_Action_Is_Recorded_Is_Left_Alone()
    {
        var autopilot = await Acting("efficiency-hogs");
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        _actuator.Names[500] = "hog.exe";
        autopilot.SaveFile = (file, text) =>
        {
            SettingsFile.Save(file, text);
            _actuator.Foreground = 500; // the user switches to it while the record is written
        };

        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().BeEmpty();
        var record = autopilot.GetActions(DateTime.MinValue).Single(a => a.RuleId == "efficiency-hogs" && !a.WatchOnly);
        record.Status.Should().Be(AutopilotActionStatus.Failed);
        record.Result.Should().Contain("came to the front");
    }

    [Fact]
    public async Task An_Undo_Whose_Request_Cannot_Be_Saved_Leaves_The_Program_And_The_Undo_As_They_Are()
    {
        var autopilot = await Acting("battery-priority");
        _battery = true;
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        await autopilot.EvaluateOnceAsync();
        var done = autopilot.GetActions(DateTime.MinValue).Single(a => a.Status == AutopilotActionStatus.Done);
        autopilot.SaveFile = (_, _) => throw new IOException("disk full");

        var undo = await autopilot.UndoAsync(done.Id);

        undo.Ok.Should().BeFalse();
        undo.Message.Should().Contain("not changed");
        _actuator.Calls.Should().Equal("lower 500");
        var after = autopilot.GetActions(DateTime.MinValue).Single(a => a.Id == done.Id);
        after.CanUndo.Should().BeTrue();
        after.UndoRequestedUtc.Should().BeNull();
    }

    [Fact]
    public async Task A_Failed_Record_Save_Takes_No_Older_Entry_With_It()
    {
        await Acting("efficiency-hogs");
        var json = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var root = JsonNode.Parse(File.ReadAllText(_file))!;
        var actions = root["Actions"]!.AsArray();
        for (var i = 0; i < AutopilotService.MaxLogEntries; i++)
        {
            actions.Add(JsonSerializer.SerializeToNode(new AutopilotActionRecord($"old{i}", _now.AddMinutes(-60), "trim-idle", "t", AutopilotActionKind.Trim, "x.exe", 9000 + i, 1, AutopilotActionStatus.WouldHave), json));
        }

        File.WriteAllText(_file, root.ToJsonString());
        var autopilot = New();
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        autopilot.SaveFile = (_, _) => throw new IOException("disk full");

        await autopilot.EvaluateOnceAsync();

        _actuator.Calls.Should().BeEmpty();
        var log = autopilot.GetActions(DateTime.MinValue);
        log.Should().HaveCount(AutopilotService.MaxLogEntries);
        log.Should().Contain(a => a.Id == "old0", "the oldest entry is kept while the new one could not be saved");
    }

    [Fact]
    public async Task An_Undone_Change_Is_Not_Applied_Again_After_Its_Log_Entry_Is_Gone()
    {
        var autopilot = await Acting("battery-priority");
        _battery = true;
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        _actuator.Looks[500] = new AutopilotProcessLook(AutopilotActuator.AboveNormalPriorityClass, false, 100 * MB);
        await autopilot.EvaluateOnceAsync();
        var done = autopilot.GetActions(DateTime.MinValue).Single(a => a.Status == AutopilotActionStatus.Done);
        (await autopilot.UndoAsync(done.Id)).Ok.Should().BeTrue();

        // Weeks later the entry ages out of the log (the first new entry drops it); the same process still runs.
        _now = _now + AutopilotService.KeepLog + TimeSpan.FromDays(1);
        Program("big.exe", 501, bytes: 900 * MB, cpu: 30);
        _actuator.Looks[500] = new AutopilotProcessLook(AutopilotActuator.AboveNormalPriorityClass, false, 100 * MB);
        var reopened = New();
        await reopened.EvaluateOnceAsync();

        reopened.GetActions(DateTime.MinValue).Should().NotContain(a => a.Id == done.Id, "the entry itself is gone");
        _actuator.Calls.Should().Contain("lower 501").And.ContainSingle(c => c == "lower 500", "what the user undid stays undone");
    }

    [Fact]
    public async Task The_Page_Hears_When_The_Status_Changes_Without_An_Action()
    {
        var autopilot = New();
        Program("tiny.exe", 500, bytes: 1 * MB, cpu: 0);
        _now = _now.AddMinutes(10); // no fresh samples yet
        await autopilot.EvaluateOnceAsync();
        autopilot.Status.Should().Contain("Waiting for memory history");
        var heard = 0;
        autopilot.Changed += (_, _) => heard++;

        Refresh();
        await autopilot.EvaluateOnceAsync();

        autopilot.Status.Should().Contain("Watching");
        heard.Should().Be(1);
        _now = _now.AddMinutes(1);
        Refresh();
        await autopilot.EvaluateOnceAsync();
        heard.Should().Be(1, "the same kind of status again is no news");
    }

    [Fact]
    public async Task A_Saved_Rule_Does_Not_Follow_Later_Changes_To_The_Callers_List()
    {
        var autopilot = New();
        var conditions = new List<AutopilotCondition> { new(AutopilotConditionKind.MemoryOver, 500), new(AutopilotConditionKind.InBackgroundFor, 30) };
        (await autopilot.SaveRuleAsync(new AutopilotRule("mine", "Mine", conditions, AutopilotActionKind.Trim))).Ok.Should().BeTrue();

        conditions[0] = new AutopilotCondition(AutopilotConditionKind.MemoryOver, 1);

        Rule(autopilot, "mine").Conditions[0].Value.Should().Be(500);
        Rule(autopilot, "trim-idle").Conditions.Should().BeAssignableTo<System.Collections.ObjectModel.ReadOnlyCollection<AutopilotCondition>>();
    }

    [Fact]
    public async Task Efficiency_Mode_Left_On_By_A_Failed_Action_Can_Be_Undone()
    {
        var autopilot = await Acting("efficiency-hogs");
        Program("hog.exe", 500, bytes: 300 * MB, cpu: 30);
        _actuator.EfficiencyResult = new AutopilotStepResult(false, "Could not lower its priority. Efficiency mode is still on")
        {
            PriorityBefore = 0x20,
            EfficiencyAfter = true,
            PartlyDone = true,
        };

        await autopilot.EvaluateOnceAsync();

        var record = autopilot.GetActions(DateTime.MinValue).Single(a => a.RuleId == "efficiency-hogs" && !a.WatchOnly);
        record.Status.Should().Be(AutopilotActionStatus.Failed);
        record.CanUndo.Should().BeTrue();
        (await autopilot.UndoAsync(record.Id)).Ok.Should().BeTrue();
        _actuator.Calls.Should().Contain("restore 500 EfficiencyMode 32 False");
    }

    [Fact]
    public void A_Failed_Restart_Is_Not_Said_To_Have_Started_The_Program_Again()
    {
        var failed = new AutopilotActionRecord("x", _now, "restart-leaking", "r", AutopilotActionKind.Restart, "leaky.exe", 700, 1, AutopilotActionStatus.Failed);
        failed.NoUndoReason.Should().Be("A restart cannot be undone");
    }

    [Fact]
    public async Task A_Hold_While_A_Game_Is_In_Front_Does_Not_Stop_Autopilot_And_A_Pause_Does()
    {
        Program("sleeper.exe", 501, bytes: 800 * MB, cpu: 0);
        var all = new AutopilotRule("all", "All", new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 100), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 0) }, AutopilotActionKind.Trim);

        async Task<AutopilotService> Run(Action<BackgroundWork> pause)
        {
            if (File.Exists(_file))
            {
                File.Delete(_file);
            }

            var work = new BackgroundWork();
            work.MarkAppShown();
            pause(work);
            var autopilot = new AutopilotService(_history, _file, timings: new AutopilotTimings(TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(20), TimeSpan.FromHours(24), TimeSpan.FromMinutes(10)), clock: () => _now, work: work)
            {
                Actuator = _actuator,
            };
            (await autopilot.SaveRuleAsync(all)).Ok.Should().BeTrue();
            await autopilot.StartAsync(CancellationToken.None);
            return autopilot;
        }

        using (var held = await Run(w => w.Hold("game.exe")))
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!held.GetActions(DateTime.MinValue).Any(a => a.RuleId == "all") && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            held.GetActions(DateTime.MinValue).Should().Contain(a => a.RuleId == "all", "Autopilot looks while a game is in front");
            await held.StopAsync(CancellationToken.None);
        }

        using var paused = await Run(w => w.Pause());
        await Task.Delay(500);
        paused.GetActions(DateTime.MinValue).Should().NotContain(a => a.RuleId == "all", "the user's Pause stops it");
        paused.Status.Should().Contain("Paused");
        await paused.StopAsync(CancellationToken.None);
    }

    // ---- Helpers ----

    private AutopilotService New(IAutopilotActuator? actuator = null) => new(
        _history,
        _file,
        notices: _notices,
        timings: new AutopilotTimings(TimeSpan.Zero, TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(5), TimeSpan.FromHours(24), TimeSpan.FromMinutes(10)),
        clock: () => _now,
        onBattery: () => _battery)
    {
        Actuator = actuator ?? _actuator,
        WatchingSinceUtc = _now.AddHours(-2),
    };

    /// <summary>A service whose rule went through its watch-only day and report and acts (only that rule).</summary>
    private async Task<AutopilotService> Acting(string rule, IAutopilotActuator? actuator = null)
    {
        var setup = New(actuator);
        await setup.EvaluateOnceAsync(); // first start: built-in rules watch from now
        foreach (var r in setup.Rules.Where(r => r.Id != rule))
        {
            await setup.SetEnabledAsync(r.Id, false);
        }

        _now = _now.AddHours(24);
        (await setup.MarkReportShownAsync(new[] { rule })).Ok.Should().BeTrue();
        (await setup.SetActingAsync(rule, true)).Ok.Should().BeTrue();
        var autopilot = New(actuator);
        autopilot.StateOf(Rule(autopilot, rule)).Should().Be(AutopilotRuleState.Acting);
        return autopilot;
    }

    private static AutopilotRule Rule(AutopilotService autopilot, string id) => autopilot.Rules.Single(r => r.Id == id);

    /// <summary>A program in the history: 30-second samples over the last 10 minutes, ending now.</summary>
    private void Program(string name, int pid, ulong bytes, double cpu, bool leaking = false, long createTime = 0)
    {
        var process = new HistoryProcess(name, pid, createTime == 0 ? _now.AddHours(-3).ToFileTimeUtc() : createTime);
        _history.Processes.Add((process, cpu, bytes));
        if (leaking)
        {
            _history.Leaking.Add(process);
        }

        Refresh();
    }

    /// <summary>Moves every program's samples so the newest is now.</summary>
    private void Refresh() => _history.Now = _now;

    internal sealed class FakeHistory : IMemoryHistoryService
    {
        public List<(HistoryProcess Process, double Cpu, ulong Private)> Processes { get; } = new();

        public List<HistoryProcess> Leaking { get; } = new();

        public DateTime Now { get; set; }

        public TimeSpan Interval => TimeSpan.FromSeconds(30);

        public bool IsRecording => true;

        public event EventHandler? Sampled
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public void Stop()
        {
        }

        public MemoryHistoryStatus GetStatus() => new(true, null, null, 0, 0, false, null);

        public Task<MemoryHistoryRange> ReadAsync(DateTime from, DateTime to, CancellationToken cancellationToken = default)
        {
            if (Processes.Count == 0)
            {
                return Task.FromResult(MemoryHistoryRange.Empty(from, to));
            }

            var times = Enumerable.Range(0, 21).Select(i => Now.AddSeconds(-30 * (20 - i)).ToLocalTime()).ToList();
            var list = Processes.Select(p => new ProcessHistory(p.Process, times.Select(t => new ProcessPoint(t, p.Private, p.Private, p.Cpu, 100, 4, 0)).ToList())).ToList();
            return Task.FromResult(new MemoryHistoryRange(from, to, Array.Empty<SystemPoint>(), list));
        }

        public IReadOnlyList<LeakSuspect> FindLeaks(MemoryHistoryRange range) =>
            Leaking.Select(p => new LeakSuspect(LeakKind.Memory, p, p.Name, string.Empty, 100 * MB, 500 * MB, TimeSpan.FromHours(2), 0.99, Now)).ToList();
    }

    internal sealed class FakeActuator : IAutopilotActuator
    {
        public List<string> Calls { get; } = new();

        public Dictionary<int, AutopilotProcessLook> Looks { get; } = new();

        public Dictionary<int, string> Names { get; } = new();

        public int Foreground { get; set; }

        public Action? OnAct { get; set; }

        public AutopilotProcessLook? Look(int pid, long createTime) =>
            Looks.TryGetValue(pid, out var look) ? look : new AutopilotProcessLook(0x20, false, 100 * MB);

        public int ForegroundProcessId() => Foreground;

        public string? ProcessName(int pid) => Names.TryGetValue(pid, out var name) ? name : null;

        public AutopilotStepResult Trim(int pid, long createTime) => Act($"trim {pid}", new AutopilotStepResult(true, "Trimmed") { MemoryBefore = 100 * MB, MemoryAfter = 10 * MB });

        public AutopilotStepResult? EfficiencyResult { get; set; }

        public AutopilotStepResult SetEfficiency(int pid, long createTime) =>
            Act($"efficiency {pid}", EfficiencyResult ?? new AutopilotStepResult(true, "Efficiency mode on") { PriorityBefore = 0x20, PriorityAfter = 0x40, EfficiencyAfter = true });

        public AutopilotStepResult LowerPriority(int pid, long createTime)
        {
            var before = Look(pid, createTime)!.Priority;
            Looks[pid] = new AutopilotProcessLook(AutopilotActuator.BelowNormalPriorityClass, false, 100 * MB);
            return Act($"lower {pid}", new AutopilotStepResult(true, "Lowered") { PriorityBefore = before, PriorityAfter = AutopilotActuator.BelowNormalPriorityClass });
        }

        public AutopilotStepResult Restore(int pid, long createTime, AutopilotActionKind action, uint priorityBefore, bool efficiencyBefore)
        {
            Calls.Add($"restore {pid} {action} {priorityBefore} {efficiencyBefore}");
            return new AutopilotStepResult(true, "Restored");
        }

        public Task<AutopilotStepResult> RestartAsync(int pid, long createTime, CancellationToken ct) =>
            Task.FromResult(Act($"restart {pid}", new AutopilotStepResult(true, "Restarted")));

        /// <summary>Running copies of a program by name (the five-minute check reads them).</summary>
        public Dictionary<string, List<AutopilotRunning>> Copies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public Task<AutopilotStepResult> EndAsync(int pid, long createTime, CancellationToken ct)
        {
            Looks.Remove(pid);
            foreach (var list in Copies.Values)
            {
                list.RemoveAll(p => p.Id == pid);
            }

            return Task.FromResult(Act($"end {pid}", new AutopilotStepResult(true, "Ended")
            {
                MemoryBefore = 100 * MB,
                ProgramPath = $@"C:\Programs\p{pid}.exe",
                Arguments = "--tray",
                WorkingFolder = @"C:\Programs",
            }));
        }

        public AutopilotStepResult Start(string path, string? arguments, string? folder)
        {
            Calls.Add($"start {path} {arguments} {folder}");
            return new AutopilotStepResult(true, "Started again (new process 9999)");
        }

        public AutopilotStepResult Limit(int pid, long createTime, AutopilotActionKind kind, double value) =>
            Act($"limit {pid} {kind} {value}", new AutopilotStepResult(true, "Limited") { MemoryBefore = 100 * MB, MemoryAfter = 100 * MB });

        public AutopilotStepResult? UnlimitResult { get; set; }

        public AutopilotStepResult Unlimit(int pid, long createTime, AutopilotActionKind kind)
        {
            Calls.Add($"unlimit {pid} {kind}");
            return UnlimitResult ?? new AutopilotStepResult(true, "Lifted");
        }

        public AutopilotStepResult Balance(int pid, long createTime)
        {
            var before = Look(pid, createTime)!;
            Looks[pid] = before with { Priority = AutopilotActuator.BelowNormalPriorityClass };
            return Act($"balance {pid}", new AutopilotStepResult(true, "Lowered: CPU priority Below normal, disk priority Low, memory priority Low")
            {
                PriorityBefore = before.Priority,
                PriorityAfter = AutopilotActuator.BelowNormalPriorityClass,
                IoPriorityBefore = 2,
                MemoryPriorityBefore = 5,
            });
        }

        public AutopilotStepResult RestoreBalance(int pid, long createTime, uint priorityBefore, int ioPriorityBefore, uint memoryPriorityBefore)
        {
            Calls.Add($"putback {pid} {priorityBefore} {ioPriorityBefore} {memoryPriorityBefore}");
            if (Looks.TryGetValue(pid, out var look))
            {
                Looks[pid] = look with { Priority = priorityBefore };
            }

            return new AutopilotStepResult(true, "Put back: Normal priority, disk priority, memory priority");
        }

        public IReadOnlyList<AutopilotRunning> Running(string name) =>
            Copies.TryGetValue(name, out var list) ? list.ToList() : Array.Empty<AutopilotRunning>();

        private AutopilotStepResult Act(string call, AutopilotStepResult result)
        {
            OnAct?.Invoke();
            Calls.Add(call);
            return result;
        }
    }

    private sealed class RecordingNotices : INoticeService
    {
        public event EventHandler<Notice>? Posted;

        public List<Notice> Notices { get; } = new();

        public IReadOnlyList<NoticeKind> Kinds { get; } = Enum.GetValues<NoticeKind>();

        public bool IsEnabled(NoticeKind kind) => true;

        public void SetEnabled(NoticeKind kind, bool enabled)
        {
        }

        public void Post(Notice notice)
        {
            Notices.Add(notice);
            Posted?.Invoke(this, notice);
        }
    }
}
