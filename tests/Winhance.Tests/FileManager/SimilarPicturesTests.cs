using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using FluentAssertions;
using Moq;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.ViewModels;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>
/// Plan D10: "Similar pictures" in Duplicate Finder. One picture saved at three sizes and two JPEG qualities groups
/// as one set; unrelated pictures stay out; the keep rules work on the set; deleting re-checks each picture.
/// </summary>
public sealed class SimilarPicturesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wfs-similar-" + Guid.NewGuid().ToString("N"));
    private readonly DuplicateFinderService _service = new(new Mock<ILogService>().Object);
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public SimilarPicturesTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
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
    public async Task Resized_And_Re_Encoded_Copies_Group_And_Unrelated_Pictures_Do_Not()
    {
        var made = MakePictures();

        var result = await _service.ScanSimilarPicturesAsync(new[] { _root }, new DuplicateScanOptions { MinFileSize = 1 });

        result.TotalFilesScanned.Should().Be(made.Copies.Count + made.Unrelated.Count);
        result.Notes.Should().BeEmpty("every generated picture can be read by Windows");
        result.Groups.Should().HaveCount(1, "the six copies are one picture; the two others are unrelated");
        var group = result.Groups[0];
        group.IsSimilarPictures.Should().BeTrue();
        group.Files.Select(f => f.Path).Should().BeEquivalentTo(made.Copies);
        group.Files.Should().NotContain(f => made.Unrelated.Contains(f.Path));

        // The largest picture comes first and is the suggestion to keep; each file has its own size and resolution.
        group.Files[0].Width.Should().Be(1200);
        group.Files[0].Height.Should().Be(800);
        group.Files[0].IsOriginal.Should().BeTrue();
        group.Files.Where(f => f.IsOriginal).Should().HaveCount(1);
        group.Files.Select(f => (f.Width, f.Height)).Distinct().Should().BeEquivalentTo(new[] { (1200, 800), (600, 400), (300, 200) });
        group.Files.Should().OnlyContain(f => f.Size == new FileInfo(f.Path).Length);
        result.DuplicateCount.Should().Be(made.Copies.Count - 1);

        // Margins: copies are well inside the limits, unrelated pictures well outside (pHash carries the decision;
        // dHash is noisier on flat areas such as a clear sky, so its limit is wider).
        var prints = PictureFingerprints.FromEngine(made.Copies.Concat(made.Unrelated).ToList());
        var copies = prints.Take(made.Copies.Count).ToList();
        var others = prints.Skip(made.Copies.Count).ToList();
        static int Bits(ulong a, ulong b) => System.Numerics.BitOperations.PopCount(a ^ b);
        var insideP = copies.SelectMany(a => copies.Select(b => Bits(a.PHash, b.PHash))).Max();
        var insideD = copies.SelectMany(a => copies.Select(b => Bits(a.DHash, b.DHash))).Max();
        var outsideP = others.SelectMany(u => copies.Select(c => Bits(u.PHash, c.PHash))).Min();
        _output.WriteLine($"copies differ in at most {insideP} pHash / {insideD} dHash bits; unrelated pictures in at least {outsideP} pHash bits");
        insideP.Should().BeLessThanOrEqualTo(DuplicateFinderService.MaxPHashDistance / 2);
        insideD.Should().BeLessThan(DuplicateFinderService.MaxDHashDistance);
        outsideP.Should().BeGreaterThan(DuplicateFinderService.MaxPHashDistance * 2);
    }

    [Fact]
    public async Task Keep_Rules_Work_On_Similar_Groups_And_Deleting_Checks_Each_Picture_Again()
    {
        var made = MakePictures();
        var result = await _service.ScanSimilarPicturesAsync(new[] { _root }, new DuplicateScanOptions());
        var group = result.Groups.Single();

        // Keep the largest picture (the default suggestion): every smaller one goes.
        var outcome = await _service.DeleteDuplicatesAsync(result.Groups, DuplicateKeepStrategy.KeepLargestPicture, useRecycleBin: false);
        outcome.DeletedCount.Should().Be(made.Copies.Count - 1);
        var kept = made.Copies.Where(File.Exists).ToList();
        kept.Should().ContainSingle();
        Path.GetFileName(kept[0]).Should().StartWith("big-");
        made.Unrelated.Should().OnlyContain(p => File.Exists(p));
        group.Files.Should().HaveCount(made.Copies.Count, "the service does not change the scan's list");
    }

    [Fact]
    public async Task A_Picture_Changed_Since_The_Scan_Is_Kept_And_A_Group_Never_Loses_Every_Picture()
    {
        var made = MakePictures();
        var result = await _service.ScanSimilarPicturesAsync(new[] { _root }, new DuplicateScanOptions());
        var group = result.Groups.Single();

        // Keep-newest: the newest copy stays.
        var newest = group.Files.OrderByDescending(f => f.ModifiedTime).First();
        foreach (var f in group.Files)
        {
            f.MarkedForDeletion = !ReferenceEquals(f, newest);
        }

        var changed = group.Files.First(f => f.MarkedForDeletion);
        File.SetLastWriteTime(changed.Path, DateTime.Now.AddDays(-3));
        var outcome = await _service.DeleteMarkedAsync(result.Groups, useRecycleBin: false);
        outcome.SkippedCount.Should().Be(1);
        File.Exists(changed.Path).Should().BeTrue("it changed after the scan");
        File.Exists(newest.Path).Should().BeTrue();
        outcome.DeletedCount.Should().Be(made.Copies.Count - 2);

        // Everything marked: nothing is deleted.
        foreach (var f in group.Files)
        {
            f.MarkedForDeletion = true;
        }

        var none = await _service.DeleteMarkedAsync(result.Groups, useRecycleBin: false);
        none.DeletedCount.Should().Be(0);
        File.Exists(newest.Path).Should().BeTrue();
    }

    [Fact]
    public async Task The_Similar_Pictures_Mode_Suggests_The_Largest_Picture_And_The_Other_Keep_Rules_Work_Too()
    {
        var made = MakePictures();
        var vm = new DuplicateFinderViewModel(_service);
        vm.Folders.Add(_root);

        vm.SimilarPictures = true;
        vm.SelectedRule.Strategy.Should().Be(DuplicateKeepStrategy.KeepLargestPicture);
        await vm.ScanCommand.ExecuteAsync(null);

        vm.Files.Should().HaveCount(made.Copies.Count);
        vm.Files[0].PictureSize.Should().Be("1200 × 800", "the largest picture is listed first");
        vm.Files[0].GroupHeader.Should().Contain("6 similar pictures, largest 1200 × 800");
        vm.ApplyRuleCommand.Execute(null);
        vm.Files.Where(f => !f.IsMarked).Select(f => f.PictureSize).Should().Equal("1200 × 800");

        vm.SelectedRule = DuplicateFinderViewModel.KeepRules.Single(r => r.Strategy == DuplicateKeepStrategy.KeepNewest);
        vm.ApplyRuleCommand.Execute(null);
        vm.Files.Single(f => !f.IsMarked).Entry.Path.Should().Be(made.Copies[^1], "the newest picture is kept");

        vm.SelectedRule = DuplicateFinderViewModel.KeepRules.Single(r => r.Strategy == DuplicateKeepStrategy.KeepInFolder);
        vm.Folders.Insert(0, Path.Combine(_root, "resized"));
        vm.ApplyRuleCommand.Execute(null);
        Path.GetDirectoryName(vm.Files.Single(f => !f.IsMarked).Entry.Path).Should().Be(Path.Combine(_root, "resized"), "the first folder listed wins");
    }

    [Fact]
    public void Grouping_Needs_Few_Differing_Bits_And_The_Same_Shape()
    {
        var prints = new List<PictureFingerprint>
        {
            new("a", 1200, 800, 0x0F0F0F0F0F0F0F0FUL, 0xFFFF0000FFFF0000UL),
            new("b", 600, 400, 0x0F0F0F0F0F0F0F0EUL, 0xFFFF0000FFFF0001UL),   // 1 bit each: alike
            new("c", 800, 1200, 0x0F0F0F0F0F0F0F0FUL, 0xFFFF0000FFFF0000UL),  // same bits, other shape
            new("d", 1200, 800, 0xF0F0F0F0F0F0F0F0UL, 0x0000FFFF0000FFFFUL),  // all bits differ
            new("e", 300, 200, 0x0F0F0F0F0F0F0F0CUL, 0xFFFF0000FFFF0003UL),   // alike to b (and so to a)
        };

        var groups = DuplicateFinderService.GroupSimilar(prints);

        groups.Should().ContainSingle();
        groups[0].Select(i => prints[i].Path).Should().BeEquivalentTo(new[] { "a", "b", "e" });
    }

    private (List<string> Copies, List<string> Unrelated) MakePictures()
    {
        var copies = new List<string>();
        var unrelated = new List<string>();
        RunSta(() =>
        {
            var scene = Draw(1200, 800, Scene);
            foreach (var (name, scale) in new[] { ("big", 1.0), ("medium", 0.5), ("small", 0.25) })
            {
                BitmapSource sized = scale == 1.0 ? scene : new TransformedBitmap(scene, new ScaleTransform(scale, scale));
                foreach (var quality in new[] { 92, 45 })
                {
                    var path = Path.Combine(_root, scale == 1.0 ? "camera" : "resized", $"{name}-q{quality}.jpg");
                    SaveJpeg(sized, path, quality);
                    copies.Add(path);
                }
            }

            foreach (var (name, draw) in new (string, Action<DrawingContext, double, double>)[] { ("stripes", Stripes), ("rings", Rings) })
            {
                var path = Path.Combine(_root, "other", name + ".jpg");
                SaveJpeg(Draw(1200, 800, draw), path, 92);
                unrelated.Add(path);
            }
        });

        // Different dates, so keep-newest has something to choose.
        for (var i = 0; i < copies.Count; i++)
        {
            File.SetLastWriteTime(copies[i], DateTime.Now.AddHours(-copies.Count + i));
        }

        return (copies, unrelated);
    }

    private static void Scene(DrawingContext dc, double w, double h)
    {
        dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(40, 90, 200), Color.FromRgb(230, 200, 150), 90), null, new Rect(0, 0, w, h));
        dc.DrawEllipse(Brushes.Gold, null, new Point(w * 0.75, h * 0.25), w * 0.1, w * 0.1);
        var hills = new StreamGeometry();
        using (var g = hills.Open())
        {
            g.BeginFigure(new Point(0, h), true, true);
            g.LineTo(new Point(0, h * 0.6), true, false);
            g.LineTo(new Point(w * 0.3, h * 0.35), true, false);
            g.LineTo(new Point(w * 0.55, h * 0.65), true, false);
            g.LineTo(new Point(w * 0.8, h * 0.45), true, false);
            g.LineTo(new Point(w, h * 0.7), true, false);
            g.LineTo(new Point(w, h), true, false);
        }

        dc.DrawGeometry(new SolidColorBrush(Color.FromRgb(30, 110, 50)), null, hills);
        dc.DrawRectangle(Brushes.SaddleBrown, null, new Rect(w * 0.12, h * 0.62, w * 0.12, h * 0.2));
        dc.DrawRectangle(Brushes.DarkRed, null, new Rect(w * 0.1, h * 0.52, w * 0.16, h * 0.1));
    }

    private static void Stripes(DrawingContext dc, double w, double h)
    {
        dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
        for (var x = 0; x < 8; x += 2)
        {
            dc.DrawRectangle(Brushes.Black, null, new Rect(x * w / 8, 0, w / 8, h));
        }

        dc.DrawEllipse(Brushes.Crimson, null, new Point(w * 0.2, h * 0.8), w * 0.15, h * 0.15);
    }

    private static void Rings(DrawingContext dc, double w, double h)
    {
        dc.DrawRectangle(new RadialGradientBrush(Colors.Black, Colors.LightYellow), null, new Rect(0, 0, w, h));
        for (var r = 5; r > 0; r--)
        {
            dc.DrawEllipse(r % 2 == 0 ? Brushes.Teal : Brushes.Orange, null, new Point(w * 0.35, h * 0.6), r * w / 18, r * w / 18);
        }

        dc.DrawRectangle(Brushes.Navy, null, new Rect(w * 0.7, h * 0.05, w * 0.25, h * 0.3));
    }

    private static BitmapSource Draw(int width, int height, Action<DrawingContext, double, double> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            draw(dc, width, height);
        }

        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void SaveJpeg(BitmapSource source, string path, int quality)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var encoder = new JpegBitmapEncoder { QualityLevel = quality };
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null)
        {
            throw new InvalidOperationException("Making the test pictures failed", failure);
        }
    }
}
