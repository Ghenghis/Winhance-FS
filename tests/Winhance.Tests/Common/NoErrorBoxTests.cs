using System;
using System.Runtime.InteropServices;
using System.Threading;
using FluentAssertions;
using Winhance.Infrastructure.Features.Common.Services;
using Xunit;

namespace Winhance.Tests.Common;

public sealed class NoErrorBoxTests
{
    [Fact]
    public void A_Test_Run_That_Crashes_Shows_No_Box_On_The_Screen()
    {
        NoErrorBoxes.IsSet.Should().BeTrue();

        // Windows' own shell library leaves the mode like this when two of its calls overlap.
        _ = SetErrorMode(0x0001);
        SpinWait.SpinUntil(() => NoErrorBoxes.IsModeSet, TimeSpan.FromSeconds(20)).Should().BeTrue("the mode is put back by itself");
    }

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}
