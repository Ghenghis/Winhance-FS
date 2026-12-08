using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using FluentAssertions;
using Winhance.WPF.Features.Common.Resources.Theme;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.Common.ViewModels;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// 2.1: colour schemes on the light and dark bases. Classic stays the 2.0 look; every scheme loads by its stored id
/// and keeps text at 4.5:1 and controls at 3:1 on its base.
/// </summary>
public class ColourSchemeTests
{
    private static readonly string Repo = FindRepo();

    /// <summary>Surfaces text is drawn on.</summary>
    private static readonly string[] TextSurfaces = { "BackgroundColor", "ContentSectionBackgroundColor", "CardBackgroundColor", "SettingsItemBackgroundColor" };

    /// <summary>Every surface, including the raised one used for hover and pop-ups.</summary>
    private static readonly string[] AllSurfaces = TextSurfaces.Append("ElevatedBackgroundColor").ToArray();

    public static IEnumerable<object[]> SchemesOnBases() =>
        AccentSchemes.All.SelectMany(s => new[] { new object[] { s.Id, true }, new object[] { s.Id, false } });

    [Fact]
    public void Ids_Are_Unique_And_Classic_Comes_First()
    {
        AccentSchemes.All.Select(s => s.Id).Should().OnlyHaveUniqueItems();
        AccentSchemes.All[0].Id.Should().Be(AccentSchemes.ClassicId);
        AccentSchemes.All.Select(s => s.Id).Should().Contain(new[] { "pink", "teal", "violet", "amber", "blue", "green", "neon" });
    }

    [Theory]
    [InlineData(null, "classic")]
    [InlineData("", "classic")]
    [InlineData("no-such-scheme", "classic")]
    [InlineData("teal", "teal")]
    [InlineData("NEON", "neon")]
    public void A_Stored_Id_Loads_Its_Scheme_And_Anything_Else_Loads_Classic(string? stored, string expected) =>
        AccentSchemes.Find(stored).Id.Should().Be(expected);

    [Fact]
    public void The_Setting_Defaults_To_Classic()
    {
        var property = typeof(Winhance.WPF.Properties.Settings).GetProperty("AccentScheme")!;
        var attribute = property.GetCustomAttributes(typeof(System.Configuration.DefaultSettingValueAttribute), false)
            .Cast<System.Configuration.DefaultSettingValueAttribute>().Single();
        attribute.Value.Should().Be(AccentSchemes.ClassicId);
    }

    [Fact]
    public void Classic_Dark_Is_The_2_0_Dark_Theme()
    {
        var p = AccentSchemes.Resolve(AccentSchemes.Find("classic"), isDark: true, windowsAccent: Colors.Red);

        p.Accent.Should().Be(Color.FromRgb(255, 222, 0));
        p.Control.Should().Be(Color.FromRgb(255, 222, 0));
        p.TooltipBorder.Should().Be(Color.FromRgb(255, 222, 0));
        p.Scroll.Should().Be(Color.FromRgb(255, 222, 0));
        p.ScrollHover.Should().Be(Color.FromRgb(255, 233, 76));
        p.ScrollPressed.Should().Be(Color.FromRgb(255, 240, 102));
        p.Slider.Should().Be(Color.FromRgb(255, 222, 0));
        p.OnAccent.Should().Be(Color.FromRgb(32, 33, 36));
        p.Progress.Should().Equal(Hex("#22D3EE"), Hex("#3B82F6"), Hex("#8B5CF6"), Hex("#EC4899"));
    }

    [Fact]
    public void Classic_Light_Is_The_2_0_Light_Theme_With_The_Windows_Accent()
    {
        var windowsBlue = Hex("#0078D4");
        var p = AccentSchemes.Resolve(AccentSchemes.Find("classic"), isDark: false, windowsAccent: windowsBlue);

        p.Accent.Should().Be(WindowsLook.Readable(windowsBlue), "the Windows default blue looks as it did in 2.0");
        p.Control.Should().Be(Color.FromRgb(66, 66, 66));
        p.TooltipBorder.Should().Be(Color.FromRgb(66, 66, 66));
        p.Scroll.Should().Be(Color.FromRgb(66, 66, 66));
        p.ScrollHover.Should().Be(Color.FromRgb(102, 102, 102));
        p.ScrollPressed.Should().Be(Color.FromRgb(34, 34, 34));
        p.Slider.Should().Be(Color.FromRgb(240, 240, 240));
        p.OnAccent.Should().Be(Colors.White);

        AccentSchemes.Resolve(AccentSchemes.Find("classic"), false, null).Accent.Should().Be(p.Accent, "no Windows accent falls back to the Windows default blue");
    }

    [Theory]
    [InlineData("#FFDE00")]
    [InlineData("#F9A8D4")]
    [InlineData("#A3E635")]
    [InlineData("#FFFFFF")]
    [InlineData("#0078D4")]
    public void Classic_Light_Keeps_Any_Windows_Accent_Readable(string windowsAccent)
    {
        var p = AccentSchemes.Resolve(AccentSchemes.Find("classic"), false, Hex(windowsAccent));

        foreach (var surface in TextSurfaces)
        {
            AccentSchemes.Contrast(p.Accent, ThemeManager.LightThemeColors[surface]).Should().BeGreaterThanOrEqualTo(4.5, surface);
        }

        AccentSchemes.Contrast(p.OnAccent, p.Accent).Should().BeGreaterThanOrEqualTo(4.5);
    }

    [Theory]
    [MemberData(nameof(SchemesOnBases))]
    public void Accent_Text_Reads_At_4_5_To_1_On_Every_Text_Surface(string id, bool isDark)
    {
        var (p, colours) = Resolve(id, isDark);

        foreach (var surface in TextSurfaces)
        {
            AccentSchemes.Contrast(p.Accent, colours[surface]).Should().BeGreaterThanOrEqualTo(4.5, $"{id} accent on {surface}");
        }
    }

    [Theory]
    [MemberData(nameof(SchemesOnBases))]
    public void Text_On_A_Filled_Accent_Reads_At_4_5_To_1(string id, bool isDark)
    {
        var (p, _) = Resolve(id, isDark);

        AccentSchemes.Contrast(p.OnAccent, p.Accent).Should().BeGreaterThanOrEqualTo(4.5);
    }

    [Theory]
    [MemberData(nameof(SchemesOnBases))]
    public void Controls_Read_At_3_To_1_On_Every_Surface(string id, bool isDark)
    {
        var (p, colours) = Resolve(id, isDark);

        foreach (var surface in AllSurfaces)
        {
            var background = colours[surface];
            AccentSchemes.Contrast(p.Accent, background).Should().BeGreaterThanOrEqualTo(3, $"{id} buttons on {surface}");
            AccentSchemes.Contrast(p.Control, background).Should().BeGreaterThanOrEqualTo(3, $"{id} switches and check boxes on {surface}");
            AccentSchemes.Contrast(p.TooltipBorder, background).Should().BeGreaterThanOrEqualTo(3, $"{id} tooltip border on {surface}");
            AccentSchemes.Contrast(p.Scroll, background).Should().BeGreaterThanOrEqualTo(3, $"{id} scroll bar on {surface}");
            AccentSchemes.Contrast(p.ScrollHover, background).Should().BeGreaterThanOrEqualTo(3, $"{id} scroll bar (hover) on {surface}");
            AccentSchemes.Contrast(p.ScrollPressed, background).Should().BeGreaterThanOrEqualTo(3, $"{id} scroll bar (pressed) on {surface}");
        }
    }

    [Theory]
    [MemberData(nameof(SchemesOnBases))]
    public void Every_Progress_Colour_Reads_At_3_To_1_On_The_Window(string id, bool isDark)
    {
        // Classic on light keeps the 2.0 bar as it was (its cyan start is pale on white); the bar's percentage and
        // text carry the value there. Every new scheme passes on both bases.
        if (id == AccentSchemes.ClassicId && !isDark)
        {
            return;
        }

        var (p, colours) = Resolve(id, isDark);

        p.Progress.Should().HaveCount(4);
        foreach (var stop in p.Progress)
        {
            AccentSchemes.Contrast(stop, colours["BackgroundColor"]).Should().BeGreaterThanOrEqualTo(3, $"{id} progress {stop}");
        }
    }

    [Theory]
    [MemberData(nameof(SchemesOnBases))]
    public void Text_On_A_Selected_Row_Still_Reads(string id, bool isDark)
    {
        // A selected row is the accent at 0x1A alpha (AccentColorLight / PrimaryHueLightBrush) over the surfaces
        // lists sit on: the window, cards and settings rows (as plan C1 measured it in 2.0).
        var (p, colours) = Resolve(id, isDark);

        foreach (var surface in new[] { "BackgroundColor", "CardBackgroundColor", "SettingsItemBackgroundColor" })
        {
            var selected = AccentSchemes.Over(Color.FromArgb(0x1A, p.Accent.R, p.Accent.G, p.Accent.B), colours[surface]);
            AccentSchemes.Contrast(colours["PrimaryTextColor"], selected).Should().BeGreaterThanOrEqualTo(4.5, $"{id} primary text on {surface}");
            AccentSchemes.Contrast(colours["SecondaryTextColor"], selected).Should().BeGreaterThanOrEqualTo(4.5, $"{id} secondary text on {surface}");
        }
    }

    [Fact]
    public void Every_Scheme_Has_A_Name_In_The_English_File()
    {
        var english = JsonSerializer.Deserialize<Dictionary<string, string>>(
            File.ReadAllText(Path.Combine(Repo, "src", "Winhance.WPF", "Localization", "en.json")))!;

        AccentSchemes.All.Select(s => s.NameKey).Where(k => !english.ContainsKey(k)).Should().BeEmpty();
    }

    [Fact]
    public void The_Progress_Bars_Take_Their_Colours_From_The_Scheme()
    {
        var motion = File.ReadAllText(Path.Combine(Repo, "src", "Winhance.WPF", "Features", "Common", "Resources", "Styles", "MotionStyles.xaml"));
        Regex.Matches(motion, "<GradientStop Color=\"#(?![0-9A-F]{2}FFFFFF\")").Should().BeEmpty("only the white light sweep may be written in");
        Regex.Matches(motion, "<GradientStop Color=\"\\{DynamicResource ProgressColor[1-4]\\}\"").Should().HaveCount(8);

        // The defaults before the theme is applied are Classic's.
        var dictionary = File.ReadAllText(Path.Combine(Repo, "src", "Winhance.WPF", "Features", "Common", "Resources", "Theme", "ColorDictionary.xaml"));
        var classic = AccentSchemes.Find("classic").Dark.Progress;
        for (var i = 0; i < 4; i++)
        {
            dictionary.Should().Contain($"<Color x:Key=\"ProgressColor{i + 1}\">#{classic[i].R:X2}{classic[i].G:X2}{classic[i].B:X2}</Color>");
        }
    }

    [Fact]
    public void A_Picker_Swatch_Shows_The_Scheme_On_The_Base_In_Use()
    {
        var neon = AccentSchemes.Find("neon");
        var option = new SchemeOption(neon, "Neon", AccentSchemes.Resolve(neon, true, null));

        option.Id.Should().Be("neon");
        ((SolidColorBrush)option.Accent).Color.Should().Be(neon.Dark.Accent);
        ((SolidColorBrush)option.Control).Color.Should().Be(neon.Dark.Control);
        ((SolidColorBrush)option.Scroll).Color.Should().Be(neon.Dark.Scroll);
        ((LinearGradientBrush)option.Progress).GradientStops.Select(s => s.Color).Should().Equal(neon.Dark.Progress);
        neon.Dark.Accent.Should().NotBe(neon.Dark.Control, "Neon colours areas differently");
    }

    private static (SchemePalette Palette, IReadOnlyDictionary<string, Color> Colours) Resolve(string id, bool isDark) =>
        (AccentSchemes.Resolve(AccentSchemes.Find(id), isDark, Hex("#0078D4")),
         isDark ? ThemeManager.DarkThemeColors : ThemeManager.LightThemeColors);

    private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

    private static string FindRepo()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Winhance.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found");
    }
}
