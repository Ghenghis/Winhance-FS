using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>2.0 (plan C11): the user always knows what runs in the background, and can pause it.</summary>
public sealed class BackgroundWorkTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-bg-" + Guid.NewGuid().ToString("N"));

    public BackgroundWorkTests()
    {
        Directory.CreateDirectory(_root);
        BackgroundStatusViewModel.AnimationsOn = () => true;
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

    [Fact]
    public void Jobs_Are_Listed_While_They_Run_With_Their_Progress()
    {
        var work = new BackgroundWork();
        var changes = 0;
        work.Changed += (_, _) => changes++;

        using (var job = work.Begin("Updating the inside-files index"))
        {
            job.Report(0.25, "100 of 400 files");
            work.Running.Should().ContainSingle().Which.Should().Match<BackgroundJob>(j =>
                j.Title == "Updating the inside-files index" && j.Progress == 0.25 && j.Detail == "100 of 400 files");
            job.Report(7);
            work.Running[0].Progress.Should().Be(1, "progress is kept between 0 and 1");
        }

        work.Running.Should().BeEmpty();
        changes.Should().Be(4, "begin, two reports, end");
    }

    [Fact]
    public async Task Pause_Stops_Running_Jobs_And_Holds_New_Ones_Until_Resume()
    {
        var work = new BackgroundWork();
        using var running = work.Begin("Rebuilding");
        work.WaitWhilePausedAsync().IsCompleted.Should().BeTrue();

        work.Pause();

        running.Paused.IsCancellationRequested.Should().BeTrue("a running job is told to stop");
        work.IsPaused.Should().BeTrue();
        var held = work.WaitWhilePausedAsync();
        await Task.Delay(50);
        held.IsCompleted.Should().BeFalse();
        work.Resume();
        await held.WaitAsync(TimeSpan.FromSeconds(5));
        using var next = work.Begin("Updating");
        next.Paused.IsCancellationRequested.Should().BeFalse("a job started after Resume runs");
    }

    [Fact]
    public async Task A_Resume_Before_The_Pause_Token_Is_Cancelled_Still_Ends_The_Pause()
    {
        var work = new BackgroundWork();
        using var running = work.Begin("Rebuilding");
        var once = true;
        work.BeforeCancel = () =>
        {
            if (once)
            {
                once = false;
                work.Resume(); // on another thread, between the pause choosing its token and cancelling it
            }
        };

        work.Hold("game.exe");

        running.Paused.IsCancellationRequested.Should().BeTrue("jobs of that pause are still told to stop");
        work.IsPaused.Should().BeFalse("both causes are clear");
        await work.WaitWhilePausedAsync().WaitAsync(TimeSpan.FromSeconds(5));
        using var next = work.Begin("Updating");
        next.Paused.IsCancellationRequested.Should().BeFalse();
    }

    [Fact]
    public void The_Strip_Says_What_Runs_And_Pauses_It()
    {
        var work = new BackgroundWork();
        var vm = new BackgroundStatusViewModel(work, a => a());
        vm.IsVisible.Should().BeFalse("nothing runs");

        var first = work.Begin("Updating the inside-files index");
        first.Report(0.5, "200 of 400 files");
        (vm.IsVisible, vm.Title, vm.Detail, vm.Progress, vm.IsIndeterminate, vm.IsSpinning).Should()
            .Be((true, "Updating the inside-files index", "200 of 400 files", 50.0, false, true));
        using var second = work.Begin("Rebuilding the search index");
        vm.Title.Should().Be("Updating the inside-files index (+1 more)");
        second.Report(null);
        vm.IsIndeterminate.Should().BeFalse("the first job's progress is shown");

        vm.TogglePauseCommand.Execute(null);
        work.IsPaused.Should().BeTrue();
        (vm.PauseLabel, vm.Detail, vm.IsSpinning).Should().Be(("Resume", "pausing...", false));
        first.Dispose();
        second.Dispose();
        (vm.IsVisible, vm.Title).Should().Be((true, "Background work paused"), "a pause stays visible so it is not forgotten");

        vm.TogglePauseCommand.Execute(null);
        (work.IsPaused, vm.IsVisible, vm.PauseLabel).Should().Be((false, false, "Pause"));
    }

    [Fact]
    public async Task An_Automatic_Content_Update_Shows_In_The_Strip_And_Pause_Stops_It()
    {
        var work = new BackgroundWork();
        var content = new Mock<IContentSearchService>();
        content.SetupGet(c => c.IndexFilePath).Returns(Path.Combine(Path.GetTempPath(), "wfs-bg-index", "content-index.bin"));
        content.Setup(c => c.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentIndexStatus(true, new[] { _root }, 0, DateTime.Now, true, 0, 0, 0, null, Array.Empty<string>(), null));
        var started = new TaskCompletionSource();
        content.Setup(c => c.BuildAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<bool>(), It.IsAny<IProgress<ContentBuildProgress>?>(), It.IsAny<CancellationToken>()))
            .Returns(async (IReadOnlyList<string> _, bool _, IProgress<ContentBuildProgress>? progress, CancellationToken ct) =>
            {
                progress!.Report(new ContentBuildProgress(1, 10, 4));
                started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                }

                return new ContentBuildResult(false, true, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), "Cancelled");
            });
        var timings = new ContentAutoUpdateTimings(TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(50));
        using var updater = new ContentAutoUpdater(content.Object, null, timings, () => false, work);

        await updater.StartAsync(CancellationToken.None);
        await Task.Delay(600);
        started.Task.IsCompleted.Should().BeFalse("nothing starts by itself before the main window is shown");
        work.MarkAppShown();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        work.Running.Should().ContainSingle().Which.Should().Match<BackgroundJob>(j =>
            j.Title == "Updating the inside-files index" && j.Progress == 0.4 && j.Detail == "4 of 10 files");

        work.Pause();
        var gone = await WaitAsync(() => work.Running.Count == 0);
        gone.Should().BeTrue("Pause stops the update");
        var builds = content.Invocations.Count;
        await Task.Delay(500);
        content.Invocations.Count.Should().Be(builds, "nothing new starts while paused");
        await updater.StopAsync(CancellationToken.None);
    }

    private static async Task<bool> WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++)
        {
            await Task.Delay(50);
        }

        return done();
    }
}
