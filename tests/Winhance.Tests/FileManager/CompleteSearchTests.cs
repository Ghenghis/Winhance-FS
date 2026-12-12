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
using Winhance.Core.Features.FileManager.Models;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;
using NexusSearchResult = Winhance.Core.Features.FileManager.Interfaces.NexusSearchResult;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D3, D4 and D13: one query syntax for names and contents, one search box with two groups of results, and
/// alerts for saved searches. Every index and list lives in a temporary folder; the user's own are never touched.
/// </summary>
[Collection("NexusEngine")]
public sealed class CompleteSearchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "winhance-complete-" + Guid.NewGuid().ToString("N"));

    public CompleteSearchTests() => Directory.CreateDirectory(_root);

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

    private string Write(string relative, string text)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // ----- D3: the same query in both modes -----

    [Fact]
    [Trait("Category", "Backend")]
    public async Task The_Same_Query_Works_For_File_Names_And_Inside_Files()
    {
        var docs = Path.Combine(_root, "docs");
        Write(@"docs\invoice march.txt", "the invoice for march");
        Write(@"docs\receipt april.txt", "a receipt for april");
        Write(@"docs\invoice draft.txt", "an invoice draft");
        Write(@"docs\invoice old.md", "an old invoice");
        Write(@"docs\sub\invoice june.txt", "the invoice for june");
        Write(@"docs\notes.txt", "nothing here");

        var names = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        names.IsAvailable.Should().BeTrue(names.UnavailableReason);
        await names.BuildIndexAsync(new[] { docs });
        var contents = new ContentSearchService(indexFilePath: Path.Combine(_root, "index", "content-index.bin"));
        (await contents.BuildAsync(new[] { docs }, ocr: false)).Ok.Should().BeTrue();

        async Task<(string[] Names, string[] Contents)> Both(string query)
        {
            var n = (await names.SearchAsync(query, 100)).Results.Select(r => r.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var c = await contents.SearchAsync(new ContentSearchQuery(query));
            c.Error.Should().BeNull(query);
            return (n, c.Hits.Select(h => h.Name).Order(StringComparer.OrdinalIgnoreCase).ToArray());
        }

        foreach (var (query, expected) in new[]
        {
            ("invoice OR receipt ext:txt NOT draft", new[] { "invoice june.txt", "invoice march.txt", "receipt april.txt" }),
            ("invoice | receipt ext:txt !draft", new[] { "invoice june.txt", "invoice march.txt", "receipt april.txt" }),
            ("invoice ext:md", new[] { "invoice old.md" }),
            ($"invoice \"folder:{Path.Combine(docs, "sub")}\"", new[] { "invoice june.txt" }),
            ("invoice size:<1kb dm:today !june !draft", new[] { "invoice march.txt", "invoice old.md" }),
            ("invoice dm:2001", Array.Empty<string>()),
        })
        {
            var (n, c) = await Both(query);
            n.Should().Equal(expected, $"the file names for \"{query}\"");
            c.Should().Equal(expected, $"the contents for \"{query}\"");
        }

        // A filter that is not understood is said in both modes.
        await names.Invoking(s => s.SearchAsync("invoice regex:(")).Should().ThrowAsync<InvalidOperationException>();
        (await contents.SearchAsync(new ContentSearchQuery("invoice regex:("))).Error.Should().Contain("Regular expression");
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task The_Engine_Matches_Single_Files_To_A_Query()
    {
        var engine = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        engine.IsAvailable.Should().BeTrue(engine.UnavailableReason);
        var items = new[]
        {
            new NexusMatchItem(@"C:\Users\me\Downloads\Invoice 12.pdf", false, 2048, DateTime.Now),
            new NexusMatchItem(@"C:\Users\me\Downloads\Invoice draft.pdf", false, 2048, DateTime.Now),
            new NexusMatchItem(@"C:\Users\me\Downloads\Receipt.PDF", false, 10, null),
            new NexusMatchItem(@"C:\Users\me\Downloads\invoice.txt", false, 10, null),
            new NexusMatchItem(@"C:\Users\me\Downloads\Invoices", true, 0, null),
        };

        (await engine.MatchAsync("invoice OR receipt ext:pdf !draft", items)).Should().Equal(0, 2);
        (await engine.MatchAsync("invoice dm:today", items)).Should().Equal(new[] { 0, 1 }, "only items whose date is known and today");
        (await engine.MatchAsync("invoice folder:", items)).Should().Equal(4);
        (await engine.MatchAsync(string.Empty, items)).Should().BeEmpty();
        await engine.Invoking(e => e.MatchAsync("regex:(", items)).Should().ThrowAsync<InvalidOperationException>();
    }

    // ----- D4: one search box, two groups -----

    [Fact]
    public async Task One_Query_Shows_Names_And_Inside_Files_In_Two_Groups()
    {
        var engine = new Mock<INexusIndexerService>();
        engine.Setup(e => e.IsAvailable).Returns(true);
        engine.Setup(e => e.HasIndex).Returns(true);
        engine.Setup(e => e.SearchAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<NexusSort>()))
            .ReturnsAsync((string q, int _, CancellationToken _, NexusSort _) => q.Length == 0
                ? new NexusSearchResult(0, 0, Array.Empty<NexusFileEntry>())
                : new NexusSearchResult(1, 1, new[] { new NexusFileEntry { Path = @"C:\Docs\budget 2026.xlsx", Name = "budget 2026.xlsx", Folder = @"C:\Docs", Size = 10 } }));
        var content = new Mock<IContentSearchService>();
        content.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ContentIndexStatus.None());
        var asked = new List<string>();
        content.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ContentSearchQuery q, CancellationToken _) =>
            {
                lock (asked)
                {
                    asked.Add(q.Text);
                }

                return new ContentSearchResult(
                    new[] { new ContentHit(@"C:\Docs\minutes.txt", "minutes.txt", 99, DateTime.Now, ContentKind.Text, 1, "the budget review", null) },
                    1,
                    new[] { "budget" },
                    true,
                    null);
            });
        var vm = new FastSearchViewModel(engine.Object)
        {
            Content = new ContentSearchViewModel(content.Object) { SearchDelay = TimeSpan.Zero },
        };
        vm.IsNameMode.Should().BeTrue("names only, as before, until the user picks both");

        vm.IsBothMode = true;
        vm.IsNameMode.Should().BeFalse();
        vm.IsContentMode.Should().BeFalse("the name results stay on screen");
        vm.Query = "budget";
        await vm.SearchNowCommand.ExecuteAsync(null);

        vm.Results.Should().ContainSingle().Which.Name.Should().Be("budget 2026.xlsx");
        vm.Content!.Results.Should().ContainSingle().Which.Name.Should().Be("minutes.txt");
        vm.Content.Query.Should().Be("budget", "the inside-files group follows the one search box");
        vm.Content.Summary.Should().Be("1 file");
        lock (asked)
        {
            asked.Should().OnlyContain(q => q == "budget");
        }

        // The mode switch still works.
        vm.IsContentMode = true;
        vm.IsBothMode.Should().BeFalse();
        vm.IsNameMode = true;
        (vm.IsContentMode, vm.IsBothMode).Should().Be((false, false));
        vm.IsBothMode = true;
        vm.IsNameMode = false;
        vm.IsBothMode.Should().BeTrue("unticking names while both are shown keeps both");
    }

    // ----- D13: saved-search alerts -----

    [Fact]
    public void A_Saved_Search_Alert_Is_Off_Until_Turned_On_And_Is_Kept()
    {
        var file = Path.Combine(_root, "saved-searches.json");
        var store = new SavedSearchStore(file);
        store.Add("invoice ext:pdf", "Invoices").Should().BeTrue();
        store.All.Single().Alert.Should().BeFalse();
        var changes = 0;
        store.Changed += (_, _) => changes++;

        store.SetAlert("INVOICE ext:pdf", true).Should().BeTrue();
        store.SetAlert("not saved", true).Should().BeFalse();
        changes.Should().Be(1);
        new SavedSearchStore(file).All.Single().Should().Be(new SavedSearch("Invoices", "invoice ext:pdf") { Alert = true });

        store.SetAlert("invoice ext:pdf", false).Should().BeTrue();
        new SavedSearchStore(file).All.Single().Alert.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "Backend")]
    public async Task A_New_File_Matching_A_Saved_Search_Raises_One_Notice_Naming_It()
    {
        var store = new SavedSearchStore(Path.Combine(_root, "saved-searches.json"));
        store.Add("invoice OR receipt ext:pdf", "Invoices");
        store.SetAlert("invoice OR receipt ext:pdf", true);
        store.Add("report", "Reports"); // no alert: never told

        var downloads = Path.Combine(_root, "Downloads");
        var invoice = Write(@"Downloads\Invoice 2026-12.pdf", "pdf");
        var text = Write(@"Downloads\invoice.txt", "not a pdf");
        var report = Write(@"Downloads\report.pdf", "pdf");
        var gone = Path.Combine(downloads, "receipt (deleted).pdf"); // created and deleted again

        var start = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Local);
        var now = start;
        var events = new List<NexusActivity>();
        var real = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        real.IsAvailable.Should().BeTrue(real.UnavailableReason);
        var engine = new Mock<INexusIndexerService>();
        engine.Setup(e => e.IsAvailable).Returns(true);
        var since = new List<DateTime?>();
        engine.Setup(e => e.GetActivityAsync(It.IsAny<NexusActivityQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((NexusActivityQuery q, CancellationToken _) =>
            {
                since.Add(q.Since);
                q.IncludeFolders.Should().BeFalse();
                q.Kinds.Should().Contain(NexusActivityKind.Created);
                var list = events.Where(e => q.Since == null || e.Time >= q.Since).OrderByDescending(e => e.Time).ToList();
                return new NexusActivityReport(list, list.Count, start, true);
            });
        engine.Setup(e => e.MatchAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<NexusMatchItem>>(), It.IsAny<CancellationToken>()))
            .Returns((string q, IReadOnlyList<NexusMatchItem> items, CancellationToken ct) => real.MatchAsync(q, items, ct)); // the engine's own rules
        var notices = new Mock<INoticeService>();
        var posted = new List<Notice>();
        notices.Setup(n => n.Post(It.IsAny<Notice>())).Callback<Notice>(posted.Add);
        using var alerts = new SavedSearchAlertService(store, engine.Object, notices.Object, clock: () => now, enabled: false);

        now = start.AddMinutes(1);
        (await alerts.CheckAsync()).Should().BeEmpty("nothing appeared yet");

        events.Add(new NexusActivity(start.AddSeconds(70), NexusActivityKind.Created, invoice, null, false, 3));
        events.Add(new NexusActivity(start.AddSeconds(71), NexusActivityKind.Created, text, null, false, 9));
        events.Add(new NexusActivity(start.AddSeconds(72), NexusActivityKind.Created, report, null, false, 3));
        events.Add(new NexusActivity(start.AddSeconds(73), NexusActivityKind.Created, gone, null, false, 3));
        events.Add(new NexusActivity(start.AddSeconds(74), NexusActivityKind.Created, downloads + @"\Invoices", null, true, 0));
        now = start.AddMinutes(2);
        var first = await alerts.CheckAsync();

        var notice = first.Should().ContainSingle().Which;
        notice.Kind.Should().Be(NoticeKind.SavedSearchMatch);
        notice.Title.Should().Be("New file matches \"Invoices\"");
        notice.Message.Should().Be($"Invoice 2026-12.pdf in {downloads}");
        notice.OpenPath.Should().Be(invoice);
        posted.Should().ContainSingle().Which.Should().BeSameAs(notice);
        since.Last().Should().BeOnOrBefore(start.AddMinutes(1), "each check asks for what appeared since the one before");

        // The same change is never told twice; a renamed file that now matches is.
        now = start.AddMinutes(3);
        var renamed = Write(@"Downloads\Receipt 7.pdf", "pdf");
        events.Add(new NexusActivity(start.AddSeconds(150), NexusActivityKind.Renamed, renamed, text, false, 3));
        var second = await alerts.CheckAsync();
        second.Should().ContainSingle().Which.Message.Should().Be($"Receipt 7.pdf in {downloads}");
        posted.Should().HaveCount(2);

        // Turned off: quiet.
        store.SetAlert("invoice OR receipt ext:pdf", false);
        events.Add(new NexusActivity(start.AddSeconds(200), NexusActivityKind.Created, Write(@"Downloads\Invoice 9.pdf", "pdf"), null, false, 3));
        now = start.AddMinutes(4);
        (await alerts.CheckAsync()).Should().BeEmpty();
        posted.Should().HaveCount(2);
    }

    [Fact]
    public void Several_New_Matches_Make_One_Notice_That_Names_The_Newest()
    {
        var hits = new[]
        {
            new NexusActivity(DateTime.Now, NexusActivityKind.Created, @"C:\Users\me\Downloads\b.pdf", null, false, 1),
            new NexusActivity(DateTime.Now.AddSeconds(-5), NexusActivityKind.Created, @"C:\Users\me\Downloads\a.pdf", null, false, 1),
            new NexusActivity(DateTime.Now.AddSeconds(-9), NexusActivityKind.Moved, @"C:\Users\me\Documents\c.pdf", null, false, 1),
        };
        var notice = SavedSearchAlertService.Describe(new SavedSearch("PDFs", "ext:pdf"), hits);
        notice.Message.Should().Be(@"b.pdf in C:\Users\me\Downloads, and 2 more files");
        notice.Items.Should().Be(3);
        notice.OpenPath.Should().Be(@"C:\Users\me\Downloads\b.pdf");
        INoticeService.TitleOf(NoticeKind.SavedSearchMatch).Should().NotBe(nameof(NoticeKind.SavedSearchMatch));
        INoticeService.DescriptionOf(NoticeKind.SavedSearchMatch).Should().NotBeEmpty();
    }

    [Fact]
    public void Quick_Access_Turns_A_Saved_Search_Alert_On_And_Off()
    {
        var store = new SavedSearchStore(Path.Combine(_root, "saved-searches.json"));
        store.Add("ext:pdf", "PDFs");
        var fm = new Mock<IFileManagerService>();
        fm.Setup(x => x.GetDrivesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileManagerDriveInfo>());
        fm.Setup(x => x.GetDirectoryContentsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<FileSystemEntry>());
        var services = new Dictionary<Type, object> { [typeof(FavoritesPanelViewModel)] = new FavoritesPanelViewModel(), [typeof(ISavedSearchStore)] = store };
        var sp = new Mock<IServiceProvider>();
        sp.Setup(x => x.GetService(It.IsAny<Type>())).Returns((Type t) => services.TryGetValue(t, out var s) ? s : null);
        var vm = new DualPaneBrowserViewModel(fm.Object, sp.Object);
        vm.BuildQuickAccess();

        var item = vm.QuickAccessItems.Single(i => i.IsSearch);
        item.Alert.Should().BeFalse();
        vm.ToggleSearchAlertCommand.Execute(item);
        store.All.Single().Alert.Should().BeTrue();
        vm.QuickAccessItems.Single(i => i.IsSearch).Alert.Should().BeTrue();
        vm.StatusMessage.Should().Contain("notice");

        vm.ToggleSearchAlertCommand.Execute(vm.QuickAccessItems.Single(i => i.IsSearch));
        store.All.Single().Alert.Should().BeFalse();
    }
}
