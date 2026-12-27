using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Winhance.Core.Features.Common.Helpers;

namespace Winhance.WPF.Features.Common.Appearance;

/// <summary>A font the user can choose.</summary>
/// <param name="Id">What is saved; never changes.</param>
/// <param name="File">Its family inside the app, or null for the font the app was designed with.</param>
public sealed record FontChoice(string Id, string Name, string About, string? File);

/// <summary>What the user chose for all text of the app.</summary>
/// <param name="Points">0 to 4: how many points the usual text grows; everything else grows by the same share.</param>
/// <param name="Boldness">0 to 2 steps; each step makes every text one weight heavier, so headings stay ahead of the text.</param>
public sealed record TextChoice(int Points, int Boldness, string Font)
{
    public static TextChoice Stock { get; } = new(0, 0, FontChoices.StockId);

    public TextChoice Valid() => new(Math.Clamp(Points, 0, 4), Math.Clamp(Boldness, 0, 2), FontChoices.Find(Font).Id);
}

/// <summary>The fonts that come with the app (Resources/Fonts, with their licences) and the standard one.</summary>
public static class FontChoices
{
    public const string StockId = "stock";

    public static IReadOnlyList<FontChoice> All { get; } =
    [
        new(StockId, "Standard", "The font Winhance is designed with", null),
        new("inter", "Inter", "Modern and clear", "WFS Text 01"),
        new("poppins", "Poppins", "Modern, round shapes", "WFS Text 02"),
        new("nunito", "Nunito", "Soft and friendly", "WFS Text 03"),
        new("montserrat", "Montserrat", "Wide and confident", "WFS Text 04"),
        new("lexend", "Lexend", "Made to be read faster", "WFS Text 05"),
        new("atkinson", "Atkinson Hyperlegible", "Made for people with low vision", "WFS Text 06"),
        new("roboto-slab", "Roboto Slab", "Strong, with small feet", "WFS Text 07"),
        new("jetbrains-mono", "JetBrains Mono", "Every letter equally wide", "WFS Text 08"),
        new("orbitron", "Orbitron", "Science fiction", "WFS Text 09"),
        new("comfortaa", "Comfortaa", "Rounded", "WFS Text 10"),
        new("cinzel", "Cinzel", "Roman capitals", "WFS Text 11"),
        new("caveat", "Caveat", "Handwriting", "WFS Text 12"),
        new("old-english", "Old English", "Blackletter", "WFS Text 13"),
    ];

    public static FontChoice Find(string? id) => All.FirstOrDefault(f => f.Id == id) ?? All[0];
}

/// <summary>
/// Size, boldness and font of all text, changed for the whole app at once and always in proportion. Size enlarges
/// whole windows by one factor, boxes and icons too, so nothing is cut off. Boldness moves every weight up the same
/// steps. A font is fitted to the width and line height of the standard one, so it takes the same space.
/// </summary>
public static class TextLook
{
    public const string WeightPrefix = "TextWeight";
    public const string FontKey = "TextFont";
    public const string TitleFontKey = "TextFontTitle";
    public const string ButtonFontKey = "TextFontButton";
    public const string ZoomKey = "TextZoom";

    /// <summary>Letters about as often as texts use them.</summary>
    private const string Sample = "The quick brown fox jumps over the lazy dog and finds all the files it needs on Drive C 0123456789 ";

    private static readonly FontWeight[] Ladder = [FontWeights.Light, FontWeights.Normal, FontWeights.Medium, FontWeights.SemiBold, FontWeights.Bold, FontWeights.Black];
    private static readonly string[] Names = ["Light", "Normal", "Medium", "SemiBold", "Bold"];
    private static bool _watching;

    public static TextChoice Current { get; private set; } = TextChoice.Stock;

    public static event Action? Changed;

    private static string SavedFile => AppDataPaths.InRoot("Config", "text-look.json");

    /// <summary>Applies what was saved, and from now on dresses every window, tooltip and menu that opens.</summary>
    public static void Start()
    {
        var saved = TextChoice.Stock;
        try
        {
            if (File.Exists(SavedFile))
            {
                saved = JsonSerializer.Deserialize<TextChoice>(File.ReadAllText(SavedFile)) ?? saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Unreadable: the standard look.
        }

        Apply(saved);
        if (_watching)
        {
            return;
        }

        _watching = true;
        foreach (var type in new[] { typeof(Window), typeof(ToolTip), typeof(ContextMenu) })
        {
            EventManager.RegisterClassHandler(type, FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((sender, _) => Dress((Control)sender)));
        }
    }

    /// <summary>Changes the look at once and remembers it.</summary>
    /// <returns>False when it could not be saved; it then lasts until the app closes.</returns>
    public static bool Set(TextChoice choice)
    {
        Apply(choice);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SavedFile)!);
            File.WriteAllText(SavedFile + ".tmp", JsonSerializer.Serialize(Current));
            File.Move(SavedFile + ".tmp", SavedFile, true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void Apply(TextChoice choice)
    {
        Current = choice.Valid();
        var resources = Application.Current.Resources;
        for (var i = 0; i < Names.Length; i++)
        {
            resources[WeightPrefix + Names[i]] = WeightOf(i, Current.Boldness);
        }

        var font = FontChoices.Find(Current.Font);
        var family = font.File == null ? null : Fitted(font.File);
        resources[FontKey] = family ?? new FontFamily("Segoe UI");
        resources[TitleFontKey] = family ?? new FontFamily("Helvetica Neue");
        resources[ButtonFontKey] = family ?? new FontFamily("Futura");
        var zoom = ZoomOf(Current.Points);
        var scale = new ScaleTransform(zoom, zoom);
        scale.Freeze();
        resources[ZoomKey] = scale;
        Changed?.Invoke();
    }

    /// <summary>The usual text is 12 points high: two points more make everything 14/12 as large.</summary>
    public static double ZoomOf(int points) => (12.0 + points) / 12;

    /// <summary>Light, Medium and the rest each move the same number of clearly visible steps.</summary>
    internal static FontWeight WeightOf(int name, int boldness)
    {
        // Normal to SemiBold to Bold to Black are the steps an eye sees; Light first becomes Normal.
        var weight = Ladder[name];
        for (var i = 0; i < boldness; i++)
        {
            weight = weight.ToOpenTypeWeight() switch
            {
                < 400 => FontWeights.Normal,
                < 600 => FontWeights.SemiBold,
                < 700 => FontWeights.Bold,
                _ => FontWeights.Black,
            };
        }

        return weight;
    }

    /// <summary>A font of the app; letters it does not have come from the standard font. The files themselves are made to
    /// the width and line height of the standard font at every weight, so any of them takes the same space.</summary>
    internal static FontFamily Fitted(string file) =>
        new(new Uri("pack://application:,,,/Winhance;component/"), "./Resources/Fonts/#" + file + ", Segoe UI");

    /// <summary>The width of an ordinary text one point high, or 0 when the font itself is not found.</summary>
    internal static double WidthOf(FontFamily font, FontWeight weight)
    {
        if (!new Typeface(font, FontStyles.Normal, weight, FontStretches.Normal).TryGetGlyphTypeface(out var glyphs))
        {
            return 0;
        }

        return Sample.Sum(c => glyphs.CharacterToGlyphMap.TryGetValue(c, out var glyph) ? glyphs.AdvanceWidths[glyph] : 0.5);
    }

    private static void Dress(Control control)
    {
        if (control.ReadLocalValue(Control.FontWeightProperty) != DependencyProperty.UnsetValue)
        {
            return; // dressed before, or meant to differ
        }

        control.SetResourceReference(Control.FontFamilyProperty, FontKey);
        control.SetResourceReference(Control.FontWeightProperty, WeightPrefix + "Normal");
        if (control is Window { Content: FrameworkElement content })
        {
            content.SetResourceReference(FrameworkElement.LayoutTransformProperty, ZoomKey);
        }
        else if (control is not Window)
        {
            control.SetResourceReference(FrameworkElement.LayoutTransformProperty, ZoomKey);
        }
    }
}
