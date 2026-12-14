using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Interop;
using FluentAssertions;
using Winhance.WPF.Features.Common.Services;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// The tray icon's hidden window. It must be a plain Win32 window and not a WPF HwndSource: a hidden HwndSource kept
/// the old Direct3D device after a display change (512 handles on AMD drivers; the 2.3.2 soak).
/// </summary>
public sealed class MessageWindowTests
{
    private const int TestMessage = 0x8000 + 0x51;

    [Fact]
    public void It_Is_A_Hidden_Top_Level_Window_That_Hands_Messages_To_Its_Handler()
    {
        var seen = 0;
        using var window = new MessageWindow("Winhance tray", (int message, IntPtr wParam, IntPtr lParam, out IntPtr result) =>
        {
            result = new IntPtr(42);
            if (message != TestMessage)
            {
                return false;
            }

            seen++;
            return true;
        });

        window.Handle.Should().NotBe(IntPtr.Zero);
        IsWindowVisible(window.Handle).Should().BeFalse();
        GetParent(window.Handle).Should().Be(IntPtr.Zero, "a top-level window also gets broadcasts such as TaskbarCreated");
        Title(window.Handle).Should().Be("Winhance tray");
        SendMessage(window.Handle, TestMessage, IntPtr.Zero, IntPtr.Zero).Should().Be(new IntPtr(42));
        seen.Should().Be(1);
    }

    [Fact]
    public void It_Has_No_Wpf_Render_Target()
    {
        using var window = new MessageWindow("Winhance tray", (int _, IntPtr _, IntPtr _, out IntPtr result) =>
        {
            result = IntPtr.Zero;
            return false;
        });

        HwndSource.FromHwnd(window.Handle).Should().BeNull();
    }

    [Fact]
    public void Dispose_Destroys_The_Window()
    {
        var window = new MessageWindow("Winhance tray", (int _, IntPtr _, IntPtr _, out IntPtr result) =>
        {
            result = IntPtr.Zero;
            return false;
        });
        var handle = window.Handle;

        window.Dispose();

        IsWindow(handle).Should().BeFalse();
        window.Handle.Should().Be(IntPtr.Zero);
        window.Invoking(w => w.Dispose()).Should().NotThrow();
    }

    private static string Title(IntPtr window)
    {
        var text = new StringBuilder(256);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "SendMessageW")]
    private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr GetParent(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW")]
    private static extern int GetWindowText(IntPtr window, StringBuilder text, int count);
}
