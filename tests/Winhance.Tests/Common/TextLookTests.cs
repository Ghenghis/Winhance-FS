using System.Windows;
using System.Windows.Media;
using FluentAssertions;
using Winhance.WPF.Features.Common.Appearance;
using Xunit;

namespace Winhance.Tests.Common;

public class TextLookTests
{
    [Fact]
    public void EachStepOfBoldness_KeepsHeadingsAheadOfTheText()
    {
        for (var step = 0; step <= 2; step++)
        {
            var weights = Enumerable.Range(0, 5).Select(i => TextLook.WeightOf(i, step).ToOpenTypeWeight()).ToList();
            weights.Should().BeInAscendingOrder();
        }

        TextLook.WeightOf(1, 1).Should().Be(FontWeights.SemiBold);
        TextLook.WeightOf(3, 1).Should().Be(FontWeights.Bold);
        TextLook.WeightOf(4, 1).Should().Be(FontWeights.Black);
        TextLook.WeightOf(1, 0).Should().Be(FontWeights.Normal);
    }

    [Fact]
    public void Points_EnlargeEverythingByOneShare()
    {
        TextLook.ZoomOf(0).Should().Be(1);
        (TextLook.ZoomOf(2) * 12).Should().Be(14);
        new TextChoice(99, -3, "no such font").Valid().Should().Be(new TextChoice(4, 0, "stock"));
    }
}
