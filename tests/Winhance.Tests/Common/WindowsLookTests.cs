using System.Windows.Media;
using FluentAssertions;
using Winhance.WPF.Features.Common.Utilities;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>Plan C10 and C1: the Windows accent colour stays readable, and contrast is measured the WCAG way.</summary>
public class WindowsLookTests
{
    [Fact]
    public void Contrast_Matches_The_Wcag_Formula()
    {
        WindowsLook.Contrast(Colors.Black, Colors.White).Should().BeApproximately(21.0, 0.01);
        WindowsLook.Contrast(Colors.White, Colors.White).Should().BeApproximately(1.0, 0.001);
        WindowsLook.Contrast(Color.FromRgb(0x76, 0x76, 0x76), Colors.White).Should().BeApproximately(4.54, 0.02);
    }

    [Theory]
    [InlineData(0xFF, 0xDE, 0x00)] // yellow
    [InlineData(0x00, 0x78, 0xD4)] // Windows blue
    [InlineData(0x9E, 0xF0, 0xF0)] // pale cyan
    [InlineData(0x10, 0x10, 0x10)] // nearly black
    public void A_Light_Accent_Is_Darkened_Until_White_Text_Reads(byte r, byte g, byte b)
    {
        var accent = WindowsLook.Readable(Color.FromRgb(r, g, b));

        WindowsLook.Contrast(accent, Colors.White).Should().BeGreaterThanOrEqualTo(4.5);
    }

    [Fact]
    public void A_Dark_Enough_Accent_Is_Kept()
    {
        var blue = Color.FromRgb(0x00, 0x5A, 0x9E);

        WindowsLook.Readable(blue).Should().Be(blue);
    }

    [Fact]
    public void Without_Mica_The_Background_Stays_Opaque()
    {
        WindowsLook.MicaActive.Should().BeFalse("no window asked for Mica in tests");
        WindowsLook.Background(Color.FromRgb(32, 32, 32)).A.Should().Be(255);
    }
}
