using System.Text.RegularExpressions;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Texts of others (names, notes and results that programs, projects and other people wrote) made fit to stand in a sentence
/// of Winhance's own. A character that is not seen, or that turns the direction of reading, could make a sentence read as
/// another one, and words in a name could pass for Winhance's.
/// </summary>
public static partial class OutsideText
{
    /// <summary>The longest name shown in a sentence.</summary>
    private const int MostOfName = 160;

    /// <summary>The text on one line, with a sign where a character is hidden.</summary>
    public static string Line(string text) => HiddenPattern().Replace(BreakPattern().Replace(text, " "), "\uFFFD");

    /// <summary>The text on one line, without its hidden characters: for names that are compared.</summary>
    public static string Without(string text) => Unhidden(BreakPattern().Replace(text, string.Empty));

    /// <summary>The text without its hidden characters; its lines stay.</summary>
    public static string Unhidden(string text) => HiddenPattern().Replace(text, string.Empty);

    /// <summary>A name for a sentence: one word as it is, anything with spaces in quotes.</summary>
    public static string Name(string text)
    {
        var line = Short(text, MostOfName);
        return SpacePattern().IsMatch(line) ? "\"" + line.Replace('"', '\'') + "\"" : line;
    }

    /// <summary>The text on one line and not longer than a name or a version is.</summary>
    public static string Short(string text, int most = 200)
    {
        var line = Line(text).Trim();
        return line.Length <= most ? line : line[..(char.IsHighSurrogate(line[most - 4]) ? most - 4 : most - 3)] + "...";
    }

    /// <summary>JSON with its hidden characters written out (\u202E), so that whoever reads it sees them. It says the same.</summary>
    public static string InJson(string json) => EveryHiddenPattern().Replace(json, m => $"\\u{(int)m.Value[0]:X4}");

    /// <summary>Control characters and the two line ends of Unicode.</summary>
    [GeneratedRegex(@"[\p{Cc}\p{Zl}\p{Zp}]")]
    private static partial Regex BreakPattern();

    /// <summary>Format characters, letters that show nothing, and the tags that can hide a whole text. What joins an emoji or
    /// the letters of some scripts stays where it can do that: after a character that is not ASCII.</summary>
    [GeneratedRegex(@"[\p{Cf}-[\u200C\u200D]]|(?<![^\x00-\x7F])[\u200C\u200D\uFE00-\uFE0F]|[\u034F\u115F\u1160\u17B4\u17B5\u3164\uFFA0]|\uDB40[\uDC00-\uDFFF]")]
    private static partial Regex HiddenPattern();

    [GeneratedRegex(@"[\p{Cf}\u034F\u115F\u1160\u17B4\u17B5\u3164\uFE00-\uFE0F\uFFA0]")]
    private static partial Regex EveryHiddenPattern();

    [GeneratedRegex(@"\s")]
    private static partial Regex SpacePattern();
}
