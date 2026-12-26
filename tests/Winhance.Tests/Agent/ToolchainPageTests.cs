using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.Agent;
using Xunit;

namespace Winhance.Tests.Agent.Toolchain;

/// <summary>The Tools and builds page: what it says, and that only the user's own clicks decide or save anything.</summary>
public sealed class ToolchainPageTests : IDisposable
{
    private readonly ToolchainLab _lab = new();
    private string? _picked;

    public void Dispose() => _lab.Dispose();

    private async Task<ToolchainPageModel> Open()
    {
        var page = new ToolchainPageModel(_lab.Volumes, _lab.Checks(), _lab.Feedback, _lab.Setups) { Pick = (_, _) => _picked };
        await page.LoadCommand.ExecuteAsync(null);
        return page;
    }

    [Fact]
    public async Task The_Page_Tells_The_Gates_In_Words_And_Reads_Nothing_Before_It_Is_Asked()
    {
        _lab.UnityGame("Input", "Controls", "Camera", "Geometry", "!Physics", "GameLoop");
        _lab.Pin();
        var page = await Open();
        page.Project!.Id.Should().Be(_lab.Id);
        page.Gates.Should().BeEmpty();
        _lab.Evidence.Of(_lab.Id).Should().BeEmpty();

        await page.CheckCommand.ExecuteAsync(null);

        page.Decision.Should().Contain("Collision").And.Contain("Physics").And.NotContain("Camera");
        page.Gates.Single(g => g.Title == "Collision").State.Should().Be("Not tested");
        page.Gates.Single(g => g.Title == "Physics").State.Should().Be("Failed");
        page.Exports.First().State.Should().Be("Stop", "the pinned Unity is not installed");
        page.App.Should().StartWith("Not set up");
    }

    [Fact]
    public async Task Feedback_Waits_Until_The_User_Decides_And_Counts_For_What_Was_Checked()
    {
        _lab.UnityGame("Input", "Controls", "Camera", "Geometry", "Collision", "Physics", "GameLoop");
        _lab.Pin();
        var page = await Open();
        page.AddFeedbackCommand.Execute(null);
        page.Feedback.Should().BeEmpty("it says neither what nor about which part");

        _picked = @"C:\shots\menu.png";
        page.AddLinkCommand.Execute(null);
        page.NewFeedback = "Is the camera too close?";
        page.Parts.Single(p => p.Id == "camera").IsChosen = true;
        page.AddFeedbackCommand.Execute(null);
        page.Feedback.Single().Item.Links.Should().Equal(_picked);
        page.NewLinks.Should().BeEmpty();
        page.AcceptCommand.Execute(page.Feedback.Single());
        page.Feedback.Single().IsPending.Should().BeTrue("nothing was checked yet, so there is nothing to accept");

        await page.CheckCommand.ExecuteAsync(null);
        page.ContinueMeanwhileCommand.Execute(page.Feedback.Single());
        page.Feedback.Single().Should().Match<ToolchainFeedbackRow>(f => f.IsPending && !f.CanContinue && f.State.Contains("not an approval"));
        page.Decision.Should().Contain("not an approval");

        page.Feedback.Single().Note = "Two steps back";
        page.AskForChangesCommand.Execute(page.Feedback.Single());
        page.Decision.Should().Contain("Camera").And.NotContain("Physics");
        _lab.Feedback.Of(_lab.Id).Single().Note.Should().Be("Two steps back");

        _lab.Now += TimeSpan.FromMinutes(1);
        page.AcceptCommand.Execute(page.Feedback.Single());
        page.Decision.Should().Contain("not decided yet", "the other parts still wait");
        page.RemoveFeedbackCommand.Execute(page.Feedback.Single());
        page.Feedback.Should().BeEmpty();
    }

    [Fact]
    public async Task What_The_User_Chooses_Is_Saved_For_The_Drive_It_Is_On()
    {
        _lab.UnityGame();
        _lab.Write("Assets/rock.png", "rock");
        _lab.Pin();
        var page = await Open();
        await page.CheckCommand.ExecuteAsync(null);

        _picked = _lab.PathOf(@"game\out");
        page.ChooseExportFolderCommand.Execute(null);
        page.ExportTarget = "Web";
        page.Assets.Single().Source = "Painted by me";
        await page.SaveAssetCommand.ExecuteAsync(page.Assets.Single());

        var setup = _lab.Setups.Of(_lab.Id);
        setup.ExportVolumeId.Should().Be(_lab.Volumes.VolumeIdOf(_picked));
        setup.ExportFolder.Should().Be(_picked[3..]);
        setup.ExportTarget.Should().Be("Web");
        setup.Assets.Single().Should().Match<AssetNote>(n => n.Source == "Painted by me" && n.Fingerprint != null);
        page.ExportFolder.Should().Contain("Media A");

        _picked = @"\\server\share";
        page.ChooseExportFolderCommand.Execute(null);
        _lab.Setups.Of(_lab.Id).ExportFolder.Should().Be(setup.ExportFolder, "a network folder has no drive to recognise");
        File.Exists(Path.Combine(_lab.Project, "out")).Should().BeFalse();
    }

    [Fact]
    public async Task A_Project_Whose_Drive_Is_Away_Is_Said_And_Not_Guessed()
    {
        _lab.UnityGame();
        _lab.Pin();
        var page = await Open();
        _lab.Drives(ToolchainLab.Drive(ToolchainLab.Home, "bbbb", "Media B"));

        await page.CheckCommand.ExecuteAsync(null);

        page.Status.Should().Contain("Media A").And.Contain("not connected");
        page.Gates.Should().BeEmpty();
    }
}
