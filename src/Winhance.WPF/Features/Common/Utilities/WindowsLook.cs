using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace Winhance.WPF.Features.Common.Utilities
{
    /// <summary>
    /// Plan C10: the Windows 11 look. Mica behind the main window where Windows offers it (Windows 11 22H2 and later),
    /// rounded window corners from Windows, and the Windows accent colour for the light theme. Everything falls back to
    /// the app's own look on older Windows, or when transparency effects are off in Windows settings.
    /// </summary>
    public static class WindowsLook
    {
        private const int DwmwaWindowCornerPreference = 33;
        private const int DwmwaSystemBackdropType = 38;
        private const int DwmwcpRound = 2;
        private const int DwmsbtMainWindow = 2; // Mica

        /// <summary>Gets a value indicating whether Mica is drawn behind the main window.</summary>
        public static bool MicaActive { get; private set; }

        /// <summary>How opaque the window's own background is with Mica behind it: enough to keep text easy to read,
        /// light enough that the desktop's tint shows through.</summary>
        public const byte MicaBackgroundAlpha = 0xE0;

        /// <summary>Gets a value indicating whether this Windows can draw Mica (Windows 11 22H2, build 22621, or later).</summary>
        public static bool MicaSupported => Environment.OSVersion.Version.Build >= 22621;

        /// <summary>Asks Windows for rounded corners and Mica on <paramref name="window"/> once it has a handle.</summary>
        public static void Apply(Window window)
        {
            if (Environment.GetEnvironmentVariable("WINHANCE_NO_MICA") == "1")
            {
                return;
            }

            void OnSource(object? sender, EventArgs e)
            {
                window.SourceInitialized -= OnSource;
                var hwnd = new WindowInteropHelper(window).Handle;
                if (hwnd == IntPtr.Zero)
                {
                    return;
                }

                var round = DwmwcpRound;
                _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref round, sizeof(int));
                if (!MicaSupported || !TransparencyOn())
                {
                    return;
                }

                // The backdrop shows where the window's own drawing is see-through.
                if (HwndSource.FromHwnd(hwnd)?.CompositionTarget is { } target)
                {
                    target.BackgroundColor = Colors.Transparent;
                }

                var mica = DwmsbtMainWindow;
                MicaActive = DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref mica, sizeof(int)) == 0;
                if (MicaActive && Application.Current?.Resources["WindowBackground"] is SolidColorBrush brush)
                {
                    // The theme was applied before the window had a handle; let the backdrop through now.
                    Application.Current.Resources["WindowBackground"] = new SolidColorBrush(Background(brush.Color));
                }
            }

            window.SourceInitialized += OnSource;
        }

        /// <summary>The background colour to use: a little see-through when Mica is behind the window.</summary>
        public static Color Background(Color color) => MicaActive ? Color.FromArgb(MicaBackgroundAlpha, color.R, color.G, color.B) : color;

        /// <summary>The Windows accent colour, or null when Windows does not say.</summary>
        public static Color? AccentColor()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\DWM");
                if (key?.GetValue("AccentColor") is int abgr)
                {
                    // Stored as 0xAABBGGRR.
                    return Color.FromRgb((byte)(abgr & 0xFF), (byte)((abgr >> 8) & 0xFF), (byte)((abgr >> 16) & 0xFF));
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
            {
                // No accent colour: the theme's own stays.
            }

            return null;
        }

        /// <summary>Whether "Transparency effects" is on in Windows settings.</summary>
        public static bool TransparencyOn()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return key?.GetValue("EnableTransparency") is not int on || on != 0;
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or System.IO.IOException)
            {
                return false;
            }
        }

        /// <summary>
        /// A light accent is darkened until it reads at 5:1 against white, so white text on it and accent text on the
        /// light theme's off-white backgrounds both stay at 4.5:1 or better (plan C1).
        /// </summary>
        public static Color Readable(Color accent)
        {
            var c = accent;
            for (var i = 0; i < 20 && Contrast(c, Colors.White) < 5.0; i++)
            {
                c = Color.FromRgb((byte)(c.R * 0.9), (byte)(c.G * 0.9), (byte)(c.B * 0.9));
            }

            return c;
        }

        /// <summary>WCAG contrast ratio of two colours.</summary>
        public static double Contrast(Color a, Color b)
        {
            static double L(Color c)
            {
                static double Ch(byte v)
                {
                    var s = v / 255.0;
                    return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
                }

                return (0.2126 * Ch(c.R)) + (0.7152 * Ch(c.G)) + (0.0722 * Ch(c.B));
            }

            var (x, y) = (L(a), L(b));
            return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
