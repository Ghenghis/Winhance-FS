using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Winhance.WPF.Features.Common.Resources.Theme
{
    /// <summary>How strongly the app colours its areas (Settings → Colour coding, 2.3.2).</summary>
    public enum ColorCoding
    {
        /// <summary>The 2.3.1 look: icons in the text colour, the scheme's accent for the selection marks.</summary>
        Stock,

        /// <summary>Deep, muted feature colours.</summary>
        Dark,

        /// <summary>Bright feature colours (the default).</summary>
        Color,
    }

    /// <summary>One area's colour: bright and deep, each for the dark and the light base.</summary>
    /// <param name="Key">The resource name part: <c>Feature{Key}Brush</c> and <c>Feature{Key}MarkBrush</c>.</param>
    public sealed record FeatureHue(string Key, Color BrightOnDark, Color BrightOnLight, Color DeepOnDark, Color DeepOnLight);

    /// <summary>One kind of file (the engine's kinds) with its colour on the dark and on the light base.</summary>
    public sealed record KindHue(string Kind, string Title, Color OnDark, Color OnLight);

    /// <summary>A status colour: text (at least 4.5:1) on the dark and on the light base.</summary>
    public sealed record StatusHue(string Key, Color OnDark, Color OnLight);

    /// <summary>
    /// 2.3.2 (docs/COLOURS.md): every colour that means something, in one place. Feature colours mark the area you are
    /// in (navigation, File Manager tabs, page headers); kind colours mark the kind of a file; status colours mark
    /// success, warning, danger and information. Each has a value for the dark and the light base, checked by the
    /// unit tests: at least 3:1 for icons and marks, 4.5:1 for status text. The brushes are kept and recoloured in place
    /// when the theme, scheme or colour coding changes, so everything bound to them changes at once.
    /// </summary>
    public static class ColorCatalog
    {
        /// <summary>The settings value of <see cref="ColorCoding.Stock"/>.</summary>
        public const string StockId = "stock";

        /// <summary>The settings value of <see cref="ColorCoding.Dark"/>.</summary>
        public const string DarkId = "dark";

        /// <summary>The settings value of <see cref="ColorCoding.Color"/> (the default).</summary>
        public const string ColorId = "color";

        /// <summary>How much of a status colour its soft fill holds (drawn over the page).</summary>
        public const byte SoftAlpha = 0x24;

        /// <summary>
        /// The areas, grouped by what they do: the File Manager's find tabs share sky, organise violet, reclaim space
        /// amber, system tools teal, security rose. Bright: Tailwind 400 on dark, 700 on light; deep: 500 and 800.
        /// </summary>
        public static IReadOnlyList<FeatureHue> Features { get; } = new[]
        {
            Hue("SoftwareApps", 0x818CF8, 0x4338CA, 0x6366F1, 0x3730A3),
            Hue("Optimize", 0xFB923C, 0xC2410C, 0xF97316, 0x9A3412),
            Hue("Customize", 0xF472B6, 0xBE185D, 0xEC4899, 0x9D174D),
            Hue("Find", 0x38BDF8, 0x0369A1, 0x0EA5E9, 0x075985),
            Hue("Organize", 0xA78BFA, 0x6D28D9, 0x8B5CF6, 0x5B21B6),
            Hue("Reclaim", 0xFBBF24, 0xB45309, 0xF59E0B, 0x92400E),
            Hue("SystemTools", 0x2DD4BF, 0x0F766E, 0x14B8A6, 0x115E59),
            Hue("Security", 0xFB7185, 0xBE123C, 0xF43F5E, 0x9F1239),
            Hue("Automatic", 0x4ADE80, 0x15803D, 0x22C55E, 0x166534),
            Hue("Settings", 0x94A3B8, 0x475569, 0x94A3B8, 0x334155),
        };

        /// <summary>
        /// The kinds of file (the engine's names). The dark values are the 2.0 ones (Drive Atlas, the space map); the
        /// light values are deeper so the icons read at 3:1 on the light theme too (the 2.0 colours read 1.8 to 3.7:1).
        /// </summary>
        public static IReadOnlyList<KindHue> Kinds { get; } = new[]
        {
            Kind("documents", "Documents", 0x4C8DF6, 0x1D4ED8),
            Kind("pictures", "Pictures", 0xF2A93B, 0xB45309),
            Kind("video", "Video", 0xE5534B, 0xB91C1C),
            Kind("music", "Music", 0xC77DFF, 0x7E22CE),
            Kind("archives", "Archives", 0xB08968, 0x8A5A2B),
            Kind("code", "Code", 0x3FB950, 0x15803D),
            Kind("apps", "Apps", 0x2BB3C0, 0x0E7490),
            Kind("disk images", "Disk images", 0x8E7CF8, 0x4338CA),
            Kind("data", "Data", 0xF778BA, 0xBE185D),
            Kind("fonts", "Fonts", 0xD4C24A, 0xA16207),
            Kind("system", "System", 0x6E7C8C, 0x475569),
            Kind("other", "Other", 0x9AA4AF, 0x52525B),
        };

        /// <summary>
        /// Status text colours. Danger, Warning and Success are the plan C1 values (2.0); Info is new. Each also has a
        /// soft fill (<c>{Key}SoftBrush</c>): the colour at <see cref="SoftAlpha"/> for boxes and badges.
        /// </summary>
        public static IReadOnlyList<StatusHue> Statuses { get; } = new[]
        {
            new StatusHue("Danger", Rgb(0xFF6B66), Rgb(0xC42B1C)),
            new StatusHue("Warning", Rgb(0xF59E0B), Rgb(0x92400E)),
            new StatusHue("Success", Rgb(0x14B8A6), Rgb(0x0F766E)),
            new StatusHue("Info", Rgb(0x60A5FA), Rgb(0x1D4ED8)),
        };

        /// <summary>Folder icons in lists of files and folders: amber, 3:1 or more on both bases.</summary>
        public static readonly Color FolderOnDark = Rgb(0xFBBF24);

        /// <summary>Folder icons on the light base.</summary>
        public static readonly Color FolderOnLight = Rgb(0xB45309);

        private static readonly Dictionary<string, SolidColorBrush> Live = new(StringComparer.OrdinalIgnoreCase);

        private static readonly object Gate = new();

        /// <summary>Gets the colour coding in use (set by <see cref="Apply"/>).</summary>
        public static ColorCoding Coding { get; private set; } = ColorCoding.Color;

        /// <summary>Gets a value indicating whether the dark base is in use (set by <see cref="Apply"/>).</summary>
        public static bool IsDark { get; private set; } = true;

        /// <summary>Reads a stored value: "stock", "dark" or "color"; anything else is Color.</summary>
        public static ColorCoding Parse(string? id) => id?.Trim().ToLowerInvariant() switch
        {
            StockId => ColorCoding.Stock,
            DarkId => ColorCoding.Dark,
            _ => ColorCoding.Color,
        };

        /// <summary>The settings value of <paramref name="coding"/>.</summary>
        public static string IdOf(ColorCoding coding) => coding switch
        {
            ColorCoding.Stock => StockId,
            ColorCoding.Dark => DarkId,
            _ => ColorId,
        };

        /// <summary>The colour of a feature's icons: the text colour in Stock, else the feature's hue.</summary>
        public static Color FeatureColor(FeatureHue hue, bool isDark, ColorCoding coding, Color text) => coding switch
        {
            ColorCoding.Stock => text,
            ColorCoding.Dark => isDark ? hue.DeepOnDark : hue.DeepOnLight,
            _ => isDark ? hue.BrightOnDark : hue.BrightOnLight,
        };

        /// <summary>The colour of a feature's selection mark (side bar, tab underline): the accent in Stock.</summary>
        public static Color FeatureMark(FeatureHue hue, bool isDark, ColorCoding coding, Color accent) =>
            coding == ColorCoding.Stock ? accent : FeatureColor(hue, isDark, coding, accent);

        /// <summary>The colour of a kind of file on the dark or light base ("other" for an unknown kind).</summary>
        public static Color KindColor(string kind, bool isDark)
        {
            var hue = Kinds.FirstOrDefault(k => string.Equals(k.Kind, kind, StringComparison.OrdinalIgnoreCase))
                ?? Kinds[^1];
            return isDark ? hue.OnDark : hue.OnLight;
        }

        /// <summary>The title of a kind ("Disk images"), or the kind itself when it is not in the table.</summary>
        public static string KindTitle(string kind) =>
            Kinds.FirstOrDefault(k => string.Equals(k.Kind, kind, StringComparison.OrdinalIgnoreCase))?.Title ?? kind;

        /// <summary>The live brush of a kind of file (recoloured with the theme).</summary>
        public static SolidColorBrush KindBrush(string kind)
        {
            var hue = Kinds.FirstOrDefault(k => string.Equals(k.Kind, kind, StringComparison.OrdinalIgnoreCase))
                ?? Kinds[^1];
            return Get("Kind." + hue.Kind, IsDark ? hue.OnDark : hue.OnLight);
        }

        /// <summary>The live brush of a status: "Danger", "Warning", "Success", "Info" (text colour).</summary>
        public static SolidColorBrush StatusBrush(string key)
        {
            var hue = Statuses.First(s => string.Equals(s.Key, key, StringComparison.OrdinalIgnoreCase));
            return Get(hue.Key + "TextBrush", IsDark ? hue.OnDark : hue.OnLight);
        }

        /// <summary>
        /// Every resource the catalog gives for the dark or light base and <paramref name="coding"/>:
        /// <c>Feature{Key}Brush</c> (icons), <c>Feature{Key}MarkBrush</c> (selection marks), <c>InfoTextBrush</c> and
        /// <c>{Status}SoftBrush</c>. Danger, Warning and Success text keep their 2.0 keys, set by the theme manager.
        /// </summary>
        public static IReadOnlyList<(string Key, Color Color)> Resolve(bool isDark, ColorCoding coding, Color accent, Color text)
        {
            var list = new List<(string, Color)>();
            foreach (var hue in Features)
            {
                list.Add(($"Feature{hue.Key}Brush", FeatureColor(hue, isDark, coding, text)));
                list.Add(($"Feature{hue.Key}MarkBrush", FeatureMark(hue, isDark, coding, accent)));
            }

            foreach (var status in Statuses)
            {
                var c = isDark ? status.OnDark : status.OnLight;
                list.Add(($"{status.Key}SoftBrush", Color.FromArgb(SoftAlpha, c.R, c.G, c.B)));
            }

            var info = Statuses.First(s => s.Key == "Info");
            list.Add(("InfoTextBrush", isDark ? info.OnDark : info.OnLight));

            // Folder icons where a list shows files and folders together (was gold #FFD700: 1.4:1 on the light theme).
            list.Add(("FolderIconBrush", isDark ? FolderOnDark : FolderOnLight));
            return list;
        }

        /// <summary>
        /// Puts the named colours in <paramref name="resources"/> (views use them with <c>DynamicResource</c>) and
        /// recolours the live kind and status brushes that view models hand out (never put in resources, so they stay
        /// changeable). Call on the UI thread.
        /// </summary>
        public static void Apply(bool isDark, ColorCoding coding, Color accent, Color text, ResourceDictionary? resources)
        {
            IsDark = isDark;
            Coding = coding;
            // Named resources get a new frozen brush each time: WPF freezes a brush in the application's resources once a
            // view uses it, so it cannot be recoloured in place; DynamicResource follows the new one.
            if (resources != null)
            {
                foreach (var (key, color) in Resolve(isDark, coding, accent, text))
                {
                    var brush = new SolidColorBrush(color);
                    brush.Freeze();
                    resources[key] = brush;
                }
            }

            foreach (var kind in Kinds)
            {
                Set("Kind." + kind.Kind, isDark ? kind.OnDark : kind.OnLight);
            }

            foreach (var status in Statuses)
            {
                Set(status.Key + "TextBrush", isDark ? status.OnDark : status.OnLight);
            }
        }

        /// <summary>WCAG contrast between two colours (alpha ignored).</summary>
        public static double Contrast(Color a, Color b) => AccentSchemes.Contrast(a, b);

        /// <summary>Gets the live brush <paramref name="key"/> (made in <paramref name="color"/> if there is none yet).</summary>
        private static SolidColorBrush Get(string key, Color color)
        {
            lock (Gate)
            {
                if (!Live.TryGetValue(key, out var brush))
                {
                    brush = Create(color);
                    Live[key] = brush;
                }

                return brush;
            }
        }

        /// <summary>Recolours the live brush <paramref name="key"/> (UI thread: <see cref="Apply"/>).</summary>
        private static SolidColorBrush Set(string key, Color color)
        {
            lock (Gate)
            {
                if (Live.TryGetValue(key, out var brush) && brush.CheckAccess())
                {
                    if (brush.Color != color)
                    {
                        brush.Color = color;
                    }

                    return brush;
                }

                // None yet, or one made on another thread with no UI thread to hand it to (unit tests): a new one.
                brush = Create(color);
                Live[key] = brush;
                return brush;
            }
        }

        /// <summary>A brush owned by the UI thread when there is one, so any thread may hand it to a view.</summary>
        private static SolidColorBrush Create(Color color)
        {
            var dispatcher = Application.Current?.Dispatcher;
            return dispatcher == null || dispatcher.CheckAccess()
                ? new SolidColorBrush(color)
                : dispatcher.Invoke(() => new SolidColorBrush(color));
        }

        private static FeatureHue Hue(string key, int brightDark, int brightLight, int deepDark, int deepLight) =>
            new(key, Rgb(brightDark), Rgb(brightLight), Rgb(deepDark), Rgb(deepLight));

        private static KindHue Kind(string kind, string title, int onDark, int onLight) =>
            new(kind, title, Rgb(onDark), Rgb(onLight));

        private static Color Rgb(int rgb) => Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }
}
