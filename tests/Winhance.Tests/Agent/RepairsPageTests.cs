using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Tests.FileManager;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Repairs;

/// <summary>The Repairs page: what the user is shown and what each button does (agent contract WF-30, WF-36).</summary>
public sealed class RepairsPageTests : IDisposable
{
    private readonly RepairsBench _bench = new();
    private readonly WordOperation _words = new("repair_acl", onByDefault: false) { Words = { ["colour"] = "red" } };

    public void Dispose() => _bench.Dispose();

    private RepairsViewModel Page() => new(_bench.Broker(_words), _bench.Queue, _bench.Planner, _bench.Models, _bench.Volumes) { OnUi = a => a() };

    [Fact]
    public async Task The_User_Sees_Every_Step_Turns_The_Kind_On_Approves_And_Undoes()
    {
        var plan = _bench.Plans.Save("repair_acl", "Give you access to 1 folder", new[] { WordOperation.Step("colour", "red", "blue") }, p => p with
        {
            Principal = "Claude",
            Notes = new[] { "Two folders are left out." },
            Volumes = new System.Collections.Generic.Dictionary<string, int> { [_bench.Id("A")] = 1 },
        });
        _bench.Propose(plan);
        var page = Page();
        await page.RefreshCommand.ExecuteAsync(null);

        var card = page.Waiting.Single();
        card.Title.Should().Be("Give you access to 1 folder");
        card.From.Should().Contain("Claude");
        card.Steps.Single().Should().BeEquivalentTo(new { Number = 1, What = "Set word", Target = "colour", Before = "red", After = "blue" });
        card.Notes.Should().Equal("Two folders are left out.");
        card.Needs.Should().Contain("Media A").And.Contain("administrator");
        card.CanApprove.Should().BeFalse();
        card.Blocked.Should().Contain("off");

        page.Kinds.Single(k => k.Title == "Set repair_acl").IsOn = true;
        await page.RefreshCommand.ExecuteAsync(null);
        card = page.Waiting.Single();
        card.CanApprove.Should().BeTrue(card.Blocked);
        await page.ApproveCommand.ExecuteAsync(card);

        _words.Words["colour"].Should().Be("blue");
        page.Waiting.Should().BeEmpty();
        var run = page.History.Single();
        run.Run.State.Should().Be(RepairRunState.Done);
        run.CanUndo.Should().BeTrue();
        run.CanContinue.Should().BeFalse();
        run.IsModels.Should().BeFalse();
        await page.UndoCommand.ExecuteAsync(run);
        _words.Words["colour"].Should().Be("red");
        page.History.Single().StateText.Should().Be("Undone");
        page.IsRunning.Should().BeFalse();
    }

    [Fact]
    public async Task What_Cannot_Be_Undone_Asks_For_One_More_Click_And_Reject_Changes_Nothing()
    {
        var plan = _bench.Plans.Save("repair_acl", "For good", Enumerable.Range(0, 30).Select(_ => WordOperation.Step("colour", "red", "blue")).ToList(), p => p with { Reversible = false });
        _bench.Propose(plan);
        var page = Page();
        page.Kinds.Should().BeEmpty("nothing is read before the page is shown");
        await page.RefreshCommand.ExecuteAsync(null);
        page.Kinds.Single(k => k.Title == "Set repair_acl").IsOn = true;
        await page.RefreshCommand.ExecuteAsync(null);

        var card = page.Waiting.Single();
        card.Steps.Should().HaveCount(RepairCard.FirstSteps);
        card.HasMore.Should().BeTrue();
        card.ShowAllCommand.Execute(null);
        card.Steps.Should().HaveCount(30);
        card.CanApprove.Should().BeFalse();
        card.IsUnderstood = true;
        card.CanApprove.Should().BeTrue();
        await page.RefreshCommand.ExecuteAsync(null);
        page.Waiting.Single().Should().Match<RepairPlanCard>(c => c.IsUnderstood && c.ShowsAll, "reading again keeps what the user did");

        await page.RejectCommand.ExecuteAsync(page.Waiting.Single());
        page.Waiting.Should().BeEmpty();
        page.NotRun.Single().Should().Contain("For good").And.Contain("Nothing was changed");
        _words.Ran.Should().BeEmpty();
    }

    [Fact]
    public async Task The_User_Plans_A_Copy_And_An_Interrupted_One_Is_Shown_First()
    {
        var folder = Path.Combine(_bench.DriveA, "Game");
        RepairsBench.Write(Path.Combine(folder, "a.txt"), 10);
        var page = Page();
        page.CopySource = folder;
        page.CopyTarget = "nowhere";
        await page.PlanCopyCommand.ExecuteAsync(null);
        page.Status.Should().Contain("full path");
        page.PickFolder = _ => _bench.DriveB;
        page.PickCopyTargetCommand.Execute(null);
        await page.PlanCopyCommand.ExecuteAsync(null);

        var card = page.Waiting.Single();
        card.HasFiles.Should().BeTrue();
        card.IsFilesOpen = true;
        for (var i = 0; i < 200 && card.Files.Count == 0; i++)
        {
            await Task.Delay(10);
        }

        card.Files.Single().Should().StartWith("a.txt");
        await page.ApproveCommand.ExecuteAsync(card);
        page.History.Single().Summary.Should().Contain("1 of 1 file copied and read back");

        _bench.CrashAfter("Applied");
        page = Page();
        await page.RefreshCommand.ExecuteAsync(null);
        page.History.Should().BeEmpty();
        page.Interrupted.Single().CanContinue.Should().BeTrue();
        await page.ContinueCommand.ExecuteAsync(page.Interrupted.Single());
        page.Interrupted.Should().BeEmpty();
        page.History.Single().StateText.Should().Be("Done and checked");
    }

    [Fact]
    public async Task The_Models_Of_A_Folder_Are_Listed_To_Choose_From()
    {
        var store = Path.Combine(_bench.DriveA, "lm");
        Directory.CreateDirectory(Path.Combine(store, "maker", "Good"));
        Directory.CreateDirectory(Path.Combine(store, "maker", "Half"));
        File.WriteAllText(Path.Combine(store, "maker", "Good", "good.gguf"), "GGUF");
        File.WriteAllText(Path.Combine(store, "maker", "Half", "half-00001-of-00002.gguf"), "GGUF");
        var page = Page();
        page.ModelFolder = store;
        await page.FindModelsCommand.ExecuteAsync(null);

        page.ModelRows.Select(m => m.CanPick).Should().Equal(true, false);
        page.ModelTarget = Path.Combine(_bench.DriveB, "lm");
        await page.PlanModelsCommand.ExecuteAsync(null);
        page.Status.Should().Contain("at least one model");
        page.ModelRows[0].IsPicked = true;
        await page.PlanModelsCommand.ExecuteAsync(null);
        await page.ApproveCommand.ExecuteAsync(page.Waiting.Single());

        var run = page.History.Single();
        run.IsModels.Should().BeTrue();
        run.CanProposeOriginals.Should().BeFalse();
        await page.CheckModelsCommand.ExecuteAsync(run);
        await page.ProposeOriginalsCommand.ExecuteAsync(page.History.Single());
        page.Status.Should().Contain("proposed for the Recycle Bin");
        page.History.Single().CanProposeOriginals.Should().BeFalse();
    }

    [Fact]
    public void The_App_Can_Build_The_Page()
    {
        using var host = TestAppHost.Build();
        host.Services.GetServices<IAgentPage>().OfType<RepairsPage>().Single().TitleKey.Should().Be("FM_Agent_Repairs_Title");
        host.Services.GetRequiredService<IRepairBroker>().Kinds().Should().Contain(k => k.Operation == RepairOperations.CopyVerified && k.IsOn);
    }
}
