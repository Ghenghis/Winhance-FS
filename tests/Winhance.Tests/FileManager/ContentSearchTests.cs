using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>2.0.0: search inside files (content index with on-device OCR).</summary>
[Collection("NexusEngine")]
public sealed class ContentSearchTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "wfs-content-" + Guid.NewGuid().ToString("N")[..10]);

    public ContentSearchTests()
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

    // ----- parsing the engine's replies -----

    [Fact]
    public void Engine_Replies_Are_Parsed()
    {
        var t = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var search = ContentSearchService.ParseSearch($$"""
            {"ok":true,"total":7,"words":["acme"],"hits":[
              {"path":"C:\\Docs\\a.pdf","name":"a.pdf","size":2048,"modified":{{t}},"kind":"pdf","score":3.5,"snippet":"Acme Corp invoice","note":"scanned; read with OCR"}]}
            """);
        search.HasIndex.Should().BeTrue();
        search.Total.Should().Be(7);
        search.Words.Should().Equal("acme");
        var hit = search.Hits.Single();
        hit.Should().Be(new ContentHit(@"C:\Docs\a.pdf", "a.pdf", 2048, DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, ContentKind.Pdf, 3.5, "Acme Corp invoice", "scanned; read with OCR"));
        hit.Folder.Should().Be(@"C:\Docs");

        // "modified" is signed Unix seconds (before 1970 is negative, 1970-01-01 is 0); null or missing means unknown
        var dated = ContentSearchService.ParseSearch("""
            {"ok":true,"total":4,"words":[],"hits":[
              {"path":"C:\\a","name":"a","size":1,"modified":-86400,"kind":"text"},
              {"path":"C:\\b","name":"b","size":1,"modified":0,"kind":"text"},
              {"path":"C:\\c","name":"c","size":1,"modified":null,"kind":"text"},
              {"path":"C:\\d","name":"d","size":1,"kind":"text"}]}
            """).Hits;
        dated.Select(h => h.Modified).Should().Equal(
            DateTimeOffset.FromUnixTimeSeconds(-86400).LocalDateTime,
            DateTimeOffset.FromUnixTimeSeconds(0).LocalDateTime,
            DateTime.MinValue,
            DateTime.MinValue);

        var none = ContentSearchService.ParseSearch("""{"ok":false,"noIndex":true,"error":"There is no content index yet."}""");
        none.HasIndex.Should().BeFalse();
        none.Error.Should().Contain("no content index");

        var status = ContentSearchService.ParseStatus($$"""
            {"ok":true,"exists":true,"folders":["C:\\Docs"],"files":12,"built":{{t}},"ocr":false,"readWithOcr":3,"unreadable":1,"bytes":4096,"ocrAvailable":true,"ocrLanguages":["en-US","de-DE"]}
            """);
        status.Should().BeEquivalentTo(new ContentIndexStatus(true, new[] { @"C:\Docs" }, 12, DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime, false, 3, 1, 4096, true, new[] { "en-US", "de-DE" }, null));
        ContentSearchService.ParseStatus("""{"ok":true,"exists":false,"folders":[],"files":0}""").OcrAvailable.Should().BeNull();

        var build = ContentSearchService.ParseBuild("""{"ok":true,"files":10,"read":4,"reused":6,"removed":1,"failed":1,"onlineOnly":2,"ocrRead":3,"seconds":1.5,"problems":["C:\\x.pdf: encrypted"]}""");
        build.Should().BeEquivalentTo(new ContentBuildResult(true, false, 10, 4, 6, 1, 1, 2, 3, 1.5, new[] { @"C:\x.pdf: encrypted" }, null));
        ContentSearchService.ParseBuild("""{"ok":false,"cancelled":true,"error":"cancelled"}""").Cancelled.Should().BeTrue();
        ContentSearchService.ParseBuild("not json").Error.Should().Contain("Unexpected");
    }

    // ----- the real engine -----

    [Fact]
    public async Task Documents_Text_And_Office_Files_Are_Found_By_Their_Words()
    {
        var docs = Path.Combine(_dir, "docs");
        Directory.CreateDirectory(Path.Combine(docs, "sub"));
        File.WriteAllText(Path.Combine(docs, "meeting.txt"), "Agenda: quarterly budget review with the Orion team.");
        File.WriteAllText(Path.Combine(docs, "sub", "notes.md"), "Orion launch checklist\n- book the venue");
        WriteDocx(Path.Combine(docs, "lease.docx"), "This tenancy agreement for the flat on Baker Street starts in March.");
        WriteXlsx(Path.Combine(docs, "costs.xlsx"), "Catering deposit");

        var service = new ContentSearchService(indexFilePath: Path.Combine(_dir, "index.bin"));
        (await service.GetStatusAsync()).Exists.Should().BeFalse();
        (await service.SearchAsync(new ContentSearchQuery("orion"))).HasIndex.Should().BeFalse();

        var progress = new List<ContentBuildProgress>();
        var built = await service.BuildAsync(new[] { docs }, ocr: false, new Progress<ContentBuildProgress>(progress.Add));
        built.Ok.Should().BeTrue(built.Error);
        built.Files.Should().Be(4);
        built.Failed.Should().Be(0, string.Join("; ", built.Problems));

        (await Names(service, "orion")).Should().BeEquivalentTo("meeting.txt", "notes.md");
        (await Names(service, "tenancy baker")).Should().Equal("lease.docx");
        (await Names(service, "catering")).Should().Equal("costs.xlsx");
        (await Names(service, "\"budget review\"")).Should().Equal("meeting.txt");
        (await Names(service, "\"review budget\"")).Should().BeEmpty();
        (await Names(service, "orion", folder: Path.Combine(docs, "sub"))).Should().Equal("notes.md");
        (await Names(service, "orion", kinds: new[] { ContentKind.Office })).Should().BeEmpty();

        var lease = (await service.SearchAsync(new ContentSearchQuery("baker"))).Hits.Single();
        lease.Kind.Should().Be(ContentKind.Office);
        lease.Snippet.Should().Contain("Baker Street");

        // Plan C6: why a file matched, from the engine: every place its words appear.
        var preview = await service.PreviewAsync(Path.Combine(docs, "meeting.txt"), "orion budget");
        preview.Should().NotBeNull();
        preview!.Matches.Should().Be(2);
        preview.Places.Should().ContainSingle("both words are within one snippet").Which.Text.Should().Contain("budget");
        (await service.PreviewAsync(Path.Combine(docs, "not-indexed.txt"), "orion")).Should().BeNull();

        var status = await service.GetStatusAsync();
        status.Exists.Should().BeTrue();
        status.Files.Should().Be(4);
        status.Folders.Should().Equal(docs);

        // An update reads only what changed.
        File.WriteAllText(Path.Combine(docs, "new.txt"), "Orion follow-up");
        var again = await service.BuildAsync(new[] { docs }, ocr: false);
        (again.Read, again.Reused).Should().Be((1L, 4L));
        (await Names(service, "follow")).Should().Equal("new.txt");
    }

    [Fact]
    public async Task Pictures_And_Scanned_Pdfs_Are_Read_With_Windows_Ocr()
    {
        var service = new ContentSearchService(indexFilePath: Path.Combine(_dir, "index.bin"));
        var ocr = await service.GetStatusAsync(checkOcr: true);
        if (ocr.OcrAvailable != true)
        {
            // This Windows has no OCR language (the build then reports pictures as unread). Machines that must check
            // OCR set WINHANCE_REQUIRE_OCR=1.
            Environment.GetEnvironmentVariable("WINHANCE_REQUIRE_OCR").Should().NotBe("1", "OCR must be available here");
            return;
        }

        var pics = Path.Combine(_dir, "pics");
        Directory.CreateDirectory(pics);
        RunSta(() =>
        {
            File.WriteAllBytes(Path.Combine(pics, "receipt.png"), RenderText("Receipt from Contoso Hardware", new PngBitmapEncoder()));
            var jpeg = RenderText("Warranty card for Fabrikam toaster", new JpegBitmapEncoder { QualityLevel = 95 }, out var w, out var h);
            File.WriteAllBytes(Path.Combine(pics, "scan.pdf"), ImagePdf(jpeg, w, h));
        });

        // Without OCR the pictures are not read...
        var off = await service.BuildAsync(new[] { pics }, ocr: false);
        off.Ok.Should().BeTrue(off.Error);
        (await Names(service, "contoso")).Should().BeEmpty();

        // ...and they are read once it is on, though the files did not change.
        var built = await service.BuildAsync(new[] { pics }, ocr: true);
        built.Ok.Should().BeTrue(built.Error);
        built.Failed.Should().Be(0, string.Join("; ", built.Problems));
        built.OcrRead.Should().Be(2);

        var receipt = (await service.SearchAsync(new ContentSearchQuery("contoso hardware"))).Hits.Single();
        receipt.Name.Should().Be("receipt.png");
        receipt.Kind.Should().Be(ContentKind.Image);
        // Plan D1: the note names the language the picture was read in.
        receipt.Note.Should().Be(ocr.OcrDefaultLanguage is { } language ? $"read with OCR ({language})" : "read with OCR");
        receipt.Snippet.Should().Contain("Contoso Hardware");

        var scan = (await service.SearchAsync(new ContentSearchQuery("fabrikam toaster"))).Hits.Single();
        scan.Name.Should().Be("scan.pdf");
        scan.Note.Should().Contain("OCR");

        (await service.GetStatusAsync()).ReadWithOcr.Should().Be(2);

        // Turning OCR off later keeps what was already read (nothing is read again).
        var later = await service.BuildAsync(new[] { pics }, ocr: false);
        (later.Read, later.Reused).Should().Be((0L, 2L));
        (await Names(service, "contoso")).Should().Equal("receipt.png");
    }

    private static async Task<List<string>> Names(IContentSearchService s, string q, string? folder = null, ContentKind[]? kinds = null) =>
        (await s.SearchAsync(new ContentSearchQuery(q) { Folder = folder, Kinds = kinds })).Hits.Select(h => h.Name).ToList();

    private static void WriteDocx(string path, string text)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Entry(zip, "[Content_Types].xml", "<Types/>");
        Entry(zip, "word/document.xml", $"<w:document xmlns:w=\"x\"><w:body><w:p><w:r><w:t>{text}</w:t></w:r></w:p></w:body></w:document>");
    }

    private static void WriteXlsx(string path, string text)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Entry(zip, "[Content_Types].xml", "<Types/>");
        Entry(zip, "xl/sharedStrings.xml", $"<sst><si><t>{text}</t></si><si><t>42</t></si></sst>");
    }

    private static void Entry(ZipArchive zip, string name, string text)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write(text);
    }

    private static void RunSta(Action action)
    {
        Exception? error = null;
        var t = new Thread(() =>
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
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null)
        {
            throw new InvalidOperationException("Rendering failed", error);
        }
    }

    private static byte[] RenderText(string text, BitmapEncoder encoder) => RenderText(text, encoder, out _, out _);

    /// <summary>Black text on white, as a scanner or screenshot would give.</summary>
    private static byte[] RenderText(string text, BitmapEncoder encoder, out int width, out int height)
    {
        var formatted = new FormattedText(text, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI"), 48, Brushes.Black, 1.0);
        width = (int)formatted.Width + 80;
        height = (int)formatted.Height + 80;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, width, height));
            dc.DrawText(formatted, new Point(40, 40));
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>A one-page PDF holding only a JPEG picture: a scan, with no text for a PDF reader.</summary>
    private static byte[] ImagePdf(byte[] jpeg, int width, int height)
    {
        var content = Encoding.ASCII.GetBytes($"q {width} 0 0 {height} 0 0 cm /Im0 Do Q");
        var objects = new List<byte[]>
        {
            Encoding.ASCII.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"),
            Encoding.ASCII.GetBytes("<< /Type /Pages /Kids [3 0 R] /Count 1 >>"),
            Encoding.ASCII.GetBytes($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {width} {height}] /Resources << /XObject << /Im0 4 0 R >> >> /Contents 5 0 R >>"),
            Stream($"<< /Type /XObject /Subtype /Image /Width {width} /Height {height} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>", jpeg),
            Stream($"<< /Length {content.Length} >>", content),
        };
        using var ms = new MemoryStream();
        void Write(string s) => ms.Write(Encoding.ASCII.GetBytes(s));
        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(ms.Position);
            Write($"{i + 1} 0 obj\n");
            ms.Write(objects[i]);
            Write("\nendobj\n");
        }

        var xref = ms.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets)
        {
            Write($"{o:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return ms.ToArray();

        static byte[] Stream(string dict, byte[] data) =>
            Encoding.ASCII.GetBytes(dict + "\nstream\n").Concat(data).Concat(Encoding.ASCII.GetBytes("\nendstream")).ToArray();
    }

    // ----- the Inside files panel -----

    private static ContentHit Hit(string path, ContentKind kind = ContentKind.Text, string? note = null) =>
        new(path, Path.GetFileName(path), 1536, new DateTime(2026, 11, 30, 9, 15, 0), kind, 1, "…the quarterly budget…", note);

    private (ContentSearchViewModel Vm, Mock<IContentSearchService> Service) Panel(ContentIndexStatus? status = null)
    {
        var service = new Mock<IContentSearchService>();
        service.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(status ?? ContentIndexStatus.None());
        var vm = new ContentSearchViewModel(service.Object)
        {
            SearchDelay = TimeSpan.Zero,
            Now = () => new DateTime(2026, 11, 30, 12, 0, 0),
        };
        return (vm, service);
    }

    [Fact]
    public async Task The_Panel_Shows_What_The_Index_Holds()
    {
        var status = new ContentIndexStatus(true, new[] { @"C:\Docs", @"D:\Notes" }, 1234, new DateTime(2026, 11, 30, 11, 50, 0), true, 12, 0, 1 << 20, true, new[] { "en-US" }, null);
        var (vm, _) = Panel(status);
        await vm.LoadAsync();

        vm.Folders.Should().Equal(@"C:\Docs", @"D:\Notes");
        vm.IndexSummary.Should().Be("1,234 files in 2 folders, 12 read with OCR, updated 10 min ago");
        vm.OcrInfo.Should().Contain("en-US");
        vm.FoldersChanged.Should().BeFalse();

        var (noOcr, _) = Panel(status with { OcrAvailable = false });
        await noOcr.LoadAsync();
        noOcr.OcrInfo.Should().Contain("no OCR language");
    }

    [Fact]
    public void Folders_Are_Checked_When_Added()
    {
        var (vm, _) = Panel();
        vm.NewFolder = _dir;
        vm.AddFolderCommand.Execute(null);
        vm.Folders.Should().Equal(_dir);
        vm.FoldersChanged.Should().BeTrue();
        vm.NewFolder.Should().BeEmpty();

        vm.NewFolder = _dir.ToUpperInvariant();
        vm.AddFolderCommand.Execute(null);
        vm.StatusMessage.Should().Contain("already in the list");

        var sub = Directory.CreateDirectory(Path.Combine(_dir, "sub")).FullName;
        vm.NewFolder = sub;
        vm.AddFolderCommand.Execute(null);
        vm.StatusMessage.Should().Contain("already included");

        vm.NewFolder = Path.Combine(_dir, "missing");
        vm.AddFolderCommand.Execute(null);
        vm.StatusMessage.Should().StartWith("Folder not found");
        vm.Folders.Should().HaveCount(1);

        // Empty box: the folder picker.
        vm.ChooseFolder = () => null;
        vm.AddFolderCommand.Execute(null);
        vm.Folders.Should().HaveCount(1);

        vm.SelectedFolder.Should().Be(_dir); // the folder just added is shown in the list box
        vm.RemoveFolderCommand.CanExecute(null).Should().BeTrue();
        vm.RemoveFolderCommand.Execute(null);
        vm.Folders.Should().BeEmpty();
        vm.SelectedFolder.Should().BeNull();
        vm.RemoveFolderCommand.CanExecute(null).Should().BeFalse();
    }

    [Fact]
    public async Task Typing_Searches_And_Lists_Files_With_Their_Snippet()
    {
        var (vm, service) = Panel();
        ContentSearchQuery? asked = null;
        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .Callback<ContentSearchQuery, CancellationToken>((q, _) => asked = q)
            .ReturnsAsync(new ContentSearchResult(new[] { Hit(@"C:\Docs\plan.docx", ContentKind.Office), Hit(@"C:\Docs\scan.pdf", ContentKind.Pdf, "scanned; read with OCR") }, 2, new[] { "budget" }, true, null));

        vm.KindFilter = "Documents (Office, PDF, RTF)";
        vm.Query = "budget";
        await vm.SearchNowAsync();

        asked!.Text.Should().Be("budget");
        asked.Kinds.Should().BeEquivalentTo(new[] { ContentKind.Office, ContentKind.Pdf, ContentKind.Rtf });
        vm.Results.Select(r => r.KindText).Should().Equal("DOCX", "PDF (scan)");
        vm.Results[0].Snippet.Should().Contain("quarterly budget");
        vm.Results[0].SizeText.Should().Be("1.5 KB");
        vm.Summary.Should().Be("2 files");
        vm.Selected.Should().BeSameAs(vm.Results[0]);

        string? opened = null;
        vm.StartShell = p => opened = p;
        vm.OpenCommand.Execute(null);
        opened.Should().Be(@"C:\Docs\plan.docx");
        string? browsed = null;
        vm.OpenInBrowser = f => browsed = f;
        vm.OpenFolderInBrowserCommand.Execute(null);
        vm.StatusMessage.Should().Be("That folder no longer exists");

        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResult(Array.Empty<ContentHit>(), 0, new[] { "zebra" }, true, null));
        vm.Query = "zebra";
        await vm.SearchNowAsync();
        vm.Results.Should().BeEmpty();
        vm.StatusMessage.Should().Contain("\"zebra\"");

        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ContentSearchResult.Failed("no index", hasIndex: false));
        await vm.SearchNowAsync();
        vm.StatusMessage.Should().Contain("Build Index");

        // a missing engine is reported as such, not as a missing index
        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ContentSearchResult.Failed("The search engine (nexus_core.dll) is missing", hasIndex: false) with { EngineUnavailable = true });
        await vm.SearchNowAsync();
        vm.StatusMessage.Should().Be("The search engine (nexus_core.dll) is missing");
    }

    [Fact]
    public async Task Only_Search_As_You_Type_May_Be_Dropped_For_A_Newer_Search()
    {
        var (vm, service) = Panel();
        var asked = new List<ContentSearchQuery>();
        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .Callback<ContentSearchQuery, CancellationToken>((q, _) => asked.Add(q))
            .ReturnsAsync(new ContentSearchResult(new[] { Hit(@"C:\Docs\a.txt", ContentKind.Text) }, 1, new[] { "budget" }, true, null));

        vm.Query = "budget"; // typed: replaceable
        await Task.Delay(50);
        await vm.SearchNowAsync(); // clicked: never dropped
        asked.Select(q => q.ReplacesPending).Should().Equal(true, false);
        vm.Results.Should().ContainSingle();

        // a manual search cancels a typed search still waiting out its delay
        vm.SearchDelay = TimeSpan.FromMinutes(5);
        vm.Query = "budget plan";
        await vm.SearchNowAsync();
        asked.Should().HaveCount(3);
        asked[2].ReplacesPending.Should().BeFalse();
    }

    [Fact]
    public async Task An_Older_Search_Finishing_Last_Does_Not_Replace_Newer_Results()
    {
        var (vm, service) = Panel();
        var slow = new TaskCompletionSource<ContentSearchResult>();
        service.Setup(s => s.SearchAsync(It.Is<ContentSearchQuery>(q => q.Text == "old"), It.IsAny<CancellationToken>())).Returns(slow.Task);
        service.Setup(s => s.SearchAsync(It.Is<ContentSearchQuery>(q => q.Text == "new"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResult(new[] { Hit(@"C:\Docs\new.txt", ContentKind.Text) }, 1, new[] { "new" }, true, null));

        vm.Query = "old";
        var older = vm.SearchNowAsync();
        vm.Query = "new";
        await vm.SearchNowAsync();
        slow.SetResult(new ContentSearchResult(new[] { Hit(@"C:\Docs\old.txt", ContentKind.Text) }, 1, new[] { "old" }, true, null));
        await older;

        vm.Results.Select(r => r.Hit.Path).Should().Equal(@"C:\Docs\new.txt");

        // editing the query invalidates a running search at once, before the new search's delay ends
        vm.SearchDelay = TimeSpan.FromMinutes(5);
        var slower = new TaskCompletionSource<ContentSearchResult>();
        service.Setup(s => s.SearchAsync(It.Is<ContentSearchQuery>(q => q.Text == "new"), It.IsAny<CancellationToken>())).Returns(slower.Task);
        var manual = vm.SearchNowAsync();
        vm.Query = "newer";
        slower.SetResult(new ContentSearchResult(new[] { Hit(@"C:\Docs\stale.txt", ContentKind.Text) }, 1, new[] { "new" }, true, null));
        await manual;
        vm.Results.Select(r => r.Hit.Path).Should().Equal(@"C:\Docs\new.txt");
    }

    [Fact]
    public async Task Building_Reads_The_Listed_Folders_And_Says_What_Happened()
    {
        var (vm, service) = Panel();
        await vm.BuildAsync();
        vm.StatusMessage.Should().Contain("Add at least one folder");

        IReadOnlyList<string>? folders = null;
        bool? ocr = null;
        service.Setup(s => s.BuildAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<bool>(), It.IsAny<IProgress<ContentBuildProgress>?>(), It.IsAny<CancellationToken>()))
            .Callback<IReadOnlyList<string>, bool, IProgress<ContentBuildProgress>?, CancellationToken>((f, o, _, _) => (folders, ocr) = (f, o))
            .ReturnsAsync(new ContentBuildResult(true, false, 120, 20, 100, 3, 2, 5, 4, 2.4, Array.Empty<string>(), null));
        vm.Folders.Add(_dir);
        vm.UseOcr = false;
        await vm.BuildAsync();

        folders.Should().Equal(_dir);
        ocr.Should().BeFalse();
        vm.IsBuilding.Should().BeFalse();
        vm.StatusMessage.Should().Be("Indexed 120 files in 2.4 s; 20 read, 100 unchanged; 4 with OCR; 3 gone; 2 could not be read; 5 online-only cloud files skipped (not downloaded).");

        ContentSearchViewModel.Describe(new ContentBuildResult(false, true, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), "cancelled"))
            .Should().StartWith("Stopped");
        ContentSearchViewModel.Describe(new ContentBuildResult(true, false, 3, 3, 0, 0, 2, 0, 0, 0.5, Array.Empty<string>(), null) { NoOcrLanguage = 1 })
            .Should().Be("Indexed 3 files in 0.5 s; 3 read; 1 could not be read; 1 picture not read: Windows has no OCR language for your languages.");
        ContentSearchViewModel.Describe(new ContentBuildResult(false, false, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), "Folder not found: X:\\"))
            .Should().Be("The index could not be built: Folder not found: X:\\");
    }

    [Fact]
    public void The_Search_Tab_Switches_Between_Names_And_Contents_And_The_Palette_Opens_It()
    {
        var vm = new FileManagerViewModel();
        var search = vm.FastSearchViewModel!;
        search.Content.Should().NotBeNull();
        search.IsNameMode.Should().BeTrue();

        vm.PaletteCommands().Single(c => c.Title == "Search Inside Files").Run();
        vm.IsSearchTabSelected.Should().BeTrue();
        search.IsContentMode.Should().BeTrue();
        search.IsNameMode.Should().BeFalse();

        search.IsNameMode = true;
        search.IsContentMode.Should().BeFalse();
    }
}
