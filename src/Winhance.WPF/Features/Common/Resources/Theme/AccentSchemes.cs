using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;

namespace Winhance.WPF.Features.Common.Resources.Theme
{
    /// <summary>
    /// 2.1: the colours one scheme gives one base (light or dark). Every accent-coloured part of the app takes its
    /// colour from here: buttons and their hover fill, the selected tab and navigation highlight, switches, check
    /// boxes and focus borders, tooltips' borders, scroll bars, sliders and the progress bar gradient.
    /// </summary>
    /// <param name="Accent">Buttons, highlights, links and accent text.</param>
    /// <param name="OnAccent">Text and icons drawn on a filled accent (a hovered button).</param>
    /// <param name="Control">Check box and combo box borders, the checked switch knob and focus borders.</param>
    /// <param name="TooltipBorder">The border round tooltips.</param>
    /// <param name="Scroll">Scroll bar thumb.</param>
    /// <param name="ScrollHover">Scroll bar thumb under the pointer.</param>
    /// <param name="ScrollPressed">Scroll bar thumb while dragged.</param>
    /// <param name="Slider">The filled part of a slider.</param>
    /// <param name="Progress">The four colours of the progress bar gradient, left to right.</param>
    public sealed record SchemePalette(
        Color Accent,
        Color OnAccent,
        Color Control,
        Color TooltipBorder,
        Color Scroll,
        Color ScrollHover,
        Color ScrollPressed,
        Color Slider,
        IReadOnlyList<Color> Progress);

    /// <summary>A named colour scheme with a palette for the dark base and one for the light base.</summary>
    /// <param name="Id">Stored in the settings; never shown.</param>
    /// <param name="NameKey">The language-file key of the scheme's name.</param>
    /// <param name="Dark">The colours on the dark base.</param>
    /// <param name="Light">The colours on the light base. For <see cref="AccentSchemes.ClassicId"/> the accent is
    /// replaced with the Windows accent colour when Windows has one (2.0 behaviour).</param>
    public sealed record AccentScheme(string Id, string NameKey, SchemePalette Dark, SchemePalette Light);

    /// <summary>
    /// 2.1: the colour schemes. "Classic" is the 2.0 look, unchanged: Winhance yellow on dark, the Windows accent on
    /// light, and the cyan-to-pink progress bar on both. The others colour the same parts in one hue each, except
    /// "Neon", which gives buttons, controls and scroll bars different bright colours.
    /// Every scheme reads at 4.5:1 for accent text and 3:1 for controls on its base (checked by the unit tests).
    /// </summary>
    public static class AccentSchemes
    {
        /// <summary>The scheme 2.0 shipped with, used when nothing (or something unknown) is stored.</summary>
        public const string ClassicId = "classic";

        private static readonly Color DarkOnAccent = Rgb(0x202124);
        private static readonly Color LightOnAccent = Rgb(0xFFFFFF);

        /// <summary>The 2.0 progress bar gradient (cyan, blue, violet, pink).</summary>
        private static readonly Color[] ClassicProgress = { Rgb(0x22D3EE), Rgb(0x3B82F6), Rgb(0x8B5CF6), Rgb(0xEC4899) };

        /// <summary>Gets every scheme, in the order the picker shows them.</summary>
        public static IReadOnlyList<AccentScheme> All { get; } = new[]
        {
            new AccentScheme(
                ClassicId,
                "Scheme_Classic",
                // Exactly the 2.0 dark theme.
                new SchemePalette(
                    Rgb(0xFFDE00), DarkOnAccent, Rgb(0xFFDE00), Rgb(0xFFDE00),
                    Rgb(0xFFDE00), Rgb(0xFFE94C), Rgb(0xFFF066), Rgb(0xFFDE00), ClassicProgress),
                // Exactly the 2.0 light theme: grey controls; the accent is the Windows accent at run time.
                new SchemePalette(
                    Rgb(0x0078D4), LightOnAccent, Rgb(0x424242), Rgb(0x424242),
                    Rgb(0x424242), Rgb(0x666666), Rgb(0x222222), Rgb(0xF0F0F0), ClassicProgress)),
            Single("pink", "Scheme_Pink",
                Rgb(0xFF7AC6), new[] { 0xF9A8D4, 0xF472B6, 0xEC4899, 0xDB2777 },
                Rgb(0xBE185D), new[] { 0xDB2777, 0xBE185D, 0x9D174D, 0x831843 }),
            Single("teal", "Scheme_Teal",
                Rgb(0x2DD4BF), new[] { 0x5EEAD4, 0x2DD4BF, 0x14B8A6, 0x0D9488 },
                Rgb(0x115E59), new[] { 0x0D9488, 0x0F766E, 0x115E59, 0x134E4A }),
            Single("violet", "Scheme_Violet",
                Rgb(0xB69CFF), new[] { 0xDDD6FE, 0xC4B5FD, 0xA78BFA, 0x8B5CF6 },
                Rgb(0x6D28D9), new[] { 0x8B5CF6, 0x7C3AED, 0x6D28D9, 0x5B21B6 }),
            Single("amber", "Scheme_Amber",
                Rgb(0xFBBF24), new[] { 0xFDE68A, 0xFCD34D, 0xFBBF24, 0xF59E0B },
                Rgb(0x92400E), new[] { 0xB45309, 0x9A3412, 0x92400E, 0x78350F }),
            Single("blue", "Scheme_Blue",
                Rgb(0x7AB8FF), new[] { 0x93C5FD, 0x60A5FA, 0x3B82F6, 0x2563EB },
                Rgb(0x1D4ED8), new[] { 0x3B82F6, 0x2563EB, 0x1D4ED8, 0x1E40AF }),
            Single("green", "Scheme_Green",
                Rgb(0x4ADE80), new[] { 0x86EFAC, 0x4ADE80, 0x22C55E, 0x16A34A },
                Rgb(0x166534), new[] { 0x16A34A, 0x15803D, 0x166534, 0x14532D }),
            new AccentScheme(
                "neon",
                "Scheme_Neon",
                // Magenta buttons, cyan controls, lime scroll bars, a cyan-lime-yellow-magenta progress bar.
                Make(true, Rgb(0xFF80E5), Rgb(0x22D3EE), Rgb(0xA3E635), new[] { 0x22D3EE, 0xA3E635, 0xFDE047, 0xFF4FD8 }),
                Make(false, Rgb(0xA21CAF), Rgb(0x155E75), Rgb(0x3F6212), new[] { 0x0E7490, 0x4D7C0F, 0xB45309, 0xA21CAF })),
        };

        /// <summary>Gets the scheme with <paramref name="id"/>, or Classic when there is none.</summary>
        public static AccentScheme Find(string? id) =>
            All.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)) ?? All[0];

        /// <summary>
        /// The colours to use for <paramref name="scheme"/> on the dark or light base. On light, Classic takes
        /// <paramref name="windowsAccent"/> (darkened until white text on it reads at 5:1), as 2.0 did.
        /// </summary>
        public static SchemePalette Resolve(AccentScheme scheme, bool isDark, Color? windowsAccent)
        {
            if (isDark)
            {
                return scheme.Dark;
            }

            if (scheme.Id == ClassicId)
            {
                // 2.1: also 4.5:1 on the grey section background, which some Windows accents missed in 2.0. The
                // Windows default blue already passes, so the default look is unchanged.
                var accent = Utilities.WindowsLook.Readable(windowsAccent ?? scheme.Light.Accent);
                var section = ThemeManager.LightThemeColors["ContentSectionBackgroundColor"];
                for (var i = 0; i < 20 && Contrast(accent, section) < 4.5; i++)
                {
                    accent = Color.FromRgb((byte)(accent.R * 0.9), (byte)(accent.G * 0.9), (byte)(accent.B * 0.9));
                }

                return scheme.Light with { Accent = accent };
            }

            return scheme.Light;
        }

        /// <summary>WCAG relative luminance of <paramref name="c"/> (alpha ignored).</summary>
        public static double Luminance(Color c)
        {
            static double Channel(byte v)
            {
                var s = v / 255.0;
                return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }

            return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
        }

        /// <summary>WCAG contrast ratio between two opaque colours (1 to 21).</summary>
        public static double Contrast(Color a, Color b)
        {
            var la = Luminance(a);
            var lb = Luminance(b);
            return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
        }

        /// <summary><paramref name="top"/> drawn with its own alpha over the opaque <paramref name="bottom"/>.</summary>
        public static Color Over(Color top, Color bottom)
        {
            var a = top.A / 255.0;
            byte Mix(byte t, byte b) => (byte)Math.Round((t * a) + (b * (1 - a)));
            return Color.FromRgb(Mix(top.R, bottom.R), Mix(top.G, bottom.G), Mix(top.B, bottom.B));
        }

        private static AccentScheme Single(string id, string nameKey, Color dark, int[] darkProgress, Color light, int[] lightProgress) =>
            new(id, nameKey, Make(true, dark, dark, dark, darkProgress), Make(false, light, light, light, lightProgress));

        private static SchemePalette Make(bool isDark, Color accent, Color control, Color scroll, int[] progress)
        {
            // Hover and pressed thumbs step away from the background: lighter on dark, darker on light.
            var towards = isDark ? Colors.White : Colors.Black;
            return new SchemePalette(
                accent,
                isDark ? DarkOnAccent : LightOnAccent,
                control,
                control,
                scroll,
                Blend(scroll, towards, isDark ? 0.3 : 0.2),
                Blend(scroll, towards, isDark ? 0.45 : 0.35),
                accent,
                progress.Select(Rgb).ToArray());
        }

        private static Color Blend(Color from, Color to, double amount)
        {
            byte Mix(byte f, byte t) => (byte)Math.Round(f + ((t - f) * amount));
            return Color.FromRgb(Mix(from.R, to.R), Mix(from.G, to.G), Mix(from.B, to.B));
        }

        private static Color Rgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }
}
