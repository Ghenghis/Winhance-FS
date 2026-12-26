using FluentAssertions;
using Xunit;

namespace Winhance.Tests.Common;

public sealed class NoErrorBoxTests
{
    [Fact]
    public void A_Test_Run_That_Crashes_Shows_No_Box_On_The_Screen() =>
        (TestDataRoot.GetErrorMode() & TestDataRoot.NoErrorBoxes).Should().Be(TestDataRoot.NoErrorBoxes);
}
