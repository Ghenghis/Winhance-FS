using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// 1.9.0: live index updates. The journal itself needs Administrator rights and a whole NTFS drive, so these tests
/// cover what a normal test run can: the updater starts and stops, says why a scanned folder is not live, saves in
/// format 2 and the index file header is read for reloads. The change application is tested in the engine.
/// </summary>
[Collection("NexusEngine")]
public sealed class LiveIndexTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-live-" + Guid.NewGuid().ToString("N"));

    public LiveIndexTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data"));
        File.WriteAllText(Path.Combine(_root, "data", "a.txt"), "a");
    }

    private string IndexFile => Path.Combine(_root, "index", "search-index.bin");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Live_Updates_Start_Report_Each_Root_And_Stop()
    {
        var service = new NexusIndexerService(null, IndexFile);
        service.IsAvailable.Should().BeTrue(service.UnavailableReason);
        var changes = 0;
        service.LiveStatusChanged += (_, _) => changes++;
        var info = await service.BuildIndexAsync(new[] { Path.Combine(_root, "data") });

        var status = await service.StartLiveUpdatesAsync();

        status.Running.Should().BeTrue();
        var root = status.Roots.Should().ContainSingle().Which;
        root.Live.Should().BeFalse("a scanned folder has no change journal");
        root.Reason.Should().Contain("NTFS drive");
        service.GetLiveStatus().Running.Should().BeTrue();
        FastSearchViewModel.DescribeLive(status).Should().StartWith("Not kept up to date automatically").And.Contain("NTFS drive");

        service.StopLiveUpdates();
        service.GetLiveStatus().Running.Should().BeFalse();
        changes.Should().Be(2);

        // The saved file is the compact format 3 (plan H6) and its header carries the build identity used to spot
        // newer builds.
        File.ReadAllBytes(IndexFile)[..8].Should().Equal("WFSIDX03"u8.ToArray());
        NexusIndexerService.ReadBuildId(IndexFile).Should().MatchRegex("^[0-9a-f]{16}$");
        NexusIndexerService.ReadBuildId(Path.Combine(_root, "nothing.bin")).Should().BeNull();
        File.WriteAllBytes(Path.Combine(_root, "junk.bin"), "WFSIDX02 too short"u8.ToArray());
        NexusIndexerService.ReadBuildId(Path.Combine(_root, "junk.bin")).Should().BeNull("a damaged header is not a build");
        (await service.LoadSavedIndexAsync())!.Files.Should().Be(1, "saved files load again");
    }

    [Fact]
    public void The_Search_Tab_Says_Which_Drives_Are_Live_And_Why_Others_Are_Not()
    {
        var status = new NexusLiveStatus(
            true,
            new[] { new NexusLiveRoot(@"C:\", true, null), new NexusLiveRoot(@"D:\Data", false, "live updates need a whole NTFS drive") },
            3,
            DateTime.UtcNow,
            null,
            null);

        FastSearchViewModel.DescribeLive(status).Should().Be(@"Kept up to date as files change: C:\ · not D:\Data (live updates need a whole NTFS drive)");
        FastSearchViewModel.DescribeLive(NexusLiveStatus.Off).Should().BeEmpty();
    }

    [Fact]
    public async Task The_App_Never_Reloads_Its_Own_Build_But_Does_Reload_Another()
    {
        var mine = new NexusIndexerService(null, IndexFile);
        await mine.BuildIndexAsync(new[] { Path.Combine(_root, "data") });
        mine.IsOtherBuildSaved().Should().BeFalse("the file holds this app's own build");

        // Another program builds (same second is fine: builds have their own id) and saves over the file.
        var otherFile = Path.Combine(_root, "other", "search-index.bin");
        var other = new NexusIndexerService(null, otherFile);
        await other.BuildIndexAsync(new[] { Path.Combine(_root, "data") });
        File.Copy(otherFile, IndexFile, overwrite: true);

        mine.IsOtherBuildSaved().Should().BeTrue();
        other.IsOtherBuildSaved().Should().BeFalse();
    }

    [Fact]
    public async Task The_Watcher_Ignores_Its_Own_Checkpoints_And_Reloads_Another_Build_From_The_Same_Second()
    {
        var mine = new NexusIndexerService(null, IndexFile);
        await mine.BuildIndexAsync(new[] { Path.Combine(_root, "data") });
        await mine.StartLiveUpdatesAsync(); // starts the index-file watcher
        var reloads = 0;
        mine.IndexChanged += (_, _) => Interlocked.Increment(ref reloads);
        try
        {
            // Our own checkpoint: the same build written again.
            var own = File.ReadAllBytes(IndexFile);
            File.WriteAllBytes(IndexFile, own);
            await Task.Delay(3000);
            reloads.Should().Be(0, "a save of this build is never reloaded");

            // Another program's build, given exactly the same build time as ours: only the build id differs.
            var otherFile = Path.Combine(_root, "other", "search-index.bin");
            await new NexusIndexerService(null, otherFile).BuildIndexAsync(new[] { Path.Combine(_root, "data") });
            var other = File.ReadAllBytes(otherFile);
            Array.Copy(own, 8, other, 8, 8); // same "built" seconds
            BitConverter.ToInt64(other, 8).Should().Be(BitConverter.ToInt64(own, 8));
            BitConverter.ToUInt64(other, 24).Should().NotBe(BitConverter.ToUInt64(own, 24));
            // Edited by hand, so without its checksum footer (a file saved before 2.0's self-check, still read).
            File.WriteAllBytes(IndexFile, other[..^16]);

            for (var n = 0; n < 50 && Volatile.Read(ref reloads) == 0; n++)
            {
                await Task.Delay(200);
            }

            reloads.Should().Be(1, "a different build from the same second is loaded");
            mine.IsOtherBuildSaved().Should().BeFalse("what is loaded is now the saved build");
        }
        finally
        {
            mine.StopLiveUpdates();
        }
    }

    [Fact]
    public void A_Drive_Whose_Journal_Moved_On_Is_Built_Again_With_All_Roots()
    {
        var index = new NexusIndexInfo(10, 8, 2, DateTime.UtcNow, 5, new[]
        {
            new NexusRootInfo(@"C:\", "mft", 8, null),
            new NexusRootInfo(@"D:\Data", "scan", 2, null),
        });
        var behind = new NexusLiveStatus(true, new[]
        {
            new NexusLiveRoot(@"C:\", false, "the drive's change journal can no longer be read from where the index left off: rebuild the index to turn live updates on again", NeedsRebuild: true),
            new NexusLiveRoot(@"D:\Data", false, "live updates need a whole NTFS drive"),
        }, 0, null, null, null);

        NexusIndexerService.RootsToCatchUp(behind, index).Should().Equal(@"C:\", @"D:\Data");
        NexusIndexerService.RootsToCatchUp(behind with { Running = false }, index).Should().BeEmpty("live updates were stopped");
        NexusIndexerService.RootsToCatchUp(behind, null).Should().BeEmpty("there is no index to rebuild");
        var scanOnly = behind with { Roots = new[] { behind.Roots[1] } };
        NexusIndexerService.RootsToCatchUp(scanOnly, index).Should().BeEmpty("a folder that is not live for another reason is not rebuilt");

        FastSearchViewModel.DescribeLive(behind).Should()
            .Contain("being built again in the background").And.NotContain("rebuild the index");
    }
}
