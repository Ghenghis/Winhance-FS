using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// 2.2 (plan Z13, D12): the ransomware tripwire. A simulator that scrambles files raises one alarm; copying, backing up,
/// normal saving and rewriting compressed files with valid headers do not. Every test works in its own temporary
/// folder; none touches the user's folders.
/// </summary>
public sealed class TripwireTests : IDisposable
{
    private static readonly TripwireTimings Fast = new(TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(50));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-tripwire-" + Guid.NewGuid().ToString("N"));
    private readonly string _documents;
    private readonly string _pictures;
    private readonly string _backup;
    private readonly string _logFile;
    private readonly List<Notice> _posted = new();
    private readonly Mock<INoticeService> _notices = new();
    private readonly Random _random = new(13);

    public TripwireTests()
    {
        _documents = Directory.CreateDirectory(Path.Combine(_root, "Documents")).FullName;
        _pictures = Directory.CreateDirectory(Path.Combine(_root, "Pictures")).FullName;
        _backup = Directory.CreateDirectory(Path.Combine(_root, "Backup")).FullName;
        _logFile = Path.Combine(_root, "state", "tripwire.log");
        _notices.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(n =>
        {
            lock (_posted)
            {
                _posted.Add(n);
            }
        });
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
        catch (UnauthorizedAccessException)
        {
            // best effort
        }
    }

    // ------------------------------------------------------------------ entropy and formats

    [Fact]
    public void Entropy_Is_High_For_Random_Bytes_And_Low_For_Text_And_Constant_Data()
    {
        TripwireFormats.Entropy(RandomBytes(4096)).Should().BeGreaterThan(7.9);
        TripwireFormats.Entropy(Encoding.UTF8.GetBytes(Text(4096))).Should().BeLessThan(5.5);
        TripwireFormats.Entropy(new byte[4096]).Should().Be(0);
        TripwireFormats.Entropy(ReadOnlySpan<byte>.Empty).Should().Be(0);
        TripwireFormats.Entropy(Enumerable.Range(0, 256).Select(i => (byte)i).ToArray()).Should().BeApproximately(8, 1e-9);
    }

    [Fact]
    public void Random_Bytes_Count_Only_Where_The_Format_Promises_Text_Or_A_Known_Header()
    {
        var random = RandomBytes(4096);
        TripwireFormats.LooksScrambled(".docx", random, out var e).Should().BeTrue();
        e.Should().BeGreaterThan(TripwireFormats.RandomEntropy);
        TripwireFormats.LooksScrambled(".txt", random, out _).Should().BeTrue();
        TripwireFormats.LooksScrambled(".jpg", random, out _).Should().BeTrue("a JPEG whose header broke");
        TripwireFormats.LooksScrambled(".dat", random, out _).Should().BeFalse("nothing is promised about .dat");
        TripwireFormats.LooksScrambled(".kdbx", random, out _).Should().BeFalse("a password vault is random by nature");
        TripwireFormats.LooksScrambled(".txt", Encoding.UTF8.GetBytes(Text(4096)), out _).Should().BeFalse();
        TripwireFormats.LooksScrambled(".docx", RandomBytes(TripwireFormats.MinSampleBytes - 1), out _).Should().BeFalse("too few bytes to tell");
    }

    [Theory]
    [InlineData(".docx", new byte[] { 0x50, 0x4B, 0x03, 0x04 })]
    [InlineData(".zip", new byte[] { 0x50, 0x4B, 0x03, 0x04 })]
    [InlineData(".jpg", new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 })]
    [InlineData(".png", new byte[] { 0x89, 0x50, 0x4E, 0x47 })]
    [InlineData(".mp4", new byte[] { 0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p' })]
    [InlineData(".docx", new byte[] { 0xD0, 0xCF, 0x11, 0xE0 })] // password-protected Office
    [InlineData(".pdf", new byte[] { (byte)'%', (byte)'P', (byte)'D', (byte)'F' })]
    [InlineData(".7z", new byte[] { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C })]
    [InlineData(".mp3", new byte[] { 0xFF, 0xFB, 0x90, 0x00 })]
    public void Compressed_Files_With_A_Valid_Header_Never_Count(string extension, byte[] header)
    {
        var sample = RandomBytes(4096);
        header.CopyTo(sample, 0);
        TripwireFormats.LooksScrambled(extension, sample, out var entropy).Should().BeFalse();
        entropy.Should().BeGreaterThan(7.5, "the body is random, as compressed data is");
    }

    [Theory]
    [InlineData(@"C:\d\report.docx.locked", @"C:\d\report.docx")]
    [InlineData(@"C:\d\notes.txt.x7k2q", @"C:\d\notes.txt")]
    [InlineData(@"C:\d\report.docx.bak", null)]
    [InlineData(@"C:\d\app.js.map", null)]
    [InlineData(@"C:\d\app.js.gz", null)]
    [InlineData(@"C:\d\song.mp3.!qB", null)] // a torrent still downloading
    [InlineData(@"C:\d\film.mp4.part", null)]
    [InlineData(@"C:\d\report.locked", null)]
    [InlineData(@"C:\d\data.bin.locked", null)]
    public void An_Unknown_Extension_Added_To_A_Document_Names_The_Original(string path, string? original) =>
        TripwireFormats.AppendedOriginal(path).Should().Be(original);

    [Fact]
    public void Common_Folder_Is_The_Deepest_Folder_Holding_All_Files()
    {
        TripwireService.CommonFolder(new[] { @"C:\Users\a\Documents\x\1.txt", @"C:\Users\a\Documents\y\2.txt" }).Should().Be(@"C:\Users\a\Documents");
        TripwireService.CommonFolder(new[] { @"C:\Users\a\Documents\1.txt" }).Should().Be(@"C:\Users\a\Documents");
        TripwireService.CommonFolder(new[] { @"C:\a\1.txt", @"C:\b\2.txt" }).Should().Be(@"C:\");
    }

    // ------------------------------------------------------------------ the window

    [Fact]
    public void Nineteen_Scrambled_Files_Do_Not_Raise_The_Alarm_Twenty_Do()
    {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var window = new TripwireWindow(TripwireThresholds.Default);
        for (var i = 0; i < 19; i++)
        {
            window.Add(Hit($@"C:\d\{i}.docx", t0.AddSeconds(i)));
        }

        window.Evaluate(t0.AddSeconds(20)).Should().BeNull();
        window.Add(Hit(@"C:\d\19.docx", t0.AddSeconds(20)));
        var trigger = window.Evaluate(t0.AddSeconds(20));
        trigger.Should().NotBeNull();
        trigger!.Value.Trigger.Should().Be(TripwireTrigger.RandomContents);
        trigger.Value.Files.Should().HaveCount(20);
    }

    [Fact]
    public void One_File_Rewritten_Many_Times_Counts_Once()
    {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var window = new TripwireWindow(TripwireThresholds.Default);
        for (var i = 0; i < 50; i++)
        {
            window.Add(Hit(@"C:\d\same.docx", t0.AddMilliseconds(i * 100)));
        }

        window.Hits.Should().HaveCount(1);
        window.Evaluate(t0.AddSeconds(5)).Should().BeNull();
    }

    [Fact]
    public void Files_Older_Than_The_Window_Do_Not_Count()
    {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var window = new TripwireWindow(TripwireThresholds.Default);
        for (var i = 0; i < 25; i++)
        {
            // One file every 5 s: never 20 within a minute.
            window.Add(Hit($@"C:\d\{i}.docx", t0.AddSeconds(i * 5)));
            window.Evaluate(t0.AddSeconds(i * 5)).Should().BeNull();
        }

        window.Hits.Count.Should().BeLessThan(20);
    }

    [Fact]
    public void A_Mass_Rename_To_One_Unknown_Extension_Raises_The_Alarm_Mixed_Extensions_Do_Not()
    {
        var t0 = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        var mixed = new TripwireWindow(TripwireThresholds.Default);
        for (var i = 0; i < 30; i++)
        {
            mixed.Add(Hit($@"C:\d\{i}.docx", t0, scrambled: false, renamedTo: i % 2 == 0 ? ".aaa" : ".bbb"));
        }

        mixed.Evaluate(t0).Should().BeNull("15 and 15: neither reaches 20");

        var one = new TripwireWindow(TripwireThresholds.Default);
        for (var i = 0; i < 20; i++)
        {
            one.Add(Hit($@"C:\d\{i}.docx", t0, scrambled: false, renamedTo: ".locked"));
        }

        var trigger = one.Evaluate(t0);
        trigger.Should().NotBeNull();
        trigger!.Value.Trigger.Should().Be(TripwireTrigger.MassRename);
        trigger.Value.Extension.Should().Be(".locked");
    }

    [Fact]
    public void Later_Files_Join_The_Open_Alarm_Without_A_Second_Notice_A_Burst_After_Quiet_Is_A_New_Alarm()
    {
        var now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
        using var service = Service(clock: () => now, writers: new FakeWriters());
        for (var i = 0; i < 20; i++)
        {
            service.Count(Hit($@"C:\d\{i}.docx", now));
        }

        service.GetIncidents().Should().ContainSingle().Which.FileCount.Should().Be(20);
        Posted().Should().ContainSingle();

        now = now.AddMinutes(1);
        for (var i = 20; i < 30; i++)
        {
            service.Count(Hit($@"C:\d\{i}.docx", now));
        }

        service.GetIncidents().Should().ContainSingle().Which.FileCount.Should().Be(30);
        Posted().Should().ContainSingle("the alarm is still open");

        now = now.AddMinutes(10);
        for (var i = 30; i < 50; i++)
        {
            service.Count(Hit($@"C:\d\{i}.docx", now));
        }

        service.GetIncidents().Should().HaveCount(2);
        Posted().Should().HaveCount(2);
    }

    // ------------------------------------------------------------------ real files, real watcher

    [Fact]
    public async Task A_Simulator_That_Scrambles_Thirty_Files_Raises_One_Alarm_Naming_The_Program()
    {
        var files = Seed(_documents, 30, ".docx", ".txt", ".jpg");
        var evil = new TripwireProgram(4242, 1234567, "evil.exe", @"C:\Temp\evil.exe", TripwireAttribution.HeldFilesOpen);
        using var service = Service(writers: new FakeWriters { HeldBy = evil, HolderWrites = true });
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitAsync(() => service.IsWatching);
            foreach (var file in files)
            {
                File.WriteAllBytes(file, RandomBytes(8192)); // the simulator: rewritten in place with random bytes
            }

            await WaitAsync(() => service.GetIncidents().FirstOrDefault()?.FileCount >= 20);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        var incident = service.GetIncidents().Should().ContainSingle().Subject;
        incident.Trigger.Should().Be(TripwireTrigger.RandomContents);
        incident.Folder.Should().Be(_documents);
        incident.Program.Should().Be(evil, "it held the files open and wrote");
        incident.Files.Should().OnlyContain(f => f.Entropy > 7.5 && files.Contains(f.Path));
        var notice = Posted().Should().ContainSingle().Subject;
        notice.Kind.Should().Be(NoticeKind.MassRewrite);
        notice.Message.Should().Contain("evil.exe").And.Contain(_documents);
        notice.OpenPath.Should().Be(_documents);
        File.ReadAllText(_logFile).Should().Contain("ALARM #1").And.Contain("evil.exe");
    }

    [Fact]
    public async Task Renaming_Documents_To_One_New_Extension_Raises_The_Alarm()
    {
        var files = Seed(_documents, 25, ".docx", ".pdf");
        using var service = Service(writers: new FakeWriters());
        service.StartWatching();
        foreach (var file in files)
        {
            File.Move(file, file + ".locked"); // the contents are untouched: the rename alone counts
        }

        await PumpAsync(service, () => service.GetIncidents().Count > 0);

        var incident = service.GetIncidents().Should().ContainSingle().Subject;
        incident.Trigger.Should().Be(TripwireTrigger.MassRename);
        incident.NewExtension.Should().Be(".locked");
        incident.Files.Should().OnlyContain(f => f.OldPath != null && f.Path.EndsWith(".locked", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Scrambled_Copies_With_An_Added_Extension_Whose_Originals_Are_Deleted_Raise_The_Alarm()
    {
        var files = Seed(_documents, 25, ".xlsx", ".txt");
        using var service = Service(writers: new FakeWriters());
        service.StartWatching();
        foreach (var file in files)
        {
            File.WriteAllBytes(file + ".crypt", RandomBytes(6000));
            File.Delete(file);
        }

        await PumpAsync(service, () => service.GetIncidents().Count > 0);

        var incident = service.GetIncidents().Should().ContainSingle().Subject;
        incident.Trigger.Should().Be(TripwireTrigger.RandomContents);
        incident.NewExtension.Should().Be(".crypt");
    }

    [Fact]
    public async Task A_Backup_Program_Copying_Two_Hundred_Files_Does_Not_Raise_The_Alarm()
    {
        var files = Seed(_documents, 200, ".docx", ".txt", ".jpg", ".pdf", ".zip", ".mp4", ".dat");
        using var service = Service(writers: new FakeWriters());
        service.StartWatching();
        var watchedCopy = Directory.CreateDirectory(Path.Combine(_pictures, "Backup of Documents")).FullName;
        foreach (var file in files)
        {
            // Reads every file; writes copies into another watched folder and into an unwatched one.
            using (var read = File.OpenRead(file))
            {
                read.CopyTo(Stream.Null);
            }

            File.Copy(file, Path.Combine(watchedCopy, Path.GetFileName(file)));
            File.Copy(file, Path.Combine(_backup, Path.GetFileName(file)));
        }

        await SettleAsync(service);

        service.GetIncidents().Should().BeEmpty();
        Posted().Should().BeEmpty();
    }

    [Fact]
    public async Task Saving_Documents_Normally_Does_Not_Raise_The_Alarm()
    {
        var texts = Seed(_documents, 30, ".txt", ".csv");
        var documents = Seed(_pictures, 30, ".docx", ".xlsx");
        using var service = Service(writers: new FakeWriters());
        service.StartWatching();
        foreach (var file in texts)
        {
            File.WriteAllText(file, Text(5000)); // an editor saves in place
        }

        var n = 0;
        foreach (var file in documents)
        {
            // Office's safe save: new contents to a temporary file, the old one renamed away, the new one renamed in.
            var temp = Path.Combine(_pictures, $"~WRD{n:0000}.tmp");
            var old = Path.Combine(_pictures, $"~WRL{n++:0000}.tmp");
            File.WriteAllBytes(temp, Zipped(9000));
            File.Move(file, old);
            File.Move(temp, file);
            File.Delete(old);
        }

        await SettleAsync(service);

        service.GetIncidents().Should().BeEmpty();
        Posted().Should().BeEmpty();
    }

    [Fact]
    public async Task Rewriting_Zip_And_Jpg_Files_With_Valid_Headers_Does_Not_Raise_The_Alarm()
    {
        var files = Seed(_pictures, 40, ".zip", ".jpg", ".mp4", ".png");
        using var service = Service(writers: new FakeWriters());
        service.StartWatching();
        foreach (var file in files)
        {
            var bytes = RandomBytes(8192); // compressed data: random-looking, but behind its format's header
            HeaderFor(Path.GetExtension(file)).CopyTo(bytes, 0);
            File.WriteAllBytes(file, bytes);
        }

        await SettleAsync(service);

        service.GetIncidents().Should().BeEmpty();
    }

    [Fact]
    public async Task A_Buffer_Overflow_Is_Caught_Up_By_Walking_The_Folders()
    {
        var files = Seed(_documents, 25, ".docx");
        using var service = Service(writers: new FakeWriters());
        foreach (var file in files)
        {
            File.WriteAllBytes(file, RandomBytes(4096)); // no watcher saw these
        }

        await service.CatchUpAsync(CancellationToken.None);
        // Every file the walk found is read before counting: a file written within the settle time before the walk
        // is due a poll later than the rest, so stopping at the first alarm (raised at 20) could miss the last few.
        await SettleAsync(service);

        service.GetIncidents().Should().ContainSingle().Which.FileCount.Should().Be(25);
    }

    // ------------------------------------------------------------------ attribution

    [Fact]
    public async Task When_No_Program_Is_Found_The_Alarm_Says_So_And_Nothing_Can_Be_Ended()
    {
        var files = Seed(_documents, 22, ".docx");
        var ended = false;
        using var service = Service(writers: new FakeWriters { Counters = null }, end: (_, _, _) =>
        {
            ended = true;
            return Task.FromResult((true, "ended"));
        });
        service.StartWatching();
        foreach (var file in files)
        {
            File.WriteAllBytes(file, RandomBytes(4096));
        }

        await PumpAsync(service, () => service.GetIncidents().Count > 0);

        var incident = service.GetIncidents().Should().ContainSingle().Subject;
        incident.Program.Should().BeNull();
        TripwireService.NoticeText(incident).Should().Contain("could not be found");
        service.CannotEnd(incident.Id).Should().Contain("not found");
        var result = await service.EndProgramAsync(incident.Id);
        result.Ended.Should().BeFalse();
        ended.Should().BeFalse();
    }

    [Fact]
    public async Task Without_A_Program_Holding_The_Files_The_One_That_Wrote_The_Most_Is_Named_As_Probable()
    {
        var files = Seed(_documents, 22, ".docx");
        var writers = new FakeWriters
        {
            Counters = new[] { new WriterCount(100, 1, "browser.exe", 1000), new WriterCount(200, 2, "evil.exe", 5000) },
        };
        using var service = Service(writers: writers);
        service.StartWatching();
        writers.OnCountersRead = () => writers.Counters = new[]
        {
            new WriterCount(100, 1, "browser.exe", 2000), new WriterCount(200, 2, "evil.exe", 50_000_000),
        };
        foreach (var file in files)
        {
            File.WriteAllBytes(file, RandomBytes(4096));
        }

        await PumpAsync(service, () => service.GetIncidents().Count > 0);

        var program = service.GetIncidents().Single().Program;
        program.Should().NotBeNull();
        program!.Name.Should().Be("evil.exe");
        program.ProcessId.Should().Be(200);
        program.How.Should().Be(TripwireAttribution.MostWrites);
        TripwireService.NoticeText(service.GetIncidents().Single()).Should().Contain("probably by evil.exe");
    }

    [Fact]
    public void The_Top_Writer_Must_Stand_Out_And_Is_Never_Winhance_Or_An_Observer()
    {
        WriterCount W(int id, string name, ulong bytes) => new(id, 7, name, bytes);
        var before = new[] { W(10, "a.exe", 0), W(11, "b.exe", 0), W(12, "explorer.exe", 0), W(Environment.ProcessId, "testhost.exe", 0) };

        TripwireWriters.TopWriter(before, new[] { W(10, "a.exe", 1_000_000), W(11, "b.exe", 100) }, 1000)!.Value.Name.Should().Be("a.exe");
        TripwireWriters.TopWriter(before, new[] { W(10, "a.exe", 1_000_000), W(11, "b.exe", 900_000) }, 1000).Should().BeNull("two wrote about as much");
        TripwireWriters.TopWriter(before, new[] { W(10, "a.exe", 500) }, 1000).Should().BeNull("too little to have rewritten the files");
        TripwireWriters.TopWriter(before, new[] { W(12, "explorer.exe", 9_000_000), W(10, "a.exe", 10) }, 1000).Should().BeNull("explorer is never named");
        TripwireWriters.TopWriter(before, new[] { W(Environment.ProcessId, "testhost.exe", 9_000_000) }, 1000).Should().BeNull("Winhance itself is never named");
        TripwireWriters.TopWriter(before, new[] { W(13, "new.exe", 2_000_000) }, 1000)!.Value.Written.Should().Be(2_000_000, "a program started meanwhile counts from zero");
    }

    [Fact]
    public async Task The_Restart_Manager_Names_A_Program_That_Holds_A_File_Open()
    {
        var file = Seed(_documents, 1, ".txt")[0];
        var start = new ProcessStartInfo("powershell.exe",
            $"-NoProfile -NonInteractive -Command \"$f=[IO.File]::Open('{file}','Open','ReadWrite','None'); Start-Sleep -Seconds 20\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        using var holder = Process.Start(start)!;
        try
        {
            var writers = new TripwireWriters();
            IReadOnlyList<TripwireProgram> held = Array.Empty<TripwireProgram>();
            await WaitAsync(() => (held = writers.Holders(file)).Count > 0);

            var program = held.Should().ContainSingle().Subject;
            program.ProcessId.Should().Be(holder.Id);
            program.Name.Should().BeEquivalentTo("powershell.exe");
            program.How.Should().Be(TripwireAttribution.HeldFilesOpen);
            program.StartTime.Should().NotBe(0, "the start time keeps a reused process ID from being ended");
        }
        finally
        {
            holder.Kill();
            await holder.WaitForExitAsync();
        }
    }

    [Fact]
    public void Write_Counters_Are_Read_For_Every_Process()
    {
        Seed(_documents, 20, ".txt");
        var counters = new TripwireWriters().WriteCounters();
        counters.Should().NotBeNull();
        counters!.Single(c => c.ProcessId == Environment.ProcessId).Written.Should().BeGreaterThan(0, "this process just wrote files");
    }

    // ------------------------------------------------------------------ ending the program

    [Fact]
    public async Task End_This_Program_Ends_It_By_Identity_And_Records_Before_And_After()
    {
        var evil = new TripwireProgram(4242, 99, "evil.exe", null, TripwireAttribution.HeldFilesOpen);
        var calls = new List<(int, long)>();
        using var service = Service(writers: new FakeWriters { HeldBy = evil, HolderWrites = true }, end: (pid, start, _) =>
        {
            calls.Add((pid, start));
            File.ReadAllText(_logFile).Should().Contain("ENDING alarm #1", "the record is written before the program is ended");
            return Task.FromResult((true, "Ended evil.exe"));
        });
        Raise(service);

        var id = service.GetIncidents().Single().Id;
        service.CannotEnd(id).Should().BeNull();
        var result = await service.EndProgramAsync(id);

        result.Ended.Should().BeTrue();
        calls.Should().Equal((4242, 99L));
        service.GetIncidents().Single().Ended.Should().Be(result);
        service.CannotEnd(id).Should().Be("it was ended");
        File.ReadAllText(_logFile).Should().Contain("END DONE alarm #1");
    }

    [Fact]
    public async Task Winhance_Is_Never_Ended()
    {
        var self = new TripwireProgram(Environment.ProcessId, 1, "Winhance.exe", null, TripwireAttribution.HeldFilesOpen);
        var ended = false;
        using var service = Service(writers: new FakeWriters { HeldBy = self, AllowAny = true }, end: (_, _, _) =>
        {
            ended = true;
            return Task.FromResult((true, "ended"));
        });
        Raise(service);

        // Holding the files open (Winhance reads each one) never makes Winhance the program of an alarm ...
        var id = service.GetIncidents().Single().Id;
        service.GetIncidents().Single().Program.Should().BeNull();
        (await service.EndProgramAsync(id)).Ended.Should().BeFalse();
        ended.Should().BeFalse();

        // ... and the end guard refuses it by name and by process ID as a second line.
        TripwireService.CannotEndReason("Winhance.exe", 4242, _ => false).Should().Be("it is Winhance");
        TripwireService.CannotEndReason("renamed.exe", Environment.ProcessId, _ => false).Should().Be("it is Winhance");
        TripwireService.CannotEndReason("System", 4, _ => false).Should().NotBeNull();
    }

    [Theory]
    [InlineData("lsass.exe", false, true)]
    [InlineData("csrss.exe", false, true)]
    [InlineData("svchost.exe", false, true)]
    [InlineData("explorer.exe", false, true)]
    [InlineData("MsMpEng.exe", false, true)]
    [InlineData("Winhance.exe", false, true)]
    [InlineData("vendor-tool.exe", true, true)] // Windows protects it
    [InlineData("evil.exe", false, false)]
    public void Guarded_Programs_Are_Never_Ended(string name, bool windowsProtected, bool refused) =>
        (TripwireService.CannotEndReason(name, 4242, _ => windowsProtected) != null).Should().Be(refused);

    // ------------------------------------------------------------------ switches, notices, app

    [Fact]
    public async Task The_Environment_Switch_Turns_The_Tripwire_Off()
    {
        var before = Environment.GetEnvironmentVariable("WINHANCE_TRIPWIRE");
        try
        {
            Environment.SetEnvironmentVariable("WINHANCE_TRIPWIRE", "0");
            TripwireService.Enabled.Should().BeFalse();
            var off = new TripwireService(_notices.Object, folders: new[] { _documents }, logFile: _logFile, timings: Fast);
            await off.StartAsync(CancellationToken.None);
            await Task.Delay(300);
            off.IsWatching.Should().BeFalse();
            await off.StopAsync(CancellationToken.None);

            Environment.SetEnvironmentVariable("WINHANCE_TRIPWIRE", null);
            TripwireService.Enabled.Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("WINHANCE_TRIPWIRE", before);
        }
    }

    [Fact]
    public void The_Notice_Kind_Has_A_Settings_Title_And_Description()
    {
        INoticeService.TitleOf(NoticeKind.MassRewrite).Should().NotBe(nameof(NoticeKind.MassRewrite));
        INoticeService.DescriptionOf(NoticeKind.MassRewrite).Should().NotBeEmpty();
    }

    [Fact]
    public void The_App_Resolves_One_Tripwire_Kept_In_A_Temporary_Folder()
    {
        using var host = TestAppHost.Build();
        var service = host.Services.GetRequiredService<TripwireService>();
        host.Services.GetRequiredService<IRansomwareTripwire>().Should().BeSameAs(service);
        service.LogFile.Should().StartWith(Path.GetTempPath());
        service.Folders.Should().OnlyContain(f => f.StartsWith(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_Forensics_Page_Ends_A_Program_Only_After_The_User_Confirms()
    {
        var program = new TripwireProgram(4242, 99, "evil.exe", null, TripwireAttribution.HeldFilesOpen);
        var incident = new TripwireIncident(1, DateTime.UtcNow, DateTime.UtcNow, _documents, TripwireTrigger.RandomContents,
            new[] { new TripwireFile(Path.Combine(_documents, "a.docx"), null, DateTime.UtcNow, 7.95, 4096, "contents now look random") },
            25, program, null, null);
        var tripwire = new Mock<IRansomwareTripwire>();
        tripwire.SetupGet(t => t.Folders).Returns(new[] { _documents });
        tripwire.Setup(t => t.GetIncidents()).Returns(new[] { incident });
        tripwire.Setup(t => t.EndProgramAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new TripwireEndResult(true, "evil.exe: ended.", DateTime.UtcNow));

        var vm = new ForensicsViewModel(null, tripwire: tripwire.Object);
        vm.TripwireAlarms.Should().ContainSingle();
        vm.SelectedTripwireAlarm.Should().NotBeNull("the newest alarm is selected");
        vm.TripwireFiles.Should().ContainSingle();
        vm.EndTripwireProgramCommand.CanExecute(null).Should().BeTrue();

        string? asked = null;
        vm.ConfirmEndProgram = m =>
        {
            asked = m;
            return false;
        };
        await vm.EndTripwireProgramCommand.ExecuteAsync(null);
        asked.Should().Contain("evil.exe").And.Contain("never ends a program by itself");
        tripwire.Verify(t => t.EndProgramAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);

        vm.ConfirmEndProgram = _ => true;
        await vm.EndTripwireProgramCommand.ExecuteAsync(null);
        tripwire.Verify(t => t.EndProgramAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        vm.StatusMessage.Should().Be("evil.exe: ended.");
    }

    [Fact]
    public void The_Forensics_Page_Offers_No_End_Button_When_The_Program_Cannot_Be_Ended()
    {
        var incident = new TripwireIncident(1, DateTime.UtcNow, DateTime.UtcNow, _documents, TripwireTrigger.RandomContents,
            Array.Empty<TripwireFile>(), 25, null, null, null);
        var tripwire = new Mock<IRansomwareTripwire>();
        tripwire.SetupGet(t => t.Folders).Returns(new[] { _documents });
        tripwire.Setup(t => t.GetIncidents()).Returns(new[] { incident });
        tripwire.Setup(t => t.CannotEnd(1)).Returns("the program was not found");

        var vm = new ForensicsViewModel(null, tripwire: tripwire.Object);

        vm.EndTripwireProgramCommand.CanExecute(null).Should().BeFalse();
        vm.SelectedTripwireAlarm!.ProgramText.Should().Be("Not found");
    }

    // ------------------------------------------------------------------ review fixes (PR #23)

    [Fact]
    public void A_Program_That_Only_Had_The_Files_Open_Is_Named_But_Never_Offered_To_End()
    {
        var backup = new TripwireProgram(4343, 77, "backup.exe", null, TripwireAttribution.HeldFilesOpen);
        using var service = Service(writers: new FakeWriters { HeldBy = backup });

        Raise(service);

        var incident = service.GetIncidents().Single();
        incident.Program!.Name.Should().Be("backup.exe");
        incident.Program.How.Should().Be(TripwireAttribution.HeldFilesOpenUnconfirmed, "nothing shows it wrote the files");
        service.CannotEnd(incident.Id).Should().Contain("only had the files open");
        TripwireService.NoticeText(incident).Should().Contain("not confirmed");
    }

    [Fact]
    public async Task The_Writer_Is_Found_When_It_Finished_Before_The_First_File_Settled()
    {
        var files = Seed(_documents, 22, ".docx");
        var writers = new FakeWriters { Counters = new[] { new WriterCount(200, 2, "evil.exe", 5000) } };
        using var service = Service(writers: writers);
        foreach (var file in files)
        {
            File.WriteAllBytes(file, RandomBytes(4096));
            service.Observe(new TripwireChange(TripwireChangeKind.Changed, file)); // as the watcher would
        }

        writers.Counters = new[] { new WriterCount(200, 2, "evil.exe", 50_000_000) }; // all written before anything settled

        await PumpAsync(service, () => service.GetIncidents().Count > 0);

        var program = service.GetIncidents().Single().Program;
        program!.Name.Should().Be("evil.exe", "its writes are compared with what it had written before the first change");
        program.How.Should().Be(TripwireAttribution.MostWrites);
    }

    [Fact]
    public async Task Changes_Seen_More_Than_A_Minute_Apart_Are_Not_One_Burst_Even_When_Read_Together()
    {
        var now = DateTime.UtcNow;
        var files = Seed(_documents, 20, ".docx");
        using var service = Service(clock: () => now, writers: new FakeWriters());
        foreach (var file in files.Take(10))
        {
            File.WriteAllBytes(file, RandomBytes(4096));
            service.Observe(new TripwireChange(TripwireChangeKind.Changed, file));
        }

        now = now.AddSeconds(70); // polling fell behind
        foreach (var file in files.Skip(10))
        {
            File.WriteAllBytes(file, RandomBytes(4096));
            service.Observe(new TripwireChange(TripwireChangeKind.Changed, file));
        }

        now = now.AddSeconds(1);
        await service.PollOnceAsync(CancellationToken.None);

        service.GetIncidents().Should().BeEmpty("only 10 changes fall in any minute");
    }

    [Fact]
    public async Task An_Overflow_Replay_Never_Holds_Back_What_Was_Queued_And_Every_File_Is_Read()
    {
        var offset = TimeSpan.Zero;
        var files = Seed(_documents, 8, ".docx");
        foreach (var file in files)
        {
            File.WriteAllBytes(file, RandomBytes(4096));
        }

        using var service = new TripwireService(
            _notices.Object, null, null, new[] { _documents }, _logFile, TripwireThresholds.Default with { MinFiles = 8 }, Fast, null,
            () => DateTime.UtcNow + offset, true, new FakeWriters(), (_, _, _) => Task.FromResult((true, "ended")), _ => false)
        {
            PendingLimit = 5,
        };
        foreach (var file in files)
        {
            service.Observe(new TripwireChange(TripwireChangeKind.Changed, file)); // 5 fit, the rest overflow
        }

        for (var i = 0; i < 6 && service.GetIncidents().Count == 0; i++)
        {
            offset += TimeSpan.FromSeconds(1);
            await service.PollOnceAsync(CancellationToken.None);
        }

        service.GetIncidents().Should().ContainSingle().Which.FileCount.Should().Be(8);
    }

    [Fact]
    public void A_Flood_Of_New_Files_Does_Not_Sweep_The_Created_List_On_Every_Insert()
    {
        var now = DateTime.UtcNow;
        using var service = Service(clock: () => now, writers: new FakeWriters());

        for (var i = 0; i < TripwireService.MaxPending + 1000; i++)
        {
            service.Observe(new TripwireChange(TripwireChangeKind.Created, Path.Combine(_documents, $"new{i}.txt")));
        }

        service.CreatedSweeps.Should().BeLessThanOrEqualTo(1, "at most once a second, not once per file");
    }

    [Fact]
    public async Task After_An_Overflow_A_Folder_The_Live_Index_Does_Not_Cover_Is_Walked()
    {
        var files = Seed(_documents, 25, ".docx");
        foreach (var file in files)
        {
            File.WriteAllBytes(file, RandomBytes(4096));
        }

        var index = new Mock<INexusIndexerService>();
        index.Setup(i => i.GetLiveStatus()).Returns(new NexusLiveStatus(true, new[] { new NexusLiveRoot(@"Q:\", true, null) }, 0, null, null, null));
        index.Setup(i => i.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(NexusActivityReport.Empty);
        using var service = new TripwireService(
            _notices.Object, null, index.Object, new[] { _documents }, _logFile, TripwireThresholds.Default, Fast, null, null, true,
            new FakeWriters(), (_, _, _) => Task.FromResult((true, "ended")), _ => false);

        await service.CatchUpAsync(CancellationToken.None);
        // Every file the walk found is read before counting: a file written within the settle time before the walk
        // is due a poll later than the rest, so stopping at the first alarm (raised at 20) could miss the last few.
        await SettleAsync(service);

        service.GetIncidents().Should().ContainSingle().Which.FileCount.Should().Be(25);
        index.Verify(i => i.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>()), Times.Never, "the live index does not cover that folder");
    }

    [Fact]
    public void An_Alarm_Across_Drives_Offers_No_Folder_To_Open()
    {
        using var service = Service(writers: new FakeWriters());
        for (var i = 0; i < 20; i++)
        {
            service.Count(Hit(i % 2 == 0 ? $@"C:\d\{i}.docx" : $@"D:\p\{i}.jpg", DateTime.UtcNow));
        }

        var notice = Posted().Should().ContainSingle().Subject;
        notice.OpenPath.Should().BeNull();
        notice.Message.Should().Contain("in several places");
    }

    [Fact]
    public async Task A_Program_That_Had_Already_Ended_Is_Not_Recorded_As_Ended()
    {
        var memory = new Mock<IMemoryCleanerService>();
        memory.Setup(m => m.EndProcessAsync(4242, false, 99, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProcessActionResult(true, "Process 4242 has already ended") { AlreadyGone = true });

        var (ok, message) = await TripwireService.EnderFor(memory.Object)!(4242, 99, CancellationToken.None);

        ok.Should().BeFalse("Winhance did not end it");
        message.Should().Contain("already ended");
        (await new MemoryCleanerService().EndProcessAsync(int.MaxValue - 3, false, 1)).AlreadyGone.Should().BeTrue();
    }

    [Fact]
    public void A_Rename_Leaves_The_Window_A_Minute_After_It_Even_When_The_Same_Document_Is_Scrambled_Later()
    {
        var t0 = DateTime.UtcNow;
        var window = new TripwireWindow(TripwireThresholds.Default);
        window.Add(Hit(@"C:\d\x.docx", t0, scrambled: false, renamedTo: ".lock"));
        window.Add(Hit(@"C:\d\x.docx", t0.AddSeconds(59)));
        for (var i = 0; i < 19; i++)
        {
            window.Add(Hit($@"C:\d\{i}.docx", t0.AddSeconds(61), scrambled: false, renamedTo: ".lock"));
        }

        window.Evaluate(t0.AddSeconds(61)).Should().BeNull("only 19 renames happened in the last minute");
    }

    [Fact]
    public void An_MPEG_Transport_Stream_Is_Not_Taken_For_A_Scrambled_TypeScript_File()
    {
        var stream = RandomBytes(4096);
        for (var at = 0; at < stream.Length; at += 188)
        {
            stream[at] = 0x47;
        }

        TripwireFormats.LooksScrambled(".ts", stream, out _).Should().BeFalse("compressed video with its sync bytes");
        TripwireFormats.LooksScrambled(".ts", RandomBytes(4096), out _).Should().BeTrue("random bytes in place of source text still count");
    }

    [Fact]
    public void The_Tripwire_Page_Hears_When_Watching_Starts_And_Stops_And_Stopping_Twice_At_Once_Is_Safe()
    {
        using var service = Service(writers: new FakeWriters());
        var heard = 0;
        service.Changed += (_, _) => Interlocked.Increment(ref heard);

        service.StartWatching();
        heard.Should().Be(1);
        Parallel.For(0, 8, _ => service.StopWatching()); // the loop's end and Dispose after a shutdown timeout

        service.IsWatching.Should().BeFalse();
        heard.Should().Be(2);
    }

    // ------------------------------------------------------------------ helpers

    private TripwireService Service(
        Func<DateTime>? clock = null,
        ITripwireWriters? writers = null,
        Func<int, long, CancellationToken, Task<(bool Ok, string Message)>>? end = null) =>
        new(_notices.Object, null, null, new[] { _documents, _pictures }, _logFile, TripwireThresholds.Default, Fast, null, clock, true,
            writers ?? new FakeWriters(), end ?? ((_, _, _) => Task.FromResult((true, "ended"))), _ => false);

    /// <summary>Raises an alarm directly (no files): a change seen, then 20 hits now.</summary>
    private static void Raise(TripwireService service)
    {
        service.Observe(new TripwireChange(TripwireChangeKind.Changed, @"C:\d\0.docx"));
        for (var i = 0; i < 20; i++)
        {
            service.Count(Hit($@"C:\d\{i}.docx", DateTime.UtcNow));
        }
    }

    private static TripwireHit Hit(string path, DateTime time, bool scrambled = true, string? renamedTo = null) =>
        new(path, new TripwireFile(path, null, time, 7.95, 4096, "test"), scrambled, renamedTo);

    private List<Notice> Posted()
    {
        lock (_posted)
        {
            return _posted.ToList();
        }
    }

    /// <summary>Files with realistic contents for their kind, written before watching starts.</summary>
    private List<string> Seed(string folder, int count, params string[] extensions)
    {
        var list = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var ext = extensions[i % extensions.Length];
            var path = Path.Combine(folder, $"file{i:000}{ext}");
            File.WriteAllBytes(path, ContentFor(ext));
            list.Add(path);
        }

        return list;
    }

    private byte[] ContentFor(string ext)
    {
        switch (ext)
        {
            case ".txt":
            case ".csv":
                return Encoding.UTF8.GetBytes(Text(4000));
            case ".dat":
                return RandomBytes(5000);
            case ".docx":
            case ".xlsx":
                return Zipped(6000);
            default:
                var bytes = RandomBytes(6000);
                HeaderFor(ext).CopyTo(bytes, 0);
                return bytes;
        }
    }

    private static byte[] HeaderFor(string ext) => ext switch
    {
        ".zip" or ".docx" or ".xlsx" => new byte[] { 0x50, 0x4B, 0x03, 0x04 },
        ".jpg" => new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 },
        ".png" => new byte[] { 0x89, 0x50, 0x4E, 0x47 },
        ".mp4" => new byte[] { 0, 0, 0, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p' },
        ".pdf" => Encoding.ASCII.GetBytes("%PDF-1.7\n"),
        _ => Array.Empty<byte>(),
    };

    /// <summary>A zip-based document: its header, then compressed (random-looking) data.</summary>
    private byte[] Zipped(int size)
    {
        var bytes = RandomBytes(size);
        HeaderFor(".zip").CopyTo(bytes, 0);
        return bytes;
    }

    private byte[] RandomBytes(int count)
    {
        var bytes = new byte[count];
        _random.NextBytes(bytes);
        return bytes;
    }

    private string Text(int length)
    {
        var words = new[] { "the", "quarterly", "report", "shows", "revenue", "grew", "and", "costs", "fell", "in", "every", "region", "\n" };
        var sb = new StringBuilder();
        while (sb.Length < length)
        {
            sb.Append(words[_random.Next(words.Length)]).Append(' ');
        }

        return sb.ToString();
    }

    private static async Task WaitAsync(Func<bool> done, int seconds = 60)
    {
        var watch = Stopwatch.StartNew();
        while (!done() && watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            await Task.Delay(50);
        }
    }

    /// <summary>Polls until <paramref name="done"/> or a timeout.</summary>
    private static async Task PumpAsync(TripwireService service, Func<bool> done, int seconds = 60)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            await service.PollOnceAsync(CancellationToken.None);
            if (done())
            {
                return;
            }

            await Task.Delay(50);
        }
    }

    /// <summary>Polls until every change seen has been read and nothing new came for a while.</summary>
    private static async Task SettleAsync(TripwireService service)
    {
        var quiet = Stopwatch.StartNew();
        var total = Stopwatch.StartNew();
        while (total.Elapsed < TimeSpan.FromSeconds(60))
        {
            await service.PollOnceAsync(CancellationToken.None);
            if (service.PendingCount > 0)
            {
                quiet.Restart();
            }
            else if (quiet.Elapsed > TimeSpan.FromSeconds(1.5))
            {
                return;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"The tripwire did not settle in 60 s: {service.PendingCount} change(s) still wait to be read.");
    }

    private sealed class FakeWriters : ITripwireWriters
    {
        /// <summary>The program every file is held by, or null for none.</summary>
        public TripwireProgram? HeldBy { get; init; }

        /// <summary>Returns <see cref="HeldBy"/> even when it may not be named (to test the end guard).</summary>
        public bool AllowAny { get; init; }

        public IReadOnlyList<WriterCount>? Counters { get; set; } = Array.Empty<WriterCount>();

        public Action? OnCountersRead { get; set; }

        public IReadOnlyList<TripwireProgram> Holders(string path) =>
            HeldBy is { } p && (AllowAny || TripwireWriters.CanBeWriter(p.ProcessId, p.Name)) ? new[] { p } : Array.Empty<TripwireProgram>();

        /// <summary><see cref="HeldBy"/> also wrote: it has written nothing at the first count and 50 MB at every later one.</summary>
        public bool HolderWrites { get; init; }

        private int _reads;

        public IReadOnlyList<WriterCount>? WriteCounters()
        {
            if (HolderWrites && HeldBy is { } p)
            {
                return new[] { new WriterCount(p.ProcessId, p.StartTime, p.Name, Interlocked.Increment(ref _reads) == 1 ? 0UL : 50_000_000UL) };
            }

            var now = Counters;
            OnCountersRead?.Invoke();
            OnCountersRead = null;
            return now;
        }

        public string? PathOf(int processId) => null;
    }
}
