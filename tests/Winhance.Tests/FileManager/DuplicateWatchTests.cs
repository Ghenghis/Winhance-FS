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
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>2.1 (plan Z6): new downloads that are byte-for-byte copies of files already on the PC are listed, never removed.</summary>
public sealed class DuplicateWatchTests : IDisposable
{
    private static readonly DuplicateWatchTimings Timings = new(
        TimeSpan.Zero, TimeSpan.FromSeconds(3), TimeSpan.FromMilliseconds(50), TimeSpan.FromHours(6), TimeSpan.FromHours(1));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-dupwatch-" + Guid.NewGuid().ToString("N"));
    private readonly string _downloads;
    private readonly string _elsewhere;
    private readonly string _listFile;
    private readonly DuplicateFinderService _finder = new(Mock.Of<ILogService>());

    public DuplicateWatchTests()
    {
        _downloads = Directory.CreateDirectory(Path.Combine(_root, "Downloads")).FullName;
        _elsewhere = Directory.CreateDirectory(Path.Combine(_root, "Documents")).FullName;
        _listFile = Path.Combine(_root, "state", "duplicate-downloads.json");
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
    public void A_New_File_Is_Checked_Only_Once_It_Has_Settled()
    {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var askedBusy = false;
        bool Busy()
        {
            askedBusy = true;
            return false;
        }

        DuplicateWatchService.Decide(t0.AddSeconds(1), t0, t0, 100, 100, Busy, Timings).Should().Be(SettleState.Wait, "changed a second ago");
        askedBusy.Should().BeFalse("whether it is open is asked only once it is quiet");
        DuplicateWatchService.Decide(t0.AddSeconds(4), t0, t0, 100, 200, Busy, Timings).Should().Be(SettleState.Wait, "it grew since last seen");
        DuplicateWatchService.Decide(t0.AddSeconds(4), t0, t0, 100, 100, () => true, Timings).Should().Be(SettleState.Wait, "still open for writing");
        DuplicateWatchService.Decide(t0.AddSeconds(4), t0, t0, 100, 100, Busy, Timings).Should().Be(SettleState.Ready);
        DuplicateWatchService.Decide(t0.AddSeconds(4), t0, t0, 100, null, Busy, Timings).Should().Be(SettleState.Drop, "it is gone");
        DuplicateWatchService.Decide(t0.AddHours(7), t0, t0.AddHours(7), 100, 100, () => true, Timings).Should().Be(SettleState.Drop, "never settled: forgotten");
    }

    [Theory]
    [InlineData("Unconfirmed 123456.crdownload", true)]
    [InlineData("setup.exe.part", true)]
    [InlineData("movie.mkv.partial", true)]
    [InlineData("big.iso.opdownload", true)]
    [InlineData("tmp4F2A.tmp", true)]
    [InlineData("~$report.docx", true)]
    [InlineData("desktop.ini", true)]
    [InlineData("photo.jpg.sb-1a2b3c4d-XyZ", true)]
    [InlineData("report.pdf", false)]
    [InlineData("report..pdf", false)]
    [InlineData("setup.exe", false)]
    public void Partial_Downloads_And_Temporary_Files_Are_Never_Checked(string name, bool ignored)
    {
        DuplicateWatchService.Ignored(Path.Combine(_downloads, name)).Should().Be(ignored);
    }

    [Fact]
    public async Task Only_Files_With_Exactly_The_Same_Bytes_Count_As_Copies()
    {
        // 300 KB: larger than the two 64 KB samples of the quick hash, so a change in the middle passes the hash.
        var bytes = Pattern(300 * 1024, 7);
        var download = Write(Path.Combine(_downloads, "report..pdf"), bytes);
        var copy = Write(Path.Combine(_elsewhere, "report.pdf"), bytes);
        var middle = (byte[])bytes.Clone();
        middle[150 * 1024] ^= 0xFF;
        var sameSizeDifferent = Write(Path.Combine(_elsewhere, "almost.pdf"), middle);
        var otherSize = Write(Path.Combine(_elsewhere, "longer.pdf"), bytes.Concat(new byte[] { 1 }).ToArray());
        var partial = Write(Path.Combine(_elsewhere, "report.pdf.crdownload"), bytes);
        var gone = Path.Combine(_elsewhere, "gone.pdf");

        var copies = await DuplicateWatchService.FindCopiesAsync(
            download, bytes.Length, new[] { download, sameSizeDifferent, otherSize, partial, gone, copy, copy }, _finder, 50, 5, CancellationToken.None);

        copies.Should().Equal(copy);
    }

    [Fact]
    public async Task The_Number_Of_Files_Read_Per_Download_Is_Capped()
    {
        var bytes = Pattern(8 * 1024, 3);
        var download = Write(Path.Combine(_downloads, "a.bin"), bytes);
        var candidates = Enumerable.Range(0, 4).Select(i => Write(Path.Combine(_elsewhere, $"c{i}.bin"), bytes)).ToList();

        (await DuplicateWatchService.FindCopiesAsync(download, bytes.Length, candidates, _finder, 2, 5, CancellationToken.None))
            .Should().HaveCount(2, "only two files may be read");
        (await DuplicateWatchService.FindCopiesAsync(download, bytes.Length, candidates, _finder, 50, 3, CancellationToken.None))
            .Should().HaveCount(3, "the search stops after three copies");
    }

    [Fact]
    public async Task A_Copy_Is_Listed_With_One_Notice_And_Never_Noticed_Twice()
    {
        var bytes = Pattern(64 * 1024, 11);
        var copy = Write(Path.Combine(_elsewhere, "manual.pdf"), bytes);
        var download = Write(Path.Combine(_downloads, "manual (1).pdf"), bytes);
        var notices = new List<Notice>();
        var asked = new List<long>();
        var service = Service(notices, asked, copy);

        var found = await service.CheckFileAsync(download, CancellationToken.None);

        found.Should().NotBeNull();
        found!.Copies.Should().Equal(copy);
        asked.Should().Equal(bytes.Length);
        notices.Should().ContainSingle();
        notices[0].Kind.Should().Be(NoticeKind.DuplicateDownload);
        notices[0].OpenPath.Should().Be(copy, "the notice opens the existing copy");
        notices[0].Message.Should().Contain(copy).And.Contain("manual (1).pdf");
        notices[0].Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(10), "nobody watched this work, so the notice bar must show it");
        service.GetFound().Select(f => f.Path).Should().Equal(download);

        (await service.CheckFileAsync(download, CancellationToken.None)).Should().BeNull();
        var afterRestart = Service(notices, asked, copy);
        (await afterRestart.CheckFileAsync(download, CancellationToken.None)).Should().BeNull("the saved list knows this file");
        notices.Should().ContainSingle("one notice per file at most");
        afterRestart.GetFound().Should().ContainSingle();
    }

    [Fact]
    public async Task Tiny_Files_Are_Not_Checked()
    {
        var bytes = Pattern((int)DuplicateWatchService.MinSize - 1, 5);
        var copy = Write(Path.Combine(_elsewhere, "note.txt"), bytes);
        var download = Write(Path.Combine(_downloads, "note.txt"), bytes);
        var notices = new List<Notice>();
        var asked = new List<long>();

        (await Service(notices, asked, copy).CheckFileAsync(download, CancellationToken.None)).Should().BeNull();

        asked.Should().BeEmpty("the index is not even asked");
        notices.Should().BeEmpty();
    }

    [Fact]
    public async Task A_Download_With_No_Copy_Is_Not_Listed()
    {
        var copy = Write(Path.Combine(_elsewhere, "other.bin"), Pattern(16 * 1024, 1));
        var download = Write(Path.Combine(_downloads, "new.bin"), Pattern(16 * 1024, 2));
        var notices = new List<Notice>();
        var service = Service(notices, new List<long>(), copy);

        (await service.CheckFileAsync(download, CancellationToken.None)).Should().BeNull();

        notices.Should().BeEmpty();
        service.GetFound().Should().BeEmpty();
    }

    [Fact]
    public async Task Waiting_Files_Are_Checked_After_A_Quiet_Spell_And_A_Growing_File_Waits()
    {
        var bytes = Pattern(32 * 1024, 9);
        var copy = Write(Path.Combine(_elsewhere, "song.flac"), bytes);
        var download = Write(Path.Combine(_downloads, "song.flac"), bytes.Take(16 * 1024).ToArray());
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var notices = new List<Notice>();
        var service = Service(notices, new List<long>(), copy, () => now);

        service.Seen(download);
        service.Seen(Path.Combine(_downloads, "song.flac.crdownload"));
        service.PendingCount.Should().Be(1, "the partial download is ignored");

        now = now.AddSeconds(1);
        await service.PollOnceAsync(CancellationToken.None);
        service.PendingCount.Should().Be(1, "changed a second ago");

        File.WriteAllBytes(download, bytes); // still growing
        now = now.AddSeconds(5);
        await service.PollOnceAsync(CancellationToken.None);
        service.PendingCount.Should().Be(1, "it grew since it was last seen");
        notices.Should().BeEmpty();

        now = now.AddSeconds(4);
        await service.PollOnceAsync(CancellationToken.None);
        service.PendingCount.Should().Be(0);
        notices.Should().ContainSingle();
    }

    [Fact]
    public async Task A_Finished_Browser_Download_Is_Found_By_Watching_The_Folder()
    {
        var bytes = Pattern(48 * 1024, 4);
        var copy = Write(Path.Combine(_elsewhere, "invoice.pdf"), bytes);
        var noticed = new TaskCompletionSource<Notice>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notices = new Mock<INoticeService>();
        notices.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(n => noticed.TrySetResult(n));
        using var service = new DuplicateWatchService(
            _finder, null, notices.Object, null, new[] { _downloads }, _listFile,
            Timings with { Quiet = TimeSpan.FromMilliseconds(300) }, candidates: (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { copy }));
        await service.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => service.IsWatching); // watching starts on the loop
        service.IsWatching.Should().BeTrue();

        var partial = Path.Combine(_downloads, "invoice.pdf.crdownload");
        File.WriteAllBytes(partial, bytes);
        File.Move(partial, Path.Combine(_downloads, "invoice.pdf"));

        var notice = await noticed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        notice.OpenPath.Should().Be(copy);
        service.GetFound().Select(f => Path.GetFileName(f.Path)).Should().Equal("invoice.pdf");
        await service.StopAsync(CancellationToken.None);
        File.Exists(copy).Should().BeTrue("nothing is ever removed");
        File.Exists(Path.Combine(_downloads, "invoice.pdf")).Should().BeTrue();
    }

    [Fact]
    public void The_List_Survives_A_Restart_And_Dismissed_Entries_Stay_Hidden()
    {
        var download = Write(Path.Combine(_downloads, "a.zip"), Pattern(5000, 1));
        var copy = Write(Path.Combine(_elsewhere, "a.zip"), Pattern(5000, 1));
        var modified = File.GetLastWriteTimeUtc(download);
        var list = new DuplicateWatchList(_listFile);
        list.Add(new DuplicateDownload(download, 5000, modified, new[] { copy }, DateTime.UtcNow)).Should().BeTrue();
        list.Add(new DuplicateDownload(download, 5000, modified, new[] { copy }, DateTime.UtcNow)).Should().BeFalse("already recorded");
        list.Save();

        var reloaded = new DuplicateWatchList(_listFile);
        reloaded.Visible().Should().ContainSingle().Which.Copies.Should().Equal(copy);
        reloaded.Dismiss(download).Should().BeTrue();
        reloaded.Save();

        var again = new DuplicateWatchList(_listFile);
        again.Visible().Should().BeEmpty("dismissed");
        again.Knows(download, 5000, modified).Should().BeTrue("so it is never reported again");
        again.Knows(download, 5001, modified).Should().BeFalse("a different file under the same name is checked");
    }

    [Fact]
    public void Old_Entries_And_Entries_Whose_Download_Or_Copies_Are_Gone_Are_Dropped()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var on = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { @"D:\dl\fresh.bin", @"D:\dl\old.bin", @"D:\dl\copygone.bin", @"D:\docs\a", @"D:\docs\b" };
        var list = new DuplicateWatchList(_listFile);
        list.Add(new DuplicateDownload(@"D:\dl\fresh.bin", 5000, now, new[] { @"D:\docs\a", @"D:\docs\gone" }, now.AddDays(-29)));
        list.Add(new DuplicateDownload(@"D:\dl\old.bin", 5000, now, new[] { @"D:\docs\b" }, now.AddDays(-31)));
        list.Add(new DuplicateDownload(@"D:\dl\deleted.bin", 5000, now, new[] { @"D:\docs\b" }, now));
        list.Add(new DuplicateDownload(@"D:\dl\copygone.bin", 5000, now, new[] { @"D:\docs\gone" }, now));

        list.Prune(now, on.Contains).Should().BeTrue();

        list.Visible().Should().ContainSingle().Which.Should().Match<DuplicateDownload>(d =>
            d.Path == @"D:\dl\fresh.bin" && d.Copies.Count == 1 && d.Copies[0] == @"D:\docs\a");
        list.Prune(now, on.Contains).Should().BeFalse("nothing more to drop");
    }

    [Fact]
    public async Task Same_Size_Files_Come_From_The_Index_And_Nothing_Without_One()
    {
        var none = new Mock<INexusIndexerService>();
        none.SetupGet(i => i.IsAvailable).Returns(true);
        none.SetupGet(i => i.HasIndex).Returns(false);
        (await DuplicateWatchService.FromIndex(none.Object)(12345, CancellationToken.None)).Should().BeEmpty();
        (await DuplicateWatchService.FromIndex(null)(12345, CancellationToken.None)).Should().BeEmpty();
        none.Verify(i => i.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<NexusSort>()), Times.Never);

        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(true);
        string? query = null;
        index.Setup(i => i.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<NexusSort>()))
            .Callback<string, int, CancellationToken, NexusSort>((q, _, _, _) => query = q)
            .ReturnsAsync(new NexusSearchResult(4, 1, new[]
            {
                new NexusFileEntry { Path = @"C:\a.bin", Size = 12345 },
                new NexusFileEntry { Path = @"C:\moved.bin", Size = 12345, Missing = true },
                new NexusFileEntry { Path = @"C:\folder", Size = 12345, IsDirectory = true },
                new NexusFileEntry { Path = @"C:\b.bin", Size = 99 },
            }));

        (await DuplicateWatchService.FromIndex(index.Object)(12345, CancellationToken.None)).Should().Equal(@"C:\a.bin");
        query.Should().Be("file: size:12345..12345");
    }

    [Fact]
    public void The_Duplicate_Finder_Page_Lists_Them_And_Dismiss_Only_Hides_A_Row()
    {
        var watch = new Mock<IDuplicateWatchService>();
        var item = new DuplicateDownload(@"C:\Users\x\Downloads\setup.exe", 5 * 1024 * 1024, DateTime.UtcNow, new[] { @"D:\Installers\setup.exe", @"E:\Old\setup.exe" }, DateTime.UtcNow);
        watch.Setup(w => w.GetFound()).Returns(new[] { item });
        var shown = new List<string>();
        bool Show(string path)
        {
            shown.Add(path);
            return true;
        }

        RunOnSta(() =>
        {
            var vm = new DuplicateFinderViewModel(null, watch.Object) { ShowInExplorer = Show };
            SpinWait.SpinUntil(() => vm.KnownDownloads.Count == 1, TimeSpan.FromSeconds(5)); // read once at start, off the UI thread

            vm.HasKnownDownloads.Should().BeTrue();
            var row = vm.KnownDownloads.Should().ContainSingle().Subject;
            row.Name.Should().Be("setup.exe");
            row.CopiesText.Should().Be(@"D:\Installers\setup.exe  (+1)");
            vm.ShowCopyCommand.Execute(row);
            vm.ShowDownloadCommand.Execute(row);
            shown.Should().Equal(@"D:\Installers\setup.exe", @"C:\Users\x\Downloads\setup.exe");

            vm.DismissDownloadCommand.Execute(row);
            vm.KnownDownloads.Should().BeEmpty();
            vm.HasKnownDownloads.Should().BeFalse();
        });

        watch.Verify(w => w.Dismiss(@"C:\Users\x\Downloads\setup.exe"), Times.Once);
    }

    [Fact]
    public void Duplicate_Download_Notices_Have_Their_Own_Settings_Switch()
    {
        INoticeService.TitleOf(NoticeKind.DuplicateDownload).Should().NotBe(nameof(NoticeKind.DuplicateDownload));
        INoticeService.DescriptionOf(NoticeKind.DuplicateDownload).Should().NotBeEmpty();
    }

    private DuplicateWatchService Service(List<Notice> notices, List<long> asked, string copy, Func<DateTime>? clock = null)
    {
        var mock = new Mock<INoticeService>();
        mock.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(notices.Add);
        return new DuplicateWatchService(
            _finder, null, mock.Object, null, new[] { _downloads }, _listFile, Timings,
            candidates: (size, _) =>
            {
                asked.Add(size);
                return Task.FromResult<IReadOnlyList<string>>(new[] { copy });
            },
            clock: clock);
    }

    private static byte[] Pattern(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static string Write(string path, byte[] bytes)
    {
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(50);
        }
    }

    private static void RunOnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error != null)
        {
            throw new InvalidOperationException("Failed on the STA thread", error);
        }
    }
}
