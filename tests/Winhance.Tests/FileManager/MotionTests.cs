using FluentAssertions;
using Winhance.WPF.Features.Common.Behaviors;
using Xunit;

namespace Winhance.Tests.FileManager;

/// <summary>Motion (plan C15): progress grows from where it was, never backwards.</summary>
public sealed class MotionTests
{
    [Theory]
    [InlineData(25, 50, 0, 0.5)]
    [InlineData(0, 40, 0, 0)]
    [InlineData(60, 40, 0, 1)]
    [InlineData(40, 40, 0, 1)]
    [InlineData(10, 0, 0, 1)]
    [InlineData(15, 20, 10, 0.5)]
    public void Progress_Grows_From_Its_Old_Share(double from, double to, double minimum, double start)
    {
        MotionBehaviors.StartScale(from, to, minimum).Should().BeApproximately(start, 1e-9);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(50, 3, 48)]
    [InlineData(600, 24, 384)]
    [InlineData(10, 500, 384)]
    [InlineData(601, 0, -1)]
    [InlineData(5000, 2, -1)]
    [InlineData(-1, 0, -1)]
    public void Rows_Arrive_One_After_Another_Only_When_Their_List_Just_Changed(long sinceChange, int order, int delay)
    {
        MotionBehaviors.RowDelay(sinceChange, order).Should().Be(delay);
    }
}
