using System.Windows;
using FluentAssertions;
using Winhance.WPF.Features.FileManager.Controls;
using Xunit;

namespace Winhance.Tests.FileManager;

public class TreeMapLayoutTests
{
    [Fact]
    public void EveryBox_GetsItsExactShare_InsideTheArea_WithoutOverlap()
    {
        double[] sizes = [23, 21, 14, 10, 9.6, 9, 8.8, 1.4, 1.2, 0.8, 0.2, 0];
        var area = new Rect(10, 20, 560, 225);
        var places = TreeMapLayout.Divide(sizes, area);
        for (var i = 0; i < sizes.Length; i++)
        {
            (places[i].Width * places[i].Height).Should().BeApproximately(560 * 225 * sizes[i] / sizes.Sum(), 0.01);
            var bigger = area;
            bigger.Inflate(0.001, 0.001);
            bigger.Contains(places[i]).Should().BeTrue();
            for (var j = 0; j < i; j++)
            {
                var both = Rect.Intersect(places[i], places[j]);
                (both.IsEmpty ? 0 : both.Width * both.Height).Should().BeLessThan(0.01);
            }
        }

        places.Take(7).Should().OnlyContain(p => Math.Max(p.Width / p.Height, p.Height / p.Width) < 3, "boxes, not strips");
        TreeMapLayout.Divide([5], area)[0].Should().Be(area);
        TreeMapLayout.Divide([0, 0], area).Should().OnlyContain(r => r.Width == 0);
    }

    [Fact]
    public void ADrive_SaysWhatIsUsedAndFree()
    {
        const long GB = 1L << 30;
        TreeMapControl.UsageText(new TreeMapItem { Size = 5 * GB, Capacity = 1000 * GB, Free = 400 * GB }).Should().Be($"600 GB used, 400 GB free of 1000 GB");
        TreeMapControl.UsageText(new TreeMapItem { Size = 5 * GB }).Should().Be("5 GB");
    }
}
