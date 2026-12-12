using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>
/// The Autopilot section's rule editor (plan G5: add, edit and remove by picking conditions and an action), the
/// profile picker (G13), the per-program caps and limits (G12) and the five-minute check in the log (G14).
/// </summary>
public sealed class AutopilotEditorViewModelTests
{
    private static readonly AutopilotRule Mine = new("user-1", "Mine", new[] { new AutopilotCondition(AutopilotConditionKind.MemoryOver, 400), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 20) }, AutopilotActionKind.MemoryCap)
    {
        Enabled = true,
        ActionValue = 600,
        WatchStartedUtc = DateTime.UtcNow.AddHours(-1),
    };

    private static (MemoryCleanerViewModel Vm, Mock<IAutopilotService> Autopilot) Create()
    {
        var autopilot = new Mock<IAutopilotService>();
        autopilot.SetupGet(a => a.Rules).Returns(new[] { AutopilotRules.BuiltIn[0] with { WatchStartedUtc = DateTime.UtcNow }, Mine });
        autopilot.SetupGet(a => a.WatchPeriod).Returns(TimeSpan.FromHours(24));
        autopilot.SetupGet(a => a.Status).Returns("Watching");
        autopilot.Setup(a => a.StateOf(It.IsAny<AutopilotRule>())).Returns(AutopilotRuleState.Watching);
        autopilot.Setup(a => a.PreviewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<AutopilotMatch>());
        autopilot.Setup(a => a.GetActions(It.IsAny<DateTime>())).Returns(new[]
        {
            new AutopilotActionRecord("t", DateTime.UtcNow, "trim-idle", "Trim", AutopilotActionKind.Trim, "app.exe", 5, 1, AutopilotActionStatus.Done) { CheckResult = "Five minutes later: 30 MB in RAM (was 100 MB), 70 MB returned" },
            new AutopilotActionRecord("e", DateTime.UtcNow, "user-1", "Mine", AutopilotActionKind.End, "tray.exe", 6, 1, AutopilotActionStatus.Done) { ProgramPath = @"C:\tray.exe" },
        });
        autopilot.SetupGet(a => a.Profiles).Returns(AutopilotRules.BuiltInProfiles);
        autopilot.SetupGet(a => a.ActiveProfileId).Returns("gaming");
        autopilot.SetupGet(a => a.ChosenProfileId).Returns("work");
        autopilot.SetupGet(a => a.AutoSwitchProfiles).Returns(true);
        autopilot.SetupGet(a => a.ProgramLimits).Returns(new[] { new AutopilotProgramLimit("tool.exe", 300, 25) });
        autopilot.Setup(a => a.SaveRuleAsync(It.IsAny<AutopilotRule>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Saved. It watches for a day before it can act."));
        autopilot.Setup(a => a.RemoveRuleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Removed."));
        autopilot.Setup(a => a.ChooseProfileAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Saved. Quiet is in effect."));
        autopilot.Setup(a => a.SetProgramLimitAsync(It.IsAny<AutopilotProgramLimit>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Set"));
        autopilot.Setup(a => a.RemoveProgramLimitAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Removed."));
        autopilot.Setup(a => a.PreviewRuleAsync(It.IsAny<AutopilotRule>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new AutopilotMatch("x", "big.exe", 500, 900 * 1024UL * 1024, null),
            new AutopilotMatch("x", "csrss.exe", 4, 900 * 1024UL * 1024, "Windows needs it"),
        });
        var vm = new MemoryCleanerViewModel(null, null) { Autopilot = autopilot.Object, Confirm = (_, _) => true };
        return (vm, autopilot);
    }

    [Fact]
    public async Task A_New_Rule_Is_Built_From_Picked_Conditions_And_An_Action_And_Saved_To_Watch_First()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();

        vm.NewAutopilotRuleCommand.Execute(null);
        var editor = vm.AutopilotEditor!;
        vm.IsAutopilotEditorOpen.Should().BeTrue();
        vm.IsAutopilotReportShown.Should().BeFalse();
        AutopilotRuleEditor.ConditionChoices.Select(c => c.Value).Should().BeEquivalentTo(Enum.GetValues<AutopilotConditionKind>());
        AutopilotRuleEditor.ActionChoices.Select(c => c.Value).Should().Contain(new[] { AutopilotActionKind.MemoryCap, AutopilotActionKind.End, AutopilotActionKind.BackgroundBalance });

        editor.Name = "Cap big background programs";
        editor.AddConditionCommand.Execute(null);
        editor.Conditions[2].Kind = AutopilotConditionKind.OnBattery;
        editor.Conditions[2].HasValue.Should().BeFalse();
        editor.Action = AutopilotActionKind.MemoryCap;
        editor.ActionHasValue.Should().BeTrue();
        editor.ActionUnit.Should().Be("MB");

        await editor.SaveCommand.ExecuteAsync(null);
        vm.AutopilotMessage.Should().Contain("cap in MB", "a cap needs its value");
        autopilot.Verify(a => a.SaveRuleAsync(It.IsAny<AutopilotRule>(), It.IsAny<CancellationToken>()), Times.Never());

        editor.ActionValue = "800";
        await editor.PreviewCommand.ExecuteAsync(null);
        editor.PreviewText.Should().Contain("big.exe (500)").And.Contain("1 more left alone");
        await editor.SaveCommand.ExecuteAsync(null);

        autopilot.Verify(a => a.SaveRuleAsync(It.Is<AutopilotRule>(r =>
            r.Id.StartsWith("user-") && r.Name == "Cap big background programs" && r.Action == AutopilotActionKind.MemoryCap && r.ActionValue == 800
            && r.Conditions.Select(c => c.Kind).SequenceEqual(new[] { AutopilotConditionKind.MemoryOver, AutopilotConditionKind.InBackgroundFor, AutopilotConditionKind.OnBattery })), It.IsAny<CancellationToken>()), Times.Once());
        vm.AutopilotMessage.Should().Contain("watches for a day");
        vm.AutopilotEditor.Should().BeNull("a saved rule closes the editor");
    }

    [Fact]
    public async Task An_Existing_Rule_Is_Edited_Under_Its_Own_Id_And_A_Rule_Without_Background_Time_Is_Refused()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();
        var row = vm.AutopilotRuleRows.Single(r => r.Rule.Id == "user-1");

        row.EditCommand.Execute(null);
        var editor = vm.AutopilotEditor!;
        editor.IsEdit.Should().BeTrue();
        editor.Name.Should().Be("Mine");
        editor.ActionValue.Should().Be("600");
        editor.Conditions.Select(c => c.Value).Should().Equal("400", "20");

        editor.Conditions[1].RemoveCommand.Execute(null);
        await editor.SaveCommand.ExecuteAsync(null);
        vm.AutopilotMessage.Should().Contain("in the background for");
        autopilot.Verify(a => a.SaveRuleAsync(It.IsAny<AutopilotRule>(), It.IsAny<CancellationToken>()), Times.Never());

        editor.AddConditionCommand.Execute(null);
        editor.Conditions[1].Kind = AutopilotConditionKind.InBackgroundFor;
        editor.Conditions[1].Value = "45";
        editor.Action = AutopilotActionKind.CpuLimit;
        editor.ActionValue = "20";
        await editor.SaveCommand.ExecuteAsync(null);

        autopilot.Verify(a => a.SaveRuleAsync(It.Is<AutopilotRule>(r => r.Id == "user-1" && r.Action == AutopilotActionKind.CpuLimit && r.ActionValue == 20
            && r.Conditions[1].Kind == AutopilotConditionKind.InBackgroundFor && r.Conditions[1].Value == 45), It.IsAny<CancellationToken>()), Times.Once());

        vm.EditAutopilotRule(Mine);
        vm.AutopilotEditor!.CancelCommand.Execute(null);
        vm.AutopilotEditor.Should().BeNull();
    }

    [Fact]
    public async Task Only_A_Rule_The_User_Added_Can_Be_Removed_And_Only_After_Asking()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();
        vm.AutopilotRuleRows.Single(r => r.Rule.Id == "trim-idle").IsUserRule.Should().BeFalse();
        var mine = vm.AutopilotRuleRows.Single(r => r.Rule.Id == "user-1");
        mine.IsUserRule.Should().BeTrue();

        vm.Confirm = (_, _) => false;
        await mine.RemoveCommand.ExecuteAsync(null);
        autopilot.Verify(a => a.RemoveRuleAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());

        vm.Confirm = (_, _) => true;
        await vm.AutopilotRuleRows.Single(r => r.Rule.Id == "user-1").RemoveCommand.ExecuteAsync(null);
        autopilot.Verify(a => a.RemoveRuleAsync("user-1", It.IsAny<CancellationToken>()), Times.Once());
        vm.AutopilotMessage.Should().Be("Removed.");
    }

    [Fact]
    public async Task The_Profile_Picker_Shows_What_Is_In_Effect_And_Picking_One_Asks_The_Service()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();

        vm.AutopilotProfiles.Select(p => p.Id).Should().Equal(null, "gaming", "work", "battery", "quiet");
        vm.AutopilotProfiles.Single(p => p.Id == "gaming").Name.Should().Contain("by itself while a game is in front");
        vm.SelectedAutopilotProfile!.Id.Should().Be("work");
        vm.AutopilotProfileText.Should().Contain("In effect: Gaming").And.Contain("Picked by hand: Work");
        vm.AutopilotAutoSwitch.Should().BeTrue();
        autopilot.Verify(a => a.ChooseProfileAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never(), "filling the picker picks nothing");

        vm.SelectedAutopilotProfile = vm.AutopilotProfiles.Single(p => p.Id == "quiet");
        await Task.Yield();
        autopilot.Verify(a => a.ChooseProfileAsync("quiet", It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task Program_Limits_Are_Listed_Set_And_Removed_And_The_Log_Shows_The_Five_Minute_Check()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();

        vm.AutopilotLimits.Should().ContainSingle().Which.Text.Should().Be("memory at most 300 MB, CPU at most 25 %");
        vm.LimitProgram = "game.exe";
        vm.LimitMemory = "lots";
        await vm.SetProgramLimitCommand.ExecuteAsync(null);
        vm.AutopilotMessage.Should().Contain("numbers");

        vm.LimitMemory = "2048";
        vm.LimitCpu = string.Empty;
        await vm.SetProgramLimitCommand.ExecuteAsync(null);
        autopilot.Verify(a => a.SetProgramLimitAsync(new AutopilotProgramLimit("game.exe", 2048, null), It.IsAny<CancellationToken>()), Times.Once());

        await vm.AutopilotLimits[0].RemoveCommand.ExecuteAsync(null);
        autopilot.Verify(a => a.RemoveProgramLimitAsync("tool.exe", It.IsAny<CancellationToken>()), Times.Once());

        vm.AutopilotActions[0].CheckText.Should().Contain("70 MB returned");
        vm.AutopilotActions[1].ActionText.Should().Be("End");
        vm.AutopilotActions[1].CanUndo.Should().BeTrue("Undo starts an ended program again");
    }
}
