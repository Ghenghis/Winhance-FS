using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D1 (OCR language picker) and D2 (more formats for Inside files: old Office, mail, zip listing, photo details,
/// music tags), through the real engine and the Inside files panel.
/// </summary>
[Collection("NexusEngine")]
public sealed class ContentFormatsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-formats-" + Guid.NewGuid().ToString("N")[..10]);

    public ContentFormatsTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Old_Office_Mail_Zip_And_Music_Files_Are_Found_By_Their_Words()
    {
        var docs = Path.Combine(_dir, "docs");
        Directory.CreateDirectory(docs);
        // Old Office files and an Outlook message, written by Windows' own compound-file code (the engine's fixtures).
        var fixtures = Path.Combine(FindRepo(), "src", "nexus_core", "tests", "fixtures", "d2");
        foreach (var ext in new[] { "doc", "xls", "ppt", "msg" })
        {
            File.Copy(Path.Combine(fixtures, "windows-written." + ext), Path.Combine(docs, "sample." + ext));
        }

        File.WriteAllText(Path.Combine(docs, "invite.eml"),
            "From: =?UTF-8?B?w4lsb2RpZQ==?= <elodie@example.org>\r\nTo: bob@example.org\r\nSubject: =?ISO-8859-1?Q?Caf=E9_meeting?=\r\n" +
            "Content-Type: text/plain; charset=utf-8\r\nContent-Transfer-Encoding: quoted-printable\r\n\r\nBring the Gr=C3=BCffelo slides.\r\n");
        using (var zip = ZipFile.Open(Path.Combine(docs, "backup.zip"), ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("holiday/kangaroo-island.jpg");
            using var w = new StreamWriter(entry.Open());
            w.Write("not read");
        }

        File.WriteAllBytes(Path.Combine(docs, "song.mp3"), Mp3("Nocturne in Teal", "Ada Quartet"));

        var service = new ContentSearchService(indexFilePath: Path.Combine(_dir, "index.bin"));
        var built = await service.BuildAsync(new[] { docs }, ocr: false);
        built.Ok.Should().BeTrue(built.Error);
        built.Failed.Should().Be(0, string.Join("; ", built.Problems));
        built.Files.Should().Be(7);

        (await Names(service, "quarterly ledger")).Should().Equal("sample.doc");
        (await Names(service, "zephyr turbine")).Should().Equal("sample.xls");
        (await Names(service, "pelican roadmap")).Should().Equal("sample.ppt");
        (await Names(service, "engine gears")).Should().Equal("sample.msg");
        (await Names(service, "café grüffelo")).Should().Equal("invite.eml");
        (await Names(service, "élodie")).Should().Equal("invite.eml");
        (await Names(service, "kangaroo")).Should().Equal("backup.zip");
        (await Names(service, "teal quartet")).Should().Equal("song.mp3");

        (await Names(service, "gears", ContentKind.Mail)).Should().Equal("sample.msg");
        (await Names(service, "kangaroo", ContentKind.Archive)).Should().Equal("backup.zip");
        (await Names(service, "quartet", ContentKind.Media)).Should().Equal("song.mp3");
        (await Names(service, "quartet", ContentKind.Office)).Should().BeEmpty();
        var hit = (await service.SearchAsync(new ContentSearchQuery("teal"))).Hits.Single();
        hit.Kind.Should().Be(ContentKind.Media);
        new ContentRow(hit).KindText.Should().Be("Music");
    }

    [Fact]
    public async Task The_Ocr_Language_Is_Kept_Beside_The_Index_And_Sent_With_Every_Build()
    {
        var index = Path.Combine(_dir, "index.bin");
        var service = new ContentSearchService(indexFilePath: index);
        service.OcrLanguage.Should().BeNull("Windows' default until one is picked");
        service.SettingsFilePath.Should().Be(Path.Combine(_dir, "index.settings.json"));

        service.SetOcrLanguage(" de-DE ");
        service.OcrLanguage.Should().Be("de-DE");
        new ContentSearchService(indexFilePath: index).OcrLanguage.Should().Be("de-DE", "the choice is saved");

        using (var request = JsonDocument.Parse(ContentSearchService.BuildRequest(index, new[] { @"C:\Docs" }, true, "de-DE")))
        {
            request.RootElement.GetProperty("ocrLanguage").GetString().Should().Be("de-DE");
            request.RootElement.GetProperty("ocr").GetBoolean().Should().BeTrue();
        }

        service.SetOcrLanguage(null);
        new ContentSearchService(indexFilePath: index).OcrLanguage.Should().BeNull();

        File.WriteAllText(service.SettingsFilePath, "not json");
        new ContentSearchService(indexFilePath: index).OcrLanguage.Should().BeNull("a damaged settings file means the default");

        // The engine reports the installed languages, the default one and the engine used.
        var status = await service.GetStatusAsync(checkOcr: true);
        if (status.OcrAvailable == true)
        {
            status.OcrLanguages.Should().NotBeEmpty();
            status.OcrLanguages.Should().Contain(status.OcrDefaultLanguage);
            status.OcrEngine.Should().Contain("Windows");
        }

        var parsed = ContentSearchService.ParseStatus("""
            {"ok":true,"exists":false,"folders":[],"files":0,"ocrAvailable":true,"ocrLanguages":["en-US","de-DE"],"ocrDefaultLanguage":"en-US","ocrEngine":"Windows OCR (Windows.Media.Ocr)"}
            """);
        parsed.OcrDefaultLanguage.Should().Be("en-US");
        parsed.OcrEngine.Should().Be("Windows OCR (Windows.Media.Ocr)");
        parsed.OcrEngineNote.Should().BeNull();
    }

    /// <summary>
    /// Plan D1: on a PC or copy without Windows' newer text recognition (this test process has no package identity),
    /// the engine reports that the classic Windows OCR is used and why the newer one is not; the panel shows both.
    /// The handwriting check of the newer engine needs a Copilot+ PC with the Setup install (not here).
    /// </summary>
    [Fact]
    public async Task Without_The_Newer_Engine_The_Classic_One_Is_Used_And_The_Reason_Shown()
    {
        var dir = Directory.CreateTempSubdirectory("wfs-d1-");
        try
        {
            var status = await new ContentSearchService(indexFilePath: Path.Combine(dir.FullName, "content.bin")).GetStatusAsync(checkOcr: true);
            if (status.Error != null && status.OcrEngine == null)
            {
                return; // no engine DLL in this build
            }

            status.OcrEngine.Should().Be("Windows OCR (Windows.Media.Ocr)");
            status.OcrEngineNote.Should().StartWith("Windows AI text recognition not used: ")
                .And.Match(n => n.Contains("package identity") || n.Contains("32-bit") || n.Contains("turned off"));
        }
        finally
        {
            dir.Delete(true);
        }

        var parsed = ContentSearchService.ParseStatus("""
            {"ok":true,"exists":false,"folders":[],"files":0,"ocrAvailable":true,"ocrLanguages":["en-US"],"ocrDefaultLanguage":"en-US","ocrEngine":"Windows OCR (Windows.Media.Ocr)","ocrEngineNote":"Windows AI text recognition not used: not on this PC (it needs a Copilot+ PC)"}
            """);
        parsed.OcrEngineNote.Should().Contain("Copilot+");
        var service = new Mock<IContentSearchService>();
        service.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(parsed);
        var vm = new ContentSearchViewModel(service.Object);
        await vm.LoadAsync();
        vm.OcrInfo.Should().Be("OCR languages on this PC: en-US (Windows OCR (Windows.Media.Ocr)). Windows AI text recognition not used: not on this PC (it needs a Copilot+ PC)");
    }

    [Fact]
    public async Task The_Panel_Lists_The_Installed_Ocr_Languages_And_Saves_The_Choice()
    {
        var service = new Mock<IContentSearchService>();
        string? picked = null;
        service.SetupGet(s => s.OcrLanguage).Returns(() => picked);
        service.Setup(s => s.SetOcrLanguage(It.IsAny<string?>())).Callback<string?>(l => picked = l);
        service.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ContentIndexStatus.None() with { OcrAvailable = true, OcrLanguages = new[] { "en-US", "de-DE" }, OcrDefaultLanguage = "en-US" });
        var vm = new ContentSearchViewModel(service.Object);
        await vm.LoadAsync();

        vm.OcrLanguages.Select(c => c.Tag).Should().Equal(null, "en-US", "de-DE");
        vm.OcrLanguages[0].Label.Should().StartWith("Windows default").And.Contain("en-US");
        vm.OcrLanguages[2].Label.Should().Contain("(de-DE)");
        vm.SelectedOcrLanguage!.Tag.Should().BeNull();
        service.Verify(s => s.SetOcrLanguage(It.IsAny<string?>()), Times.Never, "showing the list picks nothing");

        vm.SelectedOcrLanguage = vm.OcrLanguages[2];
        picked.Should().Be("de-DE");
        vm.StatusMessage.Should().Contain("Build Index");

        // Shown again later: the saved choice is selected; one no longer installed is listed and says so.
        var again = new ContentSearchViewModel(service.Object);
        await again.LoadAsync();
        again.SelectedOcrLanguage!.Tag.Should().Be("de-DE");
        ContentSearchViewModel.OcrChoices(new[] { "en-US" }, "en-US", "fr-FR").Last().Label.Should().Contain("not installed");
    }

    [Fact]
    public void The_Kind_Filter_Has_Mail_Music_And_Archives()
    {
        var vm = new ContentSearchViewModel(null);
        vm.KindFilter = "Mail (.eml, .msg)";
        vm.Kinds().Should().Equal(ContentKind.Mail);
        vm.KindFilter = "Music and videos (tags)";
        vm.Kinds().Should().Equal(ContentKind.Media);
        vm.KindFilter = "Zip archives (file names)";
        vm.Kinds().Should().Equal(ContentKind.Archive);

        ContentRow Row(string name, ContentKind kind) => new(new ContentHit(@"C:\x\" + name, name, 1, DateTime.MinValue, kind, 1, string.Empty, null));
        Row("a.msg", ContentKind.Mail).KindText.Should().Be("Mail");
        Row("a.zip", ContentKind.Archive).KindText.Should().Be("Zip");
        Row("a.mp4", ContentKind.Media).KindText.Should().Be("Video");
        Row("a.flac", ContentKind.Media).KindText.Should().Be("Music");
        ContentSearchService.ParseSearch("""{"ok":true,"total":1,"words":[],"hits":[{"path":"C:\\a.eml","name":"a.eml","size":1,"kind":"mail"}]}""")
            .Hits.Single().Kind.Should().Be(ContentKind.Mail);
    }

    private static async Task<List<string>> Names(IContentSearchService s, string q, params ContentKind[] kinds) =>
        (await s.SearchAsync(new ContentSearchQuery(q) { Kinds = kinds })).Hits.Select(h => h.Name).ToList();

    /// <summary>An MP3 with an ID3v2.3 tag (title and artist) and one empty audio frame.</summary>
    private static byte[] Mp3(string title, string artist)
    {
        static byte[] Frame(string id, string text)
        {
            var body = new byte[] { 3 }.Concat(Encoding.UTF8.GetBytes(text)).ToArray();
            var size = BitConverter.GetBytes(body.Length);
            Array.Reverse(size);
            return Encoding.ASCII.GetBytes(id).Concat(size).Concat(new byte[2]).Concat(body).ToArray();
        }

        var frames = Frame("TIT2", title).Concat(Frame("TPE1", artist)).ToArray();
        var n = frames.Length;
        var header = Encoding.ASCII.GetBytes("ID3").Concat(new byte[] { 3, 0, 0, (byte)((n >> 21) & 0x7F), (byte)((n >> 14) & 0x7F), (byte)((n >> 7) & 0x7F), (byte)(n & 0x7F) });
        return header.Concat(frames).Concat(new byte[] { 0xFF, 0xFB, 0x90, 0x00 }).Concat(new byte[400]).ToArray();
    }

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Winhance.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
