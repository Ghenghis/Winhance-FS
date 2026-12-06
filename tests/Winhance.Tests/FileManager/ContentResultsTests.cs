using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Plan C6: inside-files results say why each file matched, and can be sorted and grouped.</summary>
public sealed class ContentResultsTests
{
    private static ContentHit Hit(string path, long size, int day, string snippet = "the quarterly budget is due", int? page = null) =>
        new(path, System.IO.Path.GetFileName(path), size, new DateTime(2026, 11, day), ContentKind.Pdf, 1, snippet, null) { Page = page };

    private static (ContentSearchViewModel Vm, Mock<IContentSearchService> Service) Panel(params ContentHit[] hits)
    {
        var service = new Mock<IContentSearchService>();
        service.Setup(s => s.GetStatusAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync(ContentIndexStatus.None());
        service.Setup(s => s.SearchAsync(It.IsAny<ContentSearchQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentSearchResult(hits, hits.Length, new[] { "budget" }, true, null));
        service.Setup(s => s.PreviewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ContentPreview?)null);
        return (new ContentSearchViewModel(service.Object) { SearchDelay = TimeSpan.Zero }, service);
    }

    [Fact]
    public void Searched_Words_Are_Marked_As_The_Search_Matches_Them()
    {
        var parts = ContentSearchViewModel.Highlight("Budgets: the BUDGET, a bud and budgeting.", new[] { "budget", "a" });
        parts.Where(p => p.IsMatch).Select(p => p.Text).Should().Equal("Budgets", "BUDGET", "a", "budgeting");
        string.Concat(parts.Select(p => p.Text)).Should().Be("Budgets: the BUDGET, a bud and budgeting.");
        ContentSearchViewModel.Highlight("nothing here", new[] { "budget" }).Should().ContainSingle().Which.IsMatch.Should().BeFalse();
        ContentSearchViewModel.Highlight("an ant", new[] { "an" }).Where(p => p.IsMatch).Select(p => p.Text)
            .Should().Equal(new[] { "an" }, "a word under 3 letters matches only itself");
    }

    [Fact]
    public async Task Results_Sort_Group_By_Folder_And_Show_The_Page()
    {
        var (vm, _) = Panel(
            Hit(@"C:\Docs\b.pdf", 300, 3, page: 4),
            Hit(@"C:\Work\a.pdf", 100, 9),
            Hit(@"C:\Docs\c.pdf", 200, 5));
        vm.Query = "budget";
        await vm.SearchNowAsync();

        vm.Results.Select(r => r.Name).Should().Equal("b.pdf", "a.pdf", "c.pdf");
        vm.Results[0].PageText.Should().Be("page 4");
        vm.Results[1].HasPage.Should().BeFalse();
        vm.Results[0].SnippetParts.Should().Contain(p => p.IsMatch && p.Text == "budget");

        vm.SortBy = "Newest";
        vm.Results.Select(r => r.Name).Should().Equal("a.pdf", "c.pdf", "b.pdf");
        vm.SortBy = "Name";
        vm.Results.Select(r => r.Name).Should().Equal("a.pdf", "b.pdf", "c.pdf");
        vm.SortBy = "Largest";
        vm.Results.Select(r => r.Name).Should().Equal("b.pdf", "c.pdf", "a.pdf");

        vm.Selected = vm.Results[1];
        vm.GroupByFolder = true;
        vm.Results.Select(r => r.Name).Should().Equal("b.pdf", "c.pdf", "a.pdf");
        vm.Results.Select(r => r.FolderHeader).Should().Equal(@"C:\Docs", null, @"C:\Work");
        vm.Selected!.Name.Should().Be("c.pdf", "the selection stays on the same file");

        vm.SortBy = "Best match";
        vm.GroupByFolder = false;
        vm.Results.Select(r => r.Name).Should().Equal("b.pdf", "a.pdf", "c.pdf");
        vm.Results.Should().OnlyContain(r => !r.HasFolderHeader);
    }

    [Fact]
    public async Task The_Preview_Lists_Every_Place_The_File_Matched()
    {
        var (vm, service) = Panel(Hit(@"C:\Docs\report.pdf", 100, 3, page: 2));
        service.Setup(s => s.PreviewAsync(@"C:\Docs\report.pdf", "budget", It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ContentPreview(new[] { new ContentPlace("…the budget for March…", 2), new ContentPlace("…budget totals…", 5) }, 7));
        vm.Query = "budget";
        await vm.SearchNowAsync();
        await WaitFor(() => vm.PreviewPlaces.Count == 2);

        vm.PreviewTitle.Should().Be("7 matches in report.pdf; the first 2 places");
        vm.PreviewPlaces.Select(p => p.PageText).Should().Equal("Page 2", "Page 5");
        vm.PreviewPlaces[0].Parts.Should().Contain(p => p.IsMatch && p.Text == "budget");

        // A file that cannot be read again shows its snippet.
        service.Setup(s => s.PreviewAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ContentPreview?)null);
        vm.Selected = null;
        vm.Selected = vm.Results[0];
        await WaitFor(() => vm.PreviewPlaces.Count == 1);
        vm.PreviewPlaces[0].Page.Should().Be(2);
    }

    [Fact]
    public void The_Engine_Page_And_Preview_Replies_Are_Read()
    {
        var search = ContentSearchService.ParseSearch("""
            {"ok":true,"total":1,"words":["x"],"hits":[{"path":"C:\\a.pdf","name":"a.pdf","size":1,"modified":0,"kind":"pdf","score":1,"snippet":"x","page":3}]}
            """);
        search.Hits[0].Page.Should().Be(3);
        ContentSearchService.ParseSearch("""{"ok":true,"total":1,"words":[],"hits":[{"path":"a","name":"a","size":1,"kind":"text","score":1,"snippet":"x"}]}""")
            .Hits[0].Page.Should().BeNull();

        var preview = ContentSearchService.ParsePreview("""{"ok":true,"matches":4,"places":[{"text":"a budget","page":1},{"text":"more"}]}""")!;
        preview.Matches.Should().Be(4);
        preview.Places.Should().Equal(new ContentPlace("a budget", 1), new ContentPlace("more", null));
        ContentSearchService.ParsePreview("""{"ok":false,"error":"x"}""").Should().BeNull();
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        condition().Should().BeTrue();
    }
}
