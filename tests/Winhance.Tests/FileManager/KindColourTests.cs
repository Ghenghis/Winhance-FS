using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using FluentAssertions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.Tests.FileManager;

/// <summary>2.0: kind colours where they are seen first: drive bars, file icons, and Space Recovery opening on Drive Atlas.</summary>
public class KindColourTests
{
    private const long Gb = 1L << 30;

    private static NexusKindScope Scope(string path, params (string Kind, long Size)[] kinds) =>
        new(path, kinds.Sum(k => k.Size), 10, kinds.Select(k => new NexusKindTotal(k.Kind, k.Size, 1)).ToList(), Array.Empty<NexusTypeTotal>(), 0);

    [Fact]
    public void The_Engine_Table_Gives_Files_The_Atlas_Colours()
    {
        var table = new NexusIndexerService(null, Path.Combine(Path.GetTempPath(), "wfs-kinds-none", "x.bin")).GetKindTable();
        table.Should().Contain("pdf", "documents").And.Contain("mkv", "video").And.Contain("jpg", "pictures");

        FileKinds.Use(table);
        FileKinds.KindOf("Holiday.MKV").Should().Be("video");
        FileKinds.KindOf("notes.unknownext").Should().Be("other");
        FileKinds.KindOf("README").Should().Be("other");
        FileKinds.BrushOf("a.pdf", isDirectory: false).Should().BeSameAs(DriveAtlasViewModel.BrushOf("documents"));
        FileKinds.BrushOf("Photos.jpg", isDirectory: true).Should().BeNull("folders keep the text colour");
        FileKinds.TitleOf("a.mp3", isDirectory: false).Should().Be("Music");

        var row = new FileItemViewModel { Name = "clip.mp4" };
        row.HasKindBrush.Should().BeTrue();
        row.KindBrush.Should().BeSameAs(DriveAtlasViewModel.BrushOf("video"));
        row.KindTitle.Should().Be("Video");
    }

    [Fact]
    public void Kind_Table_Replies_Are_Read_And_Errors_Give_None()
    {
        NexusIndexerService.ParseKindTable("""{"ok":true,"kinds":["video"],"extensions":{"mkv":"video","PDF":"documents"}}""")
            .Should().Contain("mkv", "video").And.ContainKey("pdf");
        NexusIndexerService.ParseKindTable("""{"ok":false,"error":"x"}""").Should().BeEmpty();
    }

    [Fact]
    public void A_Drive_Bar_Splits_The_Used_Space_By_Kind_Then_Shows_The_Free_Space()
    {
        var drive = new DriveItemViewModel { Name = @"D:\", TotalSize = 100 * Gb, FreeSpace = 40 * Gb };

        // Before the index: one part coloured by how full the drive is, then free.
        drive.Bar.Should().HaveCount(2);
        drive.Bar[0].Share.Should().BeApproximately(0.6, 1e-9);
        drive.HasKinds.Should().BeFalse();

        drive.SetKinds(Scope(@"D:\", ("video", 30 * Gb), ("documents", 10 * Gb)));
        drive.HasKinds.Should().BeTrue();
        drive.Bar.Select(p => p.Brush).Take(2).Should().Equal(DriveAtlasViewModel.BrushOf("video"), DriveAtlasViewModel.BrushOf("documents"));
        drive.Bar.Should().HaveCount(4, "video, documents, the used space the index has no kind for, free");
        drive.Bar[2].Name.Should().StartWith("Not sorted by kind");
        drive.Bar[2].Share.Should().BeApproximately(0.2, 1e-9);
        drive.Bar[^1].Brush.Should().Be(Brushes.Transparent);
        drive.Bar.Sum(p => p.Share).Should().BeApproximately(1, 1e-9);
        drive.BarTip.Should().Contain("Video: 30 GB").And.Contain("free of");
    }

    [Fact]
    public void An_Indexed_Total_Above_The_Used_Space_Is_Scaled_To_Fit()
    {
        var drive = new DriveItemViewModel { Name = @"E:\", TotalSize = 100 * Gb, FreeSpace = 90 * Gb };
        drive.SetKinds(Scope(@"E:\", ("pictures", 15 * Gb), ("music", 5 * Gb))); // hard links: 20 GB indexed, 10 GB used
        drive.Bar.Sum(p => p.Share).Should().BeApproximately(1, 1e-6);
        drive.Bar[0].Share.Should().BeApproximately(0.075, 1e-6);
        drive.Bar[^1].Share.Should().BeApproximately(0.9, 1e-9);
    }

    [Fact]
    public async Task The_Browser_Colours_Each_Drive_From_The_Index_By_Its_Root()
    {
        var browser = new DualPaneBrowserViewModel();
        browser.Drives.Clear();
        browser.Drives.Add(new DriveItemViewModel { Name = @"C:\", TotalSize = 100 * Gb, FreeSpace = 50 * Gb });
        browser.Drives.Add(new DriveItemViewModel { Name = @"Z:\", TotalSize = 100 * Gb, FreeSpace = 50 * Gb });
        browser.DriveKinds = () => Task.FromResult<IReadOnlyList<NexusKindScope>>(new[] { Scope("c:", ("code", 20 * Gb)) });

        await browser.ColourDrivesAsync();

        browser.Drives[0].HasKinds.Should().BeTrue();
        browser.Drives[0].Bar[0].Brush.Should().BeSameAs(DriveAtlasViewModel.BrushOf("code"));
        browser.Drives[1].HasKinds.Should().BeFalse("Z: is not in the index");

        browser.DriveKinds = () => throw new InvalidOperationException("No search index yet");
        await browser.ColourDrivesAsync();
        browser.Drives[0].HasKinds.Should().BeTrue("a failed read keeps the last colours");
    }

    [Fact]
    public void Space_Recovery_Opens_On_The_Drive_Atlas()
    {
        var vm = new SpaceRecoveryViewModel(organizerService: null);
        vm.ShowAtlas.Should().BeTrue();
        vm.ShowAnalyze.Should().BeFalse();
        vm.ShowAnalyze = true;
        vm.ShowAtlas.Should().BeFalse();
    }
}
