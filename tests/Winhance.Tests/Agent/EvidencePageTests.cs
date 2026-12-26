using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Evidence;

/// <summary>The page "Evidence and jobs" on the real services of a made-up PC.</summary>
public sealed class EvidencePageTests : IDisposable
{
    private readonly EvidencePc _pc = new();

    private EvidenceViewModel Page() => new(new EvidenceServices(_pc.Volumes, _pc.Jobs, _pc.Store, _pc.Checks, _pc.Budget, _pc.Handoffs, _pc.Exchange, _pc.Hermes, _pc.Releases));

    public void Dispose() => _pc.Dispose();

    [Fact]
    public async Task Jobs_Are_Shown_With_Progress_And_Can_Be_Stopped()
    {
        var ticket = _pc.Jobs.Start("project_inventory", "x", async (progress, cancel) =>
        {
            progress.Report(40, 100, "files");
            await Task.Delay(Timeout.Infinite, cancel);
            return new object();
        });
        var page = Page();
        await EvidencePc.Until(() => _pc.Jobs.Status(ticket.JobId)!.Completed == 40);
        await page.RefreshCommand.ExecuteAsync(null);

        var row = page.Jobs.Should().ContainSingle().Subject;
        row.Title.Should().Be("Project inventory");
        row.Percent.Should().Be(40);
        row.IsRunning.Should().BeTrue();
        row.Detail.Should().Contain("40 of 100 files").And.Contain("waited for by 1");
        await page.StopJobCommand.ExecuteAsync(row);
        await EvidencePc.EndOf(_pc.Jobs, ticket.JobId);
        await page.RefreshJobsAsync();
        page.Jobs.Single().Should().BeSameAs(row, "the row stays, and with it the keyboard focus");
        row.State.Should().Be("Stopped");
        page.HasRunningJobs.Should().BeFalse();
    }

    [Fact]
    public async Task Results_Say_Why_They_Are_Out_Of_Date_And_The_Release_What_It_Lacks()
    {
        var page = Page();
        await page.RefreshCommand.ExecuteAsync(null);
        page.HasProject.Should().BeFalse();
        page.Coordination.Should().StartWith("Pin a project");

        var game = _pc.Game();
        await _pc.Passes(game, "physics-tests", "file:Assets/Physics/Collider.cs");
        await _pc.Passes(game, "input-tests", "file:Assets/Physics/Player.cs");
        _pc.Write("Harbor Game", @"Assets\Physics\Collider.cs", "changed");
        await page.RefreshCommand.ExecuteAsync(null);

        page.Project!.Id.Should().Be(game.Id);
        var rows = page.Receipts.ToDictionary(r => r.CheckId);
        rows["physics-tests"].Decision.Should().Be("Run it again");
        rows["physics-tests"].Reason.Should().Contain("Assets/Physics/Collider.cs");
        rows["input-tests"].Decision.Should().Be("Still holds");
        page.Blockers.Should().Contain("Going back to the version before was never tried for this project.");

        page.Version = "2.4.0";
        page.Rollback = "Install 2.3.2";
        await page.RefreshCommand.ExecuteAsync(null);
        page.Version.Should().Be("2.4.0", "typed text is not lost");
        await page.SaveReleaseCommand.ExecuteAsync(null);
        _pc.Releases.Draft(game.Id).Rollback.Should().Be("Install 2.3.2");
        await page.DrillPassedCommand.ExecuteAsync(null);
        page.Blockers.Should().NotContain("Going back to the version before was never tried for this project.");
        page.ReleaseState.Should().StartWith("Not ready.");
    }

    [Fact]
    public async Task A_Handoff_Is_Previewed_Exported_Read_And_Tied()
    {
        var game = _pc.Game();
        await _pc.Passes(game, "physics-tests", "file:Assets/Physics/Collider.cs");
        var share = Path.Combine(_pc.Root, "share");
        Directory.CreateDirectory(share);
        var page = Page();
        page.PickFolder = _ => share;
        await page.RefreshCommand.ExecuteAsync(null);

        await page.PreviewHandoffCommand.ExecuteAsync(null);
        page.Preview.Should().Contain("Harbor Game").And.Contain("absolutePaths");
        Directory.GetFiles(share).Should().BeEmpty("a preview writes nothing");
        await page.ExportHandoffCommand.ExecuteAsync(null);
        await page.ImportHandoffsCommand.ExecuteAsync(null);

        var row = page.Received.Should().ContainSingle().Subject;
        row.IsSuggestion.Should().BeTrue("the project is recognised, but only proposed");
        row.BoundTo!.Id.Should().Be(game.Id);
        await page.BindCommand.ExecuteAsync(row);
        row = page.Received.Single();
        row.IsBound.Should().BeTrue();
        await page.CompareHandoffCommand.ExecuteAsync(row);
        row.Comparison.Should().Contain("same contents as here");
        await page.ForgetHandoffCommand.ExecuteAsync(row);
        page.Received.Should().BeEmpty();
    }

    [Fact]
    public async Task The_Reading_Limit_Is_Checked_Before_It_Is_Saved()
    {
        var page = Page();
        await page.RefreshCommand.ExecuteAsync(null);
        page.ExternalLimit = "fast";
        await page.SaveLimitsCommand.ExecuteAsync(null);
        _pc.Budget.Limits.External.Should().BeNull();
        page.Status.Should().StartWith("A limit is a whole number");

        page.ExternalLimit = "80";
        page.PauseForBuilds = false;
        await page.SaveLimitsCommand.ExecuteAsync(null);
        _pc.Budget.Limits.Should().Be(new ReadingLimits(80) { PauseForBuilds = false });
    }
}
