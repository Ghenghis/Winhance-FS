using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;
using Winhance.WPF.Features.Common.ViewModels;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>Plan C12: notices only for work that matters, only when the user may have looked away, one switch per kind.</summary>
public sealed class NoticeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-notice-" + Guid.NewGuid().ToString("N")[..10]);

    public NoticeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private static Notice Built(double seconds) =>
        new(NoticeKind.SearchIndexBuilt, "Search index built", "1,234 items in C:\\", TimeSpan.FromSeconds(seconds));

    [Fact]
    public void A_Notice_Log_That_Cannot_Be_Read_Does_Not_Stop_The_Notice_And_Keeps_Its_History()
    {
        var file = Path.Combine(_dir, "notice-log.json");
        new NoticeLog(file).Add(Built(60)).Should().BeTrue();
        var before = File.ReadAllText(file);
        var log = new NoticeLog(file);
        var service = new NoticeService(Path.Combine(_dir, "n.json"), log);
        var shown = new List<Notice>();
        service.Posted += (_, n) => shown.Add(n);

        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            service.Post(Built(61)); // the first post after a restart, the file locked by a backup or scanner
        }

        shown.Should().ContainSingle("delivery does not depend on the history file");
        File.ReadAllText(file).Should().Be(before, "the history is not overwritten while it could not be read");

        log.Add(Built(62)).Should().BeTrue();
        new NoticeLog(file).Between(DateTime.MinValue, DateTime.MaxValue).Should().HaveCount(3, "the waiting notice was kept");
    }

    [Fact]
    public void Every_Kind_Is_On_Until_Turned_Off_And_The_Choice_Is_Remembered()
    {
        var file = Path.Combine(_dir, "notices.json");
        var service = new NoticeService(file);
        service.Kinds.Should().Contain(new[] { NoticeKind.SearchIndexBuilt, NoticeKind.ContentIndexBuilt, NoticeKind.CleanFinished, NoticeKind.FilesRecovered });
        service.Kinds.Should().OnlyContain(k => service.IsEnabled(k));

        var posted = new List<Notice>();
        service.Posted += (_, n) => posted.Add(n);
        service.Post(Built(30));
        service.SetEnabled(NoticeKind.SearchIndexBuilt, false);
        service.Post(Built(30));
        posted.Should().HaveCount(1, "a kind turned off is not posted");

        new NoticeService(file).IsEnabled(NoticeKind.SearchIndexBuilt).Should().BeFalse("the choice is saved");
        new NoticeService(file).IsEnabled(NoticeKind.CleanFinished).Should().BeTrue();

        File.WriteAllText(file, "{ not json");
        new NoticeService(file).IsEnabled(NoticeKind.SearchIndexBuilt).Should().BeTrue("a damaged file turns every kind on again");
        INoticeService.TitleOf(NoticeKind.FilesRecovered).Should().Be("Deleted files recovered");
    }

    [Fact]
    public async Task A_Notice_Shows_Only_When_The_User_May_Have_Looked_Away()
    {
        var service = new NoticeService(Path.Combine(_dir, "n.json"));
        var flashes = 0;
        var active = true;
        var bar = new NoticeBarViewModel(service, a => a())
        {
            AppIsActive = () => active,
            FlashTaskbar = () => flashes++,
            ShowFor = TimeSpan.FromMilliseconds(50),
        };

        service.Post(Built(2));
        bar.IsVisible.Should().BeFalse("short work watched on screen needs no notice");

        service.Post(Built(45));
        bar.IsVisible.Should().BeTrue("long work gets one even when watched");
        bar.Title.Should().Be("Search index built");
        flashes.Should().Be(0);
        for (var i = 0; i < 50 && bar.IsVisible; i++)
        {
            await Task.Delay(20);
        }

        bar.IsVisible.Should().BeFalse("seen on screen, it goes away by itself");

        active = false;
        service.Post(Built(1));
        bar.IsVisible.Should().BeTrue("Winhance was in the background");
        flashes.Should().Be(1, "the taskbar button flashes instead of a pop-up");
        await Task.Delay(150);
        bar.IsVisible.Should().BeTrue("unseen, it waits for the user");

        bar.HasOpenTarget.Should().BeFalse();
        bar.TurnOffCommand.Execute(null);
        bar.IsVisible.Should().BeFalse();
        service.IsEnabled(NoticeKind.SearchIndexBuilt).Should().BeFalse("Don't show these turns the kind off");
    }

    [Fact]
    public void Settings_List_Every_Kind_With_Its_Switch()
    {
        var service = new NoticeService(Path.Combine(_dir, "s.json"));
        var rows = service.Kinds.Select(k => new NoticeSettingRow(service, k)).ToList();
        rows.Select(r => r.Title).Should().Contain("Clean-up finished");
        rows.Should().OnlyContain(r => r.IsEnabled && r.Description.Length > 0);
        rows.Single(r => r.Kind == NoticeKind.CleanFinished).IsEnabled = false;
        service.IsEnabled(NoticeKind.CleanFinished).Should().BeFalse();
    }

    [Fact]
    public async Task Building_The_Inside_Files_Index_Posts_A_Notice()
    {
        var service = new Mock<IContentSearchService>();
        service.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ContentIndexStatus.None());
        service.Setup(s => s.BuildAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<bool>(), It.IsAny<IProgress<ContentBuildProgress>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentBuildResult(true, false, 120, 20, 100, 3, 2, 5, 4, 2.4, Array.Empty<string>(), null));
        var posted = new List<Notice>();
        var vm = new ContentSearchViewModel(service.Object) { Notify = posted.Add };
        vm.Folders.Add(_dir);
        await vm.BuildAsync();
        posted.Should().ContainSingle().Which.Kind.Should().Be(NoticeKind.ContentIndexBuilt);
        posted[0].Message.Should().StartWith("Indexed 120 files");
    }
}
