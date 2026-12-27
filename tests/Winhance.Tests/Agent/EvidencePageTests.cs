using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Evidence;

/// <summary>The page "Evidence and jobs" on the real services of a made-up PC.</summary>
public sealed class EvidencePageTests : IDisposable
{
    private readonly EvidencePc _pc = new();

    private EvidenceViewModel Page(IEvidenceChecks? checks = null, IReleaseBundles? releases = null) =>
        new(new EvidenceServices(_pc.Volumes, _pc.Jobs, _pc.Store, checks ?? _pc.Checks, _pc.Budget, _pc.Handoffs, _pc.Exchange, _pc.Hermes, releases ?? _pc.Releases));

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
    public async Task What_Is_Saved_For_A_Project_Is_Never_What_Was_Written_For_Another()
    {
        var (a, b) = (_pc.Game(), _pc.Game("Second Game"));
        await _pc.Passes(b, "b-tests", "file:README.md");
        var (forA, forB) = (new ReleaseDraft(a.Id, "1.0.0", "A-1: a-tests", "none", "none", "A rollback"), new ReleaseDraft(b.Id, "7.0.0", "B-1: b-tests", "none", "none", "B rollback"));
        _pc.Releases.Save(forA, signOff: false);
        _pc.Releases.Save(forB, signOff: false);
        var comparing = new TaskCompletionSource();
        var checks = new Mock<IEvidenceChecks>();
        checks.Setup(c => c.Cost(It.IsAny<string>(), It.IsAny<string>())).Returns(new EvidenceCost(1, 1));
        checks.Setup(c => c.LookAsync(b.Id, It.IsAny<string>(), It.IsAny<ReadPriority>(), It.IsAny<IAgentJobProgress?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await comparing.Task;
                throw new DirectoryNotFoundException("The drive is gone.");
            });
        var page = Page(checks.Object);
        await page.RefreshCommand.ExecuteAsync(null);
        page.Project = page.Projects.Single(p => p.Id == a.Id);
        await EvidencePc.Until(() => !page.IsBusy);
        (page.Version, page.HasDraft).Should().Be(("1.0.0", true));
        page.Blockers.Should().NotBeEmpty();

        // The results of the second project are being compared, and that takes long.
        page.Project = page.Projects.Single(p => p.Id == b.Id);
        page.Blockers.Should().BeEmpty("they were those of the first project");
        await EvidencePc.Until(() => page.HasDraft);
        (page.Version, page.Rollback).Should().Be(("7.0.0", "B rollback"));
        page.Limitations = "Not tried on ARM64";
        var saving = page.SaveReleaseCommand.ExecuteAsync(null);
        await EvidencePc.Until(() => _pc.Releases.Draft(b.Id).Limitations == "Not tried on ARM64");
        _pc.Releases.Draft(b.Id).Should().Be(forB with { Limitations = "Not tried on ARM64" });

        // And then its drive goes away.
        await saving;
        comparing.SetResult();
        await EvidencePc.Until(() => !page.IsBusy);
        page.ReleaseState.Should().StartWith("The results could not be compared");
        await page.SignOffCommand.ExecuteAsync(null);
        _pc.Releases.Draft(b.Id).Should().Match<ReleaseDraft>(d => d.Version == "7.0.0" && d.Features == "B-1: b-tests" && d.SignedScope != null);
        _pc.Releases.Draft(a.Id).Should().Be(forA);
    }

    [Fact]
    public async Task Nothing_Can_Be_Saved_Before_The_Release_Of_The_Chosen_Project_Is_Read()
    {
        var (a, b) = (_pc.Game(), _pc.Game("Second Game"));
        using var read = new ManualResetEventSlim();
        var releases = new Mock<IReleaseBundles>();
        releases.Setup(r => r.Draft(a.Id)).Returns(new ReleaseDraft(a.Id, "1.0.0"));
        releases.Setup(r => r.Draft(b.Id)).Returns(() =>
        {
            read.Wait();
            return new ReleaseDraft(b.Id, "7.0.0");
        });
        var page = Page(releases: releases.Object);
        page.SignOffCommand.CanExecute(null).Should().BeFalse();
        await page.RefreshCommand.ExecuteAsync(null);
        page.Project = page.Projects.Single(p => p.Id == a.Id);
        await EvidencePc.Until(() => !page.IsBusy);
        page.DrillNotes = "Went back to 0.9";
        var commands = new[] { page.SaveReleaseCommand, page.SignOffCommand, page.DrillPassedCommand, page.DrillFailedCommand };
        commands.Should().OnlyContain(c => c.CanExecute(null));

        page.Project = page.Projects.Single(p => p.Id == b.Id);
        (page.Version, page.DrillNotes).Should().Be((string.Empty, string.Empty));
        foreach (var command in commands)
        {
            command.CanExecute(null).Should().BeFalse();
            await command.ExecuteAsync(null);
        }

        releases.Verify(r => r.Save(It.IsAny<ReleaseDraft>(), It.IsAny<bool>()), Times.Never);
        releases.Verify(r => r.RecordDrill(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<string>()), Times.Never);
        read.Set();
        await EvidencePc.Until(() => page.HasDraft);
        page.Version.Should().Be("7.0.0");
        commands.Should().OnlyContain(c => c.CanExecute(null));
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
        page.Preview.Should().Contain("Harbor Game").And.Contain("folders of this PC");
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
