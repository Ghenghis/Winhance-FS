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
            Timings with { Quiet = TimeSpan.FromMilliseconds(300) }, candidates: (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { copy }),
            enabled: true); // whatever WINHANCE_DUPLICATE_WATCH the test run has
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

    [Fact]
    public async Task A_Download_Or_Copy_Changed_In_Place_Is_No_Longer_Listed()
    {
        var bytes = Pattern(16 * 1024, 21);
        var copy = Write(Path.Combine(_elsewhere, "a.iso"), bytes);
        var download = Write(Path.Combine(_downloads, "a.iso"), bytes);
        var other = Write(Path.Combine(_elsewhere, "b.iso"), bytes);
        var copy2 = Write(Path.Combine(_elsewhere, "b2.iso"), bytes);
        var download2 = Write(Path.Combine(_downloads, "b.iso"), bytes);
        var service = new DuplicateWatchService(_finder, listFile: _listFile, folders: new[] { _downloads }, timings: Timings,
            candidates: (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { copy, other, copy2 }));
        (await service.CheckFileAsync(download, CancellationToken.None)).Should().NotBeNull();
        (await service.CheckFileAsync(download2, CancellationToken.None)).Should().NotBeNull();
        service.GetFound().Should().HaveCount(2);

        // The existing copy is overwritten with other bytes of the same size; the other download is replaced.
        var changed = Pattern(16 * 1024, 22);
        File.WriteAllBytes(copy, changed);
        File.SetLastWriteTimeUtc(copy, DateTime.UtcNow.AddMinutes(1));
        File.WriteAllBytes(download2, changed);
        File.SetLastWriteTimeUtc(download2, DateTime.UtcNow.AddMinutes(1));

        var found = service.GetFound();
        found.Should().ContainSingle().Which.Path.Should().Be(download);
        found[0].Copies.Should().NotContain(copy, "it no longer has the download's bytes").And.Contain(other);
    }

    [Fact]
    public async Task An_Older_Save_Never_Replaces_A_Newer_One()
    {
        var list = new DuplicateWatchList(_listFile);
        list.Add(new DuplicateDownload(@"D:\dl\a.bin", 5000, DateTime.UtcNow, new[] { @"D:\docs\a" }, DateTime.UtcNow));
        using var snapshotTaken = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        list.BeforeWrite = () =>
        {
            list.BeforeWrite = null;
            snapshotTaken.Set();
            release.Wait(TimeSpan.FromSeconds(10));
        };

        var background = Task.Run(() => list.Save()); // its snapshot still shows the row
        snapshotTaken.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        var dismissal = Task.Run(() =>
        {
            list.Dismiss(@"D:\dl\a.bin");
            list.Save();
        });
        await Task.WhenAny(dismissal, Task.Delay(300));
        release.Set();
        await Task.WhenAll(background, dismissal).WaitAsync(TimeSpan.FromSeconds(10));

        new DuplicateWatchList(_listFile).Visible().Should().BeEmpty("the dismissal was saved last");
    }

    [Fact]
    public async Task Online_Only_Files_Are_Never_Read()
    {
        var bytes = Pattern(16 * 1024, 31);
        var cloud = Write(Path.Combine(_elsewhere, "cloud.mp4"), bytes);
        File.SetAttributes(cloud, File.GetAttributes(cloud) | FileAttributes.Offline);
        var download = Write(Path.Combine(_downloads, "cloud.mp4"), bytes);
        var finder = new Mock<IDuplicateFinderService>();
        var service = new DuplicateWatchService(finder.Object, listFile: _listFile, folders: new[] { _downloads }, timings: Timings,
            candidates: (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { cloud }));

        (await service.CheckFileAsync(download, CancellationToken.None)).Should().BeNull();
        finder.Verify(f => f.GetFileHashAsync(cloud, It.IsAny<HashType>(), It.IsAny<CancellationToken>()), Times.Never, "reading it would download it");

        var placeholder = Write(Path.Combine(_downloads, "placeholder.mp4"), bytes);
        File.SetAttributes(placeholder, File.GetAttributes(placeholder) | FileAttributes.Offline);
        (await service.CheckFileAsync(placeholder, CancellationToken.None)).Should().BeNull();
        finder.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task A_Download_Checked_Before_The_Index_Is_Ready_Is_Checked_Again_Later()
    {
        var bytes = Pattern(16 * 1024, 41);
        var copy = Write(Path.Combine(_elsewhere, "early.zip"), bytes);
        var download = Write(Path.Combine(_downloads, "early.zip"), bytes);
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var ready = false;
        var notices = new List<Notice>();
        var mock = new Mock<INoticeService>();
        mock.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(notices.Add);
        var service = new DuplicateWatchService(_finder, null, mock.Object, null, new[] { _downloads }, _listFile, Timings,
            candidates: (_, _) => Task.FromResult(ready ? new[] { copy } : DuplicateWatchService.LookupUnavailable),
            clock: () => now);

        (await service.CheckFileAsync(download, CancellationToken.None)).Should().BeNull("the index is still being built");
        ready = true;
        now += Timings.RetryLookup;
        await service.PollOnceAsync(CancellationToken.None); // queued again
        now += Timings.Quiet;
        await service.PollOnceAsync(CancellationToken.None);

        notices.Should().ContainSingle();
        service.GetFound().Should().ContainSingle().Which.Path.Should().Be(download);
    }

    [Fact]
    public async Task A_Retry_That_Finds_The_Queue_Full_Stays_Due_Until_It_Is_Queued()
    {
        var bytes = Pattern(16 * 1024, 43);
        var copy = Write(Path.Combine(_elsewhere, "queued.zip"), bytes);
        var download = Write(Path.Combine(_downloads, "queued.zip"), bytes);
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var ready = false;
        var service = new DuplicateWatchService(_finder, null, null, null, new[] { _downloads }, _listFile, Timings,
            candidates: (_, _) => Task.FromResult(ready ? new[] { copy } : DuplicateWatchService.LookupUnavailable),
            clock: () => now);

        (await service.CheckFileAsync(download, CancellationToken.None)).Should().BeNull("the index is still being built");
        ready = true;

        // The queue is full when the retry comes due: files that do not exist, dropped once they have settled.
        for (var i = 0; i < DuplicateWatchService.MaxPending; i++)
        {
            service.Seen(Path.Combine(_downloads, $"gone-{i}.bin"));
        }

        now += Timings.RetryLookup;
        for (var poll = 0; poll < 6; poll++)
        {
            await service.PollOnceAsync(CancellationToken.None);
            now += Timings.Quiet;
        }

        service.GetFound().Should().ContainSingle("the retry was queued once there was room").Which.Path.Should().Be(download);
    }

    [Fact]
    public async Task A_Second_Name_Of_The_Download_Itself_Is_Not_A_Copy()
    {
        var bytes = Pattern(16 * 1024, 51);
        var download = Write(Path.Combine(_downloads, "linked.bin"), bytes);
        var link = Path.Combine(_elsewhere, "linked.bin");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /H \"{link}\" \"{download}\"") { CreateNoWindow = true, UseShellExecute = false })!)
        {
            mklink.WaitForExit();
        }

        File.Exists(link).Should().BeTrue();
        var separate = Write(Path.Combine(_elsewhere, "separate.bin"), bytes);
        var service = new DuplicateWatchService(_finder, listFile: _listFile, folders: new[] { _downloads }, timings: Timings,
            candidates: (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { link, separate }));

        var found = await service.CheckFileAsync(download, CancellationToken.None);

        found!.Copies.Should().Equal(separate);
    }

    [Fact]
    public async Task A_Copy_Changed_After_Its_Compare_Is_Not_Recorded_With_Its_New_Version()
    {
        var bytes = Pattern(16 * 1024, 91);
        var download = Write(Path.Combine(_downloads, "v.bin"), bytes);
        var a = Write(Path.Combine(_elsewhere, "a.bin"), bytes);
        var b = Write(Path.Combine(_elsewhere, "b.bin"), bytes);
        var finder = new Mock<IDuplicateFinderService>();
        finder.Setup(f => f.GetFileHashAsync(It.IsAny<string>(), It.IsAny<HashType>(), It.IsAny<CancellationToken>())).ReturnsAsync("same");
        finder.Setup(f => f.AreFilesIdenticalAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string other, CancellationToken _) =>
            {
                if (string.Equals(other, b, StringComparison.OrdinalIgnoreCase))
                {
                    File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddMinutes(5)); // a is overwritten while b is compared
                }

                return true;
            });
        var service = new DuplicateWatchService(finder.Object, listFile: _listFile, folders: new[] { _downloads }, timings: Timings,
            candidates: (_, _) => Task.FromResult<IReadOnlyList<string>>(new[] { a, b }));

        var found = await service.CheckFileAsync(download, CancellationToken.None);

        found!.Copies.Should().Equal(new[] { b }, "a changed after it was compared");
    }

    [Fact]
    public async Task A_Download_Replaced_During_Its_Check_Is_Checked_Again_As_It_Is_Now()
    {
        var bytes = Pattern(16 * 1024, 61);
        var copy = Write(Path.Combine(_elsewhere, "swap.bin"), bytes);
        var download = Write(Path.Combine(_downloads, "swap.bin"), bytes);
        var service = new DuplicateWatchService(_finder, listFile: _listFile, folders: new[] { _downloads }, timings: Timings,
            candidates: (_, _) =>
            {
                File.SetLastWriteTimeUtc(download, DateTime.UtcNow.AddMinutes(5)); // replaced while the index is asked
                return Task.FromResult<IReadOnlyList<string>>(new[] { copy });
            });

        (await service.CheckFileAsync(download, CancellationToken.None)).Should().BeNull();
        service.GetFound().Should().BeEmpty();
        service.PendingCount.Should().Be(1, "checked again as it is now");
    }

    [Fact]
    public void A_Damaged_Entry_In_The_Saved_List_Is_Skipped()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_listFile)!);
        File.WriteAllText(_listFile, """{"Version":1,"Entries":[null,{"Path":"D:\\dl\\a.bin","Size":5000,"ModifiedUtc":"2026-12-10T12:00:00Z","Copies":["D:\\docs\\a",null],"FoundUtc":"2026-12-10T12:00:00Z"}]}""");

        var list = new DuplicateWatchList(_listFile);

        list.Visible().Should().ContainSingle().Which.Copies.Should().Equal(@"D:\docs\a");
    }

    [Fact]
    public async Task A_Dismissal_That_Could_Not_Be_Saved_Is_Saved_Later()
    {
        var bytes = Pattern(16 * 1024, 71);
        var copy = Write(Path.Combine(_elsewhere, "d.bin"), bytes);
        var download = Write(Path.Combine(_downloads, "d.bin"), bytes);
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var service = Service(new List<Notice>(), new List<long>(), copy, () => now);
        (await service.CheckFileAsync(download, CancellationToken.None)).Should().NotBeNull();

        File.SetAttributes(_listFile, FileAttributes.ReadOnly);
        try
        {
            service.Dismiss(download);
            service.List.Unsaved.Should().BeTrue();
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(Path.GetDirectoryName(_listFile)!))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }
        }

        now += Timings.RetrySave;
        await service.PollOnceAsync(CancellationToken.None);

        service.List.Unsaved.Should().BeFalse();
        new DuplicateWatchList(_listFile).Visible().Should().BeEmpty("the dismissal reached the file");
    }

    [Fact]
    public async Task Rows_Dropped_When_The_List_Is_Read_Are_Announced_To_Every_Listener()
    {
        var bytes = Pattern(16 * 1024, 81);
        var copy = Write(Path.Combine(_elsewhere, "gone.bin"), bytes);
        var download = Write(Path.Combine(_downloads, "gone.bin"), bytes);
        var service = Service(new List<Notice>(), new List<long>(), copy);
        (await service.CheckFileAsync(download, CancellationToken.None)).Should().NotBeNull();
        var announced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Changed += (_, _) => announced.TrySetResult();

        File.Delete(copy);
        service.GetFound().Should().BeEmpty();

        await announced.Task.WaitAsync(TimeSpan.FromSeconds(5)); // another panel showing the row hears of it
    }

    [Fact]
    public void An_Older_Read_Of_The_List_Does_Not_Bring_Back_A_Dismissed_Row()
    {
        var watch = new Mock<IDuplicateWatchService>();
        var item = new DuplicateDownload(@"C:\Users\x\Downloads\setup.exe", 5 * 1024 * 1024, DateTime.UtcNow, new[] { @"D:\setup.exe" }, DateTime.UtcNow);
        watch.Setup(w => w.GetFound()).Returns(new[] { item });
        RunOnSta(() =>
        {
            var vm = new DuplicateFinderViewModel(null, watch.Object);
            SpinWait.SpinUntil(() => vm.KnownDownloads.Count == 1, TimeSpan.FromSeconds(5));
            var queued = new List<Action>();
            vm.DispatchToUi = queued.Add;

            vm.RefreshKnownDownloads(); // read before the dismissal, still waiting for the UI thread
            watch.Setup(w => w.GetFound()).Returns(Array.Empty<DuplicateDownload>());
            vm.RefreshKnownDownloads(); // read after it

            queued.Should().HaveCount(2);
            queued[1]();
            queued[0]();
            vm.KnownDownloads.Should().BeEmpty();
        });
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
