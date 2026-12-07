using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Search inside files keeps itself current (plan B7, Z1).</summary>
public sealed class ContentAutoUpdaterTests : IDisposable
{
    private static readonly ContentAutoUpdateTimings Fast = new(
        TimeSpan.Zero, TimeSpan.FromMilliseconds(300), TimeSpan.FromSeconds(5), TimeSpan.FromHours(1), TimeSpan.FromMilliseconds(50));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-auto-" + Guid.NewGuid().ToString("N"));

    public ContentAutoUpdaterTests() => Directory.CreateDirectory(_root);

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
    public void An_Update_Waits_For_Changes_To_Settle_And_Never_Runs_On_Battery_Or_During_A_Build()
    {
        var t = new ContentAutoUpdateTimings(TimeSpan.Zero, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30), TimeSpan.FromSeconds(5));
        var now = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
        var built = now.AddMinutes(-1);

        ContentAutoUpdater.Due(now, null, now, built, false, false, t).Should().BeFalse("nothing changed");
        ContentAutoUpdater.Due(now, now.AddSeconds(-5), now.AddSeconds(-5), built, false, false, t).Should().BeFalse("still changing");
        ContentAutoUpdater.Due(now, now.AddSeconds(-30), now.AddSeconds(-21), built, false, false, t).Should().BeTrue("quiet for 20 s");
        ContentAutoUpdater.Due(now, now.AddMinutes(-3), now, built, false, false, t).Should().BeTrue("changes kept coming for over 2 min");
        ContentAutoUpdater.Due(now, null, now, now.AddMinutes(-31), false, false, t).Should().BeTrue("safety check every 30 min");
        ContentAutoUpdater.Due(now, now.AddMinutes(-3), now.AddMinutes(-3), built, true, false, t).Should().BeFalse("on battery");
        ContentAutoUpdater.Due(now, now.AddMinutes(-3), now.AddMinutes(-3), built, false, true, t).Should().BeFalse("a build is running");
    }

    [Fact]
    public void Changes_To_The_Index_Files_Themselves_Do_Not_Count()
    {
        var index = Path.Combine(_root, "content-index.bin");
        ContentAutoUpdater.Counts(index, index).Should().BeFalse();
        ContentAutoUpdater.Counts(Path.Combine(_root, "content-index.tmp"), index).Should().BeFalse();
        ContentAutoUpdater.Counts(Path.Combine(_root, "notes.txt"), index).Should().BeTrue();
        ContentAutoUpdater.Counts(string.Empty, index).Should().BeFalse();
    }

    [Fact]
    public async Task Disposing_Twice_At_Exit_Does_Not_Throw()
    {
        // The app registers it as itself and as a hosted service, so the container disposes it twice.
        var updater = new ContentAutoUpdater(Status(exists: true).Object, null, Fast, () => false);
        await updater.StartAsync(CancellationToken.None);
        await updater.StopAsync(CancellationToken.None);

        updater.Dispose();
        var again = () => updater.Dispose();

        again.Should().NotThrow();
    }

    [Fact]
    public async Task A_Saved_File_In_An_Indexed_Folder_Updates_The_Index_By_Itself()
    {
        var builds = new List<IReadOnlyList<string>>();
        var built = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var content = Status(exists: true);
        content.Setup(c => c.BuildAsync(It.IsAny<IReadOnlyList<string>>(), true, null, It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, bool, IProgress<ContentBuildProgress>?, CancellationToken>((f, _, _, _) =>
            {
                builds.Add(f);
                built.TrySetResult();
            })
            .ReturnsAsync(new ContentBuildResult(true, false, 1, 1, 0, 0, 0, 0, 0, 0.1, Array.Empty<string>(), null));

        using var updater = new ContentAutoUpdater(content.Object, null, Fast, () => false);
        await updater.StartAsync(CancellationToken.None);
        await Task.Delay(400); // watchers in place
        await File.WriteAllTextAsync(Path.Combine(_root, "minutes.txt"), "budget meeting");

        (await Task.WhenAny(built.Task, Task.Delay(10_000))).Should().Be(built.Task, "a change triggers an update");
        builds[0].Should().Equal(_root);
        updater.LastResult!.Read.Should().Be(1);
        await updater.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Nothing_Is_Built_Without_A_Content_Index_Or_On_Battery()
    {
        var none = Status(exists: false);
        using (var updater = new ContentAutoUpdater(none.Object, null, Fast, () => false))
        {
            await updater.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            await File.WriteAllTextAsync(Path.Combine(_root, "a.txt"), "x");
            await Task.Delay(800);
            await updater.StopAsync(CancellationToken.None);
        }

        var battery = Status(exists: true);
        using (var updater = new ContentAutoUpdater(battery.Object, null, Fast, () => true))
        {
            await updater.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            await File.WriteAllTextAsync(Path.Combine(_root, "b.txt"), "x");
            await Task.Delay(800);
            await updater.StopAsync(CancellationToken.None);
        }

        none.Verify(c => c.BuildAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<bool>(), It.IsAny<IProgress<ContentBuildProgress>?>(), It.IsAny<CancellationToken>()), Times.Never);
        battery.Verify(c => c.BuildAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<bool>(), It.IsAny<IProgress<ContentBuildProgress>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private Mock<IContentSearchService> Status(bool exists)
    {
        var content = new Mock<IContentSearchService>();
        content.SetupGet(c => c.IndexFilePath).Returns(Path.Combine(Path.GetTempPath(), "wfs-auto-index", "content-index.bin"));
        content.Setup(c => c.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(exists
                ? new ContentIndexStatus(true, new[] { _root }, 0, DateTime.Now, true, 0, 0, 0, null, Array.Empty<string>(), null)
                : ContentIndexStatus.None());
        return content;
    }
}
