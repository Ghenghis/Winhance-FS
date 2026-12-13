using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using FluentAssertions;
using Winhance.WPF.Features.Common.Resources.Theme;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// 2.3.2: the colour catalog (docs/COLOURS.md). Feature and kind colours read at 3:1 on every surface their icons sit
/// on, status text at 4.5:1, in every colour coding on both bases; Stock gives the 2.3.1 look (text colour, accent).
/// </summary>
public class ColorCatalogTests
{
    /// <summary>Surfaces icons, tabs and status text sit on (the selected navigation item is MainContainerBorder).</summary>
    private static readonly string[] Surfaces =
    {
        "BackgroundColor", "ContentSectionBackgroundColor", "CardBackgroundColor", "SettingsItemBackgroundColor",
        "NavigationButtonBackgroundColor", "MainContainerBorderColor",
    };

    private static readonly Color Accent = Color.FromRgb(0xFF, 0xDE, 0x00);

    public static IEnumerable<object[]> CodingsOnBases() =>
        from coding in new[] { ColorCoding.Dark, ColorCoding.Color }
        from isDark in new[] { true, false }
        select new object[] { coding, isDark };

    public static IEnumerable<object[]> Bases() => new[] { new object[] { true }, new object[] { false } };

    [Theory]
    [MemberData(nameof(CodingsOnBases))]
    public void Feature_Icons_And_Marks_Read_At_3_To_1_On_Every_Surface(ColorCoding coding, bool isDark)
    {
        var colours = Colours(isDark);
        foreach (var hue in ColorCatalog.Features)
        {
            var icon = ColorCatalog.FeatureColor(hue, isDark, coding, colours["PrimaryTextColor"]);
            var mark = ColorCatalog.FeatureMark(hue, isDark, coding, Accent);
            foreach (var surface in Surfaces)
            {
                ColorCatalog.Contrast(icon, colours[surface]).Should().BeGreaterThanOrEqualTo(3, $"{hue.Key} icon on {surface} ({coding}, dark={isDark})");
                ColorCatalog.Contrast(mark, colours[surface]).Should().BeGreaterThanOrEqualTo(3, $"{hue.Key} mark on {surface} ({coding}, dark={isDark})");
            }
        }
    }

    [Theory]
    [MemberData(nameof(CodingsOnBases))]
    public void Text_On_A_Selected_Tab_Tint_Still_Reads_At_4_5_To_1(ColorCoding coding, bool isDark)
    {
        // The selected tab: the feature colour at 16% over the section background, primary text on it.
        var colours = Colours(isDark);
        foreach (var hue in ColorCatalog.Features)
        {
            var mark = ColorCatalog.FeatureMark(hue, isDark, coding, Accent);
            var tint = AccentSchemes.Over(Color.FromArgb(0x29, mark.R, mark.G, mark.B), colours["ContentSectionBackgroundColor"]);
            ColorCatalog.Contrast(colours["PrimaryTextColor"], tint).Should().BeGreaterThanOrEqualTo(4.5, $"{hue.Key} selected tab ({coding}, dark={isDark})");
        }
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public void Every_Kind_Of_File_Reads_At_3_To_1_On_Every_Surface(bool isDark)
    {
        var colours = Colours(isDark);
        foreach (var kind in ColorCatalog.Kinds)
        {
            foreach (var surface in Surfaces)
            {
                ColorCatalog.Contrast(ColorCatalog.KindColor(kind.Kind, isDark), colours[surface])
                    .Should().BeGreaterThanOrEqualTo(3, $"{kind.Kind} on {surface} (dark={isDark})");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public void Folder_Icons_Read_At_3_To_1_On_Every_Surface(bool isDark)
    {
        var colours = Colours(isDark);
        var folder = ColorCatalog.Resolve(isDark, ColorCoding.Color, Accent, colours["PrimaryTextColor"]).Single(r => r.Key == "FolderIconBrush").Color;
        foreach (var surface in Surfaces)
        {
            ColorCatalog.Contrast(folder, colours[surface]).Should().BeGreaterThanOrEqualTo(3, $"folder on {surface} (dark={isDark})");
        }
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public void Status_Text_Reads_At_4_5_To_1_On_Every_Surface(bool isDark)
    {
        var colours = Colours(isDark);
        foreach (var status in ColorCatalog.Statuses)
        {
            foreach (var surface in Surfaces)
            {
                ColorCatalog.Contrast(isDark ? status.OnDark : status.OnLight, colours[surface])
                    .Should().BeGreaterThanOrEqualTo(4.5, $"{status.Key} on {surface} (dark={isDark})");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Bases))]
    public void Stock_Is_The_2_3_1_Look(bool isDark)
    {
        var text = Colours(isDark)["PrimaryTextColor"];
        foreach (var hue in ColorCatalog.Features)
        {
            ColorCatalog.FeatureColor(hue, isDark, ColorCoding.Stock, text).Should().Be(text, hue.Key);
            ColorCatalog.FeatureMark(hue, isDark, ColorCoding.Stock, Accent).Should().Be(Accent, hue.Key);
        }
    }

    [Fact]
    public void Dark_And_Color_Differ_For_Every_Area_On_The_Light_Base()
    {
        foreach (var hue in ColorCatalog.Features)
        {
            ColorCatalog.FeatureColor(hue, false, ColorCoding.Dark, Colors.Black)
                .Should().NotBe(ColorCatalog.FeatureColor(hue, false, ColorCoding.Color, Colors.Black), hue.Key);
        }
    }

    [Fact]
    public void Every_Area_Kind_And_Status_Is_Named_Once()
    {
        ColorCatalog.Features.Select(f => f.Key).Should().OnlyHaveUniqueItems();
        ColorCatalog.Kinds.Select(k => k.Kind).Should().OnlyHaveUniqueItems();
        ColorCatalog.Statuses.Select(s => s.Key).Should().BeEquivalentTo(new[] { "Danger", "Warning", "Success", "Info" });
        ColorCatalog.Kinds.Select(k => k.Kind).Should().Contain(new[]
        {
            "documents", "pictures", "video", "music", "archives", "code", "apps", "disk images", "data", "fonts", "system", "other",
        });
    }

    [Fact]
    public void Resolve_Gives_Every_Resource_The_Views_Use()
    {
        var keys = ColorCatalog.Resolve(true, ColorCoding.Color, Accent, Colors.White).Select(r => r.Key).ToList();

        keys.Should().OnlyHaveUniqueItems();
        foreach (var hue in ColorCatalog.Features)
        {
            keys.Should().Contain($"Feature{hue.Key}Brush").And.Contain($"Feature{hue.Key}MarkBrush");
        }

        keys.Should().Contain(new[] { "InfoTextBrush", "DangerSoftBrush", "WarningSoftBrush", "SuccessSoftBrush", "InfoSoftBrush", "FolderIconBrush" });
    }

    [Fact]
    public void Changing_The_Coding_Or_Theme_Again_Changes_The_Colours_Views_Use()
    {
        // The first build froze the named brushes on first use, so a second change failed silently (2026-12-13).
        var resources = new System.Windows.ResourceDictionary();
        var optimize = ColorCatalog.Features.Single(f => f.Key == "Optimize");
        try
        {
            ColorCatalog.Apply(false, ColorCoding.Color, Accent, Colors.Black, resources);
            ((SolidColorBrush)resources["FeatureOptimizeBrush"]).Freeze(); // as WPF does once a view uses it
            var pictures = ColorCatalog.KindBrush("pictures");
            pictures.Color.Should().Be(ColorCatalog.KindColor("pictures", false));

            ColorCatalog.Apply(false, ColorCoding.Dark, Accent, Colors.Black, resources);
            ((SolidColorBrush)resources["FeatureOptimizeBrush"]).Color.Should().Be(optimize.DeepOnLight);

            ColorCatalog.Apply(true, ColorCoding.Stock, Accent, Colors.White, resources);
            ((SolidColorBrush)resources["FeatureOptimizeBrush"]).Color.Should().Be(Colors.White);
            ((SolidColorBrush)resources["FeatureOptimizeMarkBrush"]).Color.Should().Be(Accent);
            ColorCatalog.KindBrush("pictures").Should().BeSameAs(pictures, "view models keep the brush they were given");
            pictures.Color.Should().Be(ColorCatalog.KindColor("pictures", true), "and it follows the theme");
        }
        finally
        {
            ColorCatalog.Apply(true, ColorCoding.Color, Accent, Colors.White, resources);
        }
    }

    [Theory]
    [InlineData("stock", ColorCoding.Stock)]
    [InlineData("DARK", ColorCoding.Dark)]
    [InlineData("color", ColorCoding.Color)]
    [InlineData("", ColorCoding.Color)]
    [InlineData(null, ColorCoding.Color)]
    [InlineData("rainbow", ColorCoding.Color)]
    public void A_Stored_Colour_Coding_Is_Read_Back(string? stored, ColorCoding expected)
    {
        ColorCatalog.Parse(stored).Should().Be(expected);
        ColorCatalog.Parse(ColorCatalog.IdOf(expected)).Should().Be(expected);
    }

    [Fact]
    public void Unknown_Kinds_Take_The_Other_Colour_And_Their_Own_Name()
    {
        ColorCatalog.KindColor("no such kind", false).Should().Be(ColorCatalog.KindColor("other", false));
        ColorCatalog.KindTitle("no such kind").Should().Be("no such kind");
        ColorCatalog.KindTitle("DISK IMAGES").Should().Be("Disk images");
    }

    private static IReadOnlyDictionary<string, Color> Colours(bool isDark) =>
        isDark ? ThemeManager.DarkThemeColors : ThemeManager.LightThemeColors;
}
