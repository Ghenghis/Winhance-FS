using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.WPF.Features.AdvancedTools.ViewModels;
using Xunit;

namespace Winhance.Tests.AdvancedTools;

/// <summary>The Autopilot section of the Memory Cleaner (plan Z10): rules with state and preview, the report, the log.</summary>
public sealed class AutopilotViewModelTests
{
    private static readonly AutopilotRule Waiting = new("w", "Waiting rule", new[] { new AutopilotCondition(AutopilotConditionKind.CpuOver, 15), new AutopilotCondition(AutopilotConditionKind.InBackgroundFor, 10) }, AutopilotActionKind.EfficiencyMode)
    {
        Enabled = true,
        WatchStartedUtc = DateTime.UtcNow.AddHours(-30),
    };

    private static readonly AutopilotRule Watching = Waiting with { Id = "n", Name = "Watching rule", WatchStartedUtc = DateTime.UtcNow.AddHours(-2) };

    private static (MemoryCleanerViewModel Vm, Mock<IAutopilotService> Autopilot) Create()
    {
        var autopilot = new Mock<IAutopilotService>();
        var done = new AutopilotActionRecord("a1", DateTime.UtcNow, "w", "Waiting rule", AutopilotActionKind.EfficiencyMode, "hog.exe", 500, 1, AutopilotActionStatus.Done)
        {
            Before = "Normal priority, Efficiency mode off",
            After = "Low priority, Efficiency mode on",
            Result = "Efficiency mode on",
        };
        var would = done with { Id = "a2", Status = AutopilotActionStatus.WouldHave, After = string.Empty, Result = "Watch only" };
        autopilot.SetupGet(a => a.Rules).Returns(new[] { Waiting, Watching });
        autopilot.SetupGet(a => a.WatchPeriod).Returns(TimeSpan.FromHours(24));
        autopilot.SetupGet(a => a.Status).Returns("Watching with 2 rule(s)");
        autopilot.Setup(a => a.StateOf(It.Is<AutopilotRule>(r => r.Id == "w"))).Returns(AutopilotRuleState.ReportWaiting);
        autopilot.Setup(a => a.StateOf(It.Is<AutopilotRule>(r => r.Id == "n"))).Returns(AutopilotRuleState.Watching);
        autopilot.Setup(a => a.PreviewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new AutopilotMatch("w", "hog.exe", 500, 300UL * 1024 * 1024, null),
            new AutopilotMatch("w", "Winhance.exe", 9, 300UL * 1024 * 1024, "it is Winhance or Windows itself"),
        });
        autopilot.Setup(a => a.GetActions(It.IsAny<DateTime>())).Returns(new[] { done, would });
        autopilot.Setup(a => a.GetWatchReport("w")).Returns(new AutopilotWatchReport("w", Waiting.WatchStartedUtc!.Value, Waiting.WatchStartedUtc.Value.AddHours(24), true, new[] { would }));
        autopilot.Setup(a => a.GetWatchReport("n")).Returns(new AutopilotWatchReport("n", Watching.WatchStartedUtc!.Value, Watching.WatchStartedUtc.Value.AddHours(24), false, Array.Empty<AutopilotActionRecord>()));
        autopilot.Setup(a => a.MarkReportShownAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Report shown"));
        autopilot.Setup(a => a.UndoAsync("a1", It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Restored: Normal priority again"));
        var vm = new MemoryCleanerViewModel(null, null) { Autopilot = autopilot.Object, Confirm = (_, _) => true };
        return (vm, autopilot);
    }

    [Fact]
    public async Task The_Section_Lists_Rules_With_State_Preview_And_The_Log_With_Undo()
    {
        var (vm, _) = Create();

        await vm.RefreshAutopilotAsync();

        vm.AutopilotStatus.Should().Be("Watching with 2 rule(s)");
        vm.AutopilotRuleRows.Select(r => r.StateText).Should().Equal("Watch only: day over, see its report", "Watch only, 22 h left");
        vm.AutopilotRuleRows[0].MatchText.Should().Contain("hog.exe (500, 300 MB)").And.Contain("Winhance.exe: it is Winhance or Windows itself");
        vm.AutopilotRuleRows[0].CanLetAct.Should().BeFalse("its report was not shown yet");
        vm.AutopilotRuleRows[0].Conditions.Select(c => c.Value).Should().Equal("15", "10");
        vm.AutopilotActions.Should().HaveCount(2);
        vm.AutopilotActions[0].CanUndo.Should().BeTrue();
        vm.AutopilotActions[1].CanUndo.Should().BeFalse();
        vm.AutopilotActions[1].ResultText.Should().Contain("nothing was done");
    }

    [Fact]
    public async Task Seeing_A_Finished_Report_Is_What_Opens_The_Gate_And_A_Running_One_Does_Not()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();

        vm.SelectedAutopilotRule = vm.AutopilotRuleRows.Single(r => r.Rule.Id == "n");
        autopilot.Verify(a => a.MarkReportShownAsync(It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Never());
        vm.AutopilotReportTitle.Should().Contain("watching");

        vm.SelectedAutopilotRule = vm.AutopilotRuleRows.Single(r => r.Rule.Id == "w");
        await Task.Yield();
        autopilot.Verify(a => a.MarkReportShownAsync(It.Is<IEnumerable<string>>(ids => ids.Single() == "w"), It.IsAny<CancellationToken>()), Times.Once());
        vm.AutopilotReport.Should().ContainSingle().Which.ProgramText.Should().Be("hog.exe (500)");
        vm.AutopilotReportTitle.Should().Contain("is over").And.Contain("1 time(s)");
    }

    [Fact]
    public async Task Undo_From_The_Log_Asks_The_Service_And_Shows_What_It_Did()
    {
        var (vm, autopilot) = Create();
        await vm.RefreshAutopilotAsync();

        await vm.AutopilotActions[0].UndoCommand.ExecuteAsync(null);

        autopilot.Verify(a => a.UndoAsync("a1", It.IsAny<CancellationToken>()), Times.Once());
        vm.AutopilotMessage.Should().Be("Restored: Normal priority again");
    }

    [Fact]
    public async Task Applying_An_Edited_Value_Saves_The_Rule_And_A_Bad_Value_Is_Refused()
    {
        var (vm, autopilot) = Create();
        autopilot.Setup(a => a.SaveRuleAsync(It.IsAny<AutopilotRule>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AutopilotChangeResult(true, "Saved. It watches for a day before it can act."));
        await vm.RefreshAutopilotAsync();
        var row = vm.AutopilotRuleRows[0];

        row.Conditions[0].Value = "lots";
        await row.ApplyCommand.ExecuteAsync(null);
        vm.AutopilotMessage.Should().Contain("not a number");
        autopilot.Verify(a => a.SaveRuleAsync(It.IsAny<AutopilotRule>(), It.IsAny<CancellationToken>()), Times.Never());

        row.Conditions[0].Value = "25";
        await row.ApplyCommand.ExecuteAsync(null);
        autopilot.Verify(a => a.SaveRuleAsync(It.Is<AutopilotRule>(r => r.Id == "w" && r.Conditions[0].Value == 25 && r.Conditions[1].Value == 10), It.IsAny<CancellationToken>()), Times.Once());
        vm.AutopilotMessage.Should().Contain("watches for a day");
    }
}
