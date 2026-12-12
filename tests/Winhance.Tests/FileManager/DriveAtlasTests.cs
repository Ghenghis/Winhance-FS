using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.Controls;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Drive Atlas: kinds and file types of every indexed drive, from the index (plan H1, H2).</summary>
// Builds the engine's one index per process: not at the same time as the other engine tests.
[Collection("NexusEngine")]
public sealed class DriveAtlasTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-atlas-" + Guid.NewGuid().ToString("N"));

    public DriveAtlasTests() => Directory.CreateDirectory(_root);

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

    private static NexusKindReport Report() => new(
        new[]
        {
            new NexusKindScope(
                @"D:\",
                1000,
                10,
                new[]
                {
                    new NexusKindTotal("documents", 100, 4),
                    new NexusKindTotal("pictures", 600, 3),
                    new NexusKindTotal("video", 0, 0),
                    new NexusKindTotal("other", 300, 3),
                },
                new[]
                {
                    new NexusTypeTotal("jpg", "pictures", 500, 2, 400, @"D:\Photos\big.jpg", new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc)),
                    new NexusTypeTotal(string.Empty, "other", 300, 3, 200, @"D:\LICENSE", null),
                    new NexusTypeTotal("png", "pictures", 100, 1, 100, @"D:\Photos\a,b.png", null),
                    new NexusTypeTotal("docx", "documents", 100, 4, 60, @"D:\Docs\plan.docx", null),
                },
                4),
            new NexusKindScope(@"E:\", 5000, 2, new[] { new NexusKindTotal("video", 5000, 2) }, new[] { new NexusTypeTotal("mkv", "video", 5000, 2, 3000, @"E:\film.mkv", null) }, 1),
        },
        true,
        7);

    private static (DriveAtlasViewModel Vm, Mock<INexusIndexerService> Index) Atlas(NexusKindReport? report = null)
    {
        var index = new Mock<INexusIndexerService>();
        index.SetupGet(i => i.IsAvailable).Returns(true);
        index.SetupGet(i => i.HasIndex).Returns(true);
        index.Setup(i => i.GetKindsAsync(null, DriveAtlasViewModel.MaxTypes, It.IsAny<CancellationToken>())).ReturnsAsync(report ?? Report());
        return (new DriveAtlasViewModel(index.Object), index);
    }

    [Fact]
    public async Task Drives_Are_Shown_Largest_First_With_A_Bar_A_Legend_And_Their_Types()
    {
        var (vm, _) = Atlas();

        await vm.RefreshCommand.ExecuteAsync(null);

        vm.Drives.Select(d => d.Path).Should().Equal(@"E:\", @"D:\");
        vm.SelectedDrive!.Path.Should().Be(@"E:\");
        var d = vm.Drives[1];
        d.Summary.Should().Contain("10 files").And.Contain("4 file types");
        d.Bar.Select(k => k.Kind).Should().Equal("documents", "pictures", "other");
        d.Bar.Sum(k => k.Share).Should().BeApproximately(1.0, 1e-9, "the bar is the whole drive");
        d.Legend.Select(k => k.Title).Should().Equal("Pictures", "Other", "Documents");
        d.Legend[0].Tip.Should().Contain("Pictures").And.Contain("60%").And.Contain("3 files").And.Contain(@"D:\");
        vm.Status.Should().Contain("2 indexed places").And.Contain("12 files");
        vm.Types.Select(t => t.ExtensionText).Should().Equal(".mkv");
    }

    [Fact]
    public async Task Choosing_A_Kind_Lists_Its_Types_And_Choosing_It_Again_Shows_All()
    {
        var (vm, _) = Atlas();
        await vm.RefreshCommand.ExecuteAsync(null);
        var pictures = vm.Drives[1].Legend[0];

        vm.SelectKindCommand.Execute(pictures);

        vm.SelectedDrive!.Path.Should().Be(@"D:\");
        vm.TypesTitle.Should().Be(@"Pictures on D:\");
        vm.Types.Select(t => t.Extension).Should().Equal("jpg", "png");

        vm.SelectKindCommand.Execute(pictures);
        vm.SelectedKind.Should().BeNull();
        vm.TypesTitle.Should().Be(@"File types on D:\");
        vm.Types.Should().HaveCount(4);
        vm.Types[1].ExtensionText.Should().Be("(no extension)");

        // A refresh keeps the drive and the kind that were chosen.
        vm.SelectKindCommand.Execute(pictures);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectedDrive!.Path.Should().Be(@"D:\");
        vm.SelectedKind!.Kind.Should().Be("pictures");
        vm.Types.Should().HaveCount(2);
    }

    [Fact]
    public async Task Files_Of_A_Type_Or_Kind_Are_Listed_Through_A_Name_Search_And_Types_Copy_As_Csv()
    {
        var (vm, _) = Atlas();
        var searches = new List<string>();
        string? copied = null;
        vm.ShowInSearch = searches.Add;
        vm.Copy = text => copied = text;
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.SelectDriveCommand.Execute(vm.Drives[1]);

        vm.SearchFilesCommand.Execute(vm.Types[0]);
        vm.SelectKindCommand.Execute(vm.Drives[1].Legend[0]);
        vm.SearchFilesCommand.Execute(null);
        searches.Should().Equal("ext:jpg", "ext:jpg;png");

        // Files without an extension cannot be named by an ext: search.
        vm.SelectDriveCommand.Execute(vm.Drives[1]);
        vm.SearchFilesCommand.Execute(vm.Types[1]);
        searches.Should().HaveCount(2);
        vm.Status.Should().Contain("without an extension");

        vm.SelectKindCommand.Execute(vm.Drives[1].Legend[0]);
        vm.CopyCsvCommand.Execute(null);
        copied.Should().StartWith("extension,kind,bytes,files,largest_bytes,largest_file,newest_utc\r\n");
        copied.Should().Contain("jpg,pictures,500,2,400,D:\\Photos\\big.jpg,2026-11-01T00:00:00Z\r\n");
        copied.Should().Contain("png,pictures,100,1,100,\"D:\\Photos\\a,b.png\",\r\n");
    }

    [Fact]
    public async Task Without_An_Index_Or_An_Engine_The_Atlas_Says_What_To_Do()
    {
        var none = new Mock<INexusIndexerService>();
        none.SetupGet(i => i.IsAvailable).Returns(true);
        none.SetupGet(i => i.HasIndex).Returns(false);
        var vm = new DriveAtlasViewModel(none.Object);
        await vm.RefreshCommand.ExecuteAsync(null);
        vm.Status.Should().Contain("no search index yet");
        none.Verify(i => i.LoadSavedIndexAsync(It.IsAny<CancellationToken>()), Times.Once);

        var missing = new Mock<INexusIndexerService>();
        missing.SetupGet(i => i.IsAvailable).Returns(false);
        missing.SetupGet(i => i.UnavailableReason).Returns("nexus_core.dll is missing");
        var off = new DriveAtlasViewModel(missing.Object);
        await off.RefreshCommand.ExecuteAsync(null);
        off.Status.Should().Be("nexus_core.dll is missing");
        off.IsBusy.Should().BeFalse();
    }

    [Fact]
    public void A_Kind_Reply_Is_Read_And_An_Engine_Error_Is_Reported()
    {
        var report = NexusIndexerService.ParseKinds(
            """{"ok":true,"complete":false,"ms":3,"scopes":[{"path":"C:\\","size":9,"files":2,"typeCount":7,"kinds":[{"kind":"code","size":9,"files":2}],"types":[{"ext":"rs","kind":"code","size":9,"files":2,"largest":5,"largestPath":"C:\\a.rs","newest":1764547200}]}]}""");

        report.Complete.Should().BeFalse();
        report.Milliseconds.Should().Be(3);
        var scope = report.Scopes.Single();
        (scope.Path, scope.Size, scope.Files, scope.TypeCount).Should().Be((@"C:\", 9L, 2L, 7L));
        scope.Kinds.Single().Should().Be(new NexusKindTotal("code", 9, 2));
        scope.Types.Single().NewestUtc.Should().Be(new DateTime(2025, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        var failed = () => NexusIndexerService.ParseKinds("""{"ok":false,"error":"Z:\\ is not a folder in the search index"}""");
        failed.Should().Throw<InvalidOperationException>().WithMessage("*not a folder*");
    }

    [Fact]
    public void In_A_Small_Window_The_Panels_Above_The_Type_List_Leave_It_Room()
    {
        var share = new Winhance.WPF.Features.FileManager.Converters.ShareOfHeightConverter();
        double Panel(double page, string parameter) => (double)share.Convert(page, typeof(double), parameter, System.Globalization.CultureInfo.InvariantCulture);
        const double Page = 550; // what an 800-pixel-high window leaves the Drive Atlas page
        const double Fixed = 38 + 10 + 30 + 24; // header, gap, type header, status line

        var left = Page - Fixed - Panel(Page, "0.25;220") - Panel(Page, "0.3;330");

        left.Should().BeGreaterThan(120, "the type list keeps room for a few rows with both panels full");
        Panel(2000, "0.25;220").Should().Be(220, "a tall window keeps the usual size");
        Panel(double.PositiveInfinity, "0.3;330").Should().Be(330);
        var repo = AppContext.BaseDirectory[..AppContext.BaseDirectory.IndexOf(Path.Combine("tests", "Winhance.Tests"), StringComparison.OrdinalIgnoreCase)];
        var view = File.ReadAllText(Path.Combine(repo, "src", "Winhance.WPF", "Features", "FileManager", "Views", "DriveAtlasView.xaml"));
        view.Should().Contain("ConverterParameter=0.25;220}").And.Contain("ConverterParameter=0.3;330}");
    }

    [Fact]
    public async Task Find_In_Search_Looks_For_The_Grown_Files_Name_Literally()
    {
        var data = Directory.CreateDirectory(Path.Combine(_root, "names")).FullName;
        foreach (var name in new[] { "tax !draft.pdf", "draft.pdf", "!notes (1).txt", "notes (1).txt" })
        {
            await File.WriteAllTextAsync(Path.Combine(data, name), "x");
        }

        var index = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        await index.BuildIndexAsync(new[] { data });

        foreach (var name in new[] { "tax !draft.pdf", "!notes (1).txt" })
        {
            var found = await index.SearchAsync(DriveAtlasViewModel.LiteralNameQuery(name), 10);
            found.Results.Select(r => r.Name).Should().Equal(new[] { name }, "the query is the name itself, not query syntax");
        }
    }

    [Fact]
    public async Task The_Engine_Sums_Kinds_And_Types_Of_A_Real_Folder()
    {
        Directory.CreateDirectory(Path.Combine(_root, "data", "Photos"));
        await File.WriteAllBytesAsync(Path.Combine(_root, "data", "Photos", "a.JPG"), new byte[3000]);
        await File.WriteAllBytesAsync(Path.Combine(_root, "data", "Photos", "b.jpg"), new byte[1000]);
        await File.WriteAllTextAsync(Path.Combine(_root, "data", "notes.txt"), "hello");
        var index = new NexusIndexerService(null, Path.Combine(_root, "index", "search-index.bin"));
        index.IsAvailable.Should().BeTrue(index.UnavailableReason);
        await index.BuildIndexAsync(new[] { Path.Combine(_root, "data") });

        var report = await index.GetKindsAsync();

        var scope = report.Scopes.Single();
        (scope.Size, scope.Files).Should().Be((4005L, 3L));
        scope.Kinds.Should().HaveCount(12);
        scope.Kinds.Single(k => k.Kind == "pictures").Should().Be(new NexusKindTotal("pictures", 4000, 2));
        scope.Kinds.Sum(k => k.Size).Should().Be(scope.Size);
        var jpg = scope.Types[0];
        (jpg.Extension, jpg.Kind, jpg.Files, jpg.Largest).Should().Be(("jpg", "pictures", 2L, 3000L));
        jpg.LargestPath.Should().EndWith("a.JPG");
        jpg.NewestUtc.Should().NotBeNull();

        var photos = await index.GetKindsAsync(Path.Combine(_root, "data", "Photos"), 1);
        photos.Scopes.Single().Files.Should().Be(2);
        var unknown = async () => await index.GetKindsAsync(@"Z:\nowhere");
        await unknown.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public void Bar_Segments_Share_The_Width_By_Weight()
    {
        ProportionPanel.Widths(new[] { 0.5, 0.25, 0.25 }, 200).Should().Equal(100, 50, 50);
        ProportionPanel.Widths(new[] { 1.0, double.NaN, -5 }, 100).Should().Equal(100, 0, 0);
        ProportionPanel.Widths(new[] { 0.0, 0.0 }, 100).Should().Equal(0, 0);
        ProportionPanel.Widths(new[] { 1.0 }, double.PositiveInfinity).Should().Equal(0);
    }

    [Fact]
    public void A_Drive_Meter_Shows_How_Full_The_Drive_Is()
    {
        var scope = Report().Scopes[0];
        var tb = 1L << 40;
        var drive = new AtlasDrive(scope, new DriveSpace(4 * tb, tb));

        drive.HasMeter.Should().BeTrue();
        drive.UsedShare.Should().BeApproximately(0.75, 1e-9);
        drive.FreeShare.Should().BeApproximately(0.25, 1e-9);
        drive.MeterText.Should().Contain("used of").And.Contain("75%").And.Contain("free");
        drive.MeterName.Should().Be($"Space used on {scope.Path}");
        drive.Meter.Select(p => p.Share).Should().Equal(drive.UsedShare, drive.FreeShare);
        drive.Meter[0].Brush.Should().BeSameAs(DriveAtlasViewModel.FullnessBrush(0.75));
        new AtlasDrive(scope).HasMeter.Should().BeFalse("a place Windows cannot measure gets no meter");
        new AtlasDrive(scope, new DriveSpace(0, 0)).HasMeter.Should().BeFalse();
        new AtlasDrive(scope, new DriveSpace(tb, 2 * tb)).UsedShare.Should().Be(0, "odd numbers never draw past the ends");
    }

    [Fact]
    public void The_Meter_Turns_Amber_Then_Red_As_The_Drive_Fills()
    {
        var room = DriveAtlasViewModel.FullnessBrush(0.5);
        var filling = DriveAtlasViewModel.FullnessBrush(0.8);
        var full = DriveAtlasViewModel.FullnessBrush(0.95);

        DriveAtlasViewModel.FullnessBrush(0.7499).Should().BeSameAs(room);
        DriveAtlasViewModel.FullnessBrush(0.75).Should().BeSameAs(filling);
        DriveAtlasViewModel.FullnessBrush(0.8999).Should().BeSameAs(filling);
        DriveAtlasViewModel.FullnessBrush(0.9).Should().BeSameAs(full);
        new[] { room, filling, full }.Should().OnlyHaveUniqueItems();
    }
}
