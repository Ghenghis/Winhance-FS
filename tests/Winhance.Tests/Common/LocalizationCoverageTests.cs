using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Winhance.Tests.Common;

/// <summary>
/// Plan C9: the 2.0 views keep their text in the language files. Every key a view names exists in en.json, and no
/// view has user text written into it (labels, buttons, tooltips, screen-reader names, sentences with a value).
/// </summary>
public class LocalizationCoverageTests
{
    private static readonly string Repo = FindRepo();

    private static readonly Regex Literal = new(
        "(?<![\\w.:])(Text|Content|ToolTip|Header|Title|AutomationProperties\\.Name|AutomationProperties\\.HelpText|EmptyText|NoneFoundText|BusyText|ErrorText|AdminText)=\"(?<v>[^\"{][^\"]*)\"",
        RegexOptions.Compiled);

    private static readonly Regex WordedFormat = new("StringFormat='(?<v>[^']*)'", RegexOptions.Compiled);

    private static readonly Regex Key = new("\\{loc:(?:Localize|LocFormat) (?<k>\\w+)", RegexOptions.Compiled);

    public static IEnumerable<object[]> Views() => ViewFiles().Select(f => new object[] { Path.GetFileName(f) });

    [Theory]
    [MemberData(nameof(Views))]
    public void A_View_Has_No_Text_Written_Into_It(string view)
    {
        var xaml = File.ReadAllText(ViewFiles().Single(f => Path.GetFileName(f) == view));

        var literals = Literal.Matches(xaml).Select(m => m.Groups["v"].Value).Where(IsWords).ToList();
        var formats = WordedFormat.Matches(xaml).Select(m => m.Groups["v"].Value)
            .Where(v => IsWords(Regex.Replace(v, "\\{[^}]*\\}", string.Empty))).ToList();

        literals.Concat(formats).Should().BeEmpty("2.0 views take their text from Localization/en.json");
    }

    [Fact]
    public void Every_Key_A_View_Names_Is_In_The_English_File()
    {
        var english = Strings("en");
        var missing = ViewFiles().SelectMany(f => Key.Matches(File.ReadAllText(f)).Select(m => $"{Path.GetFileName(f)}: {m.Groups["k"].Value}"))
            .Where(k => !english.ContainsKey(k[(k.IndexOf(": ", StringComparison.Ordinal) + 2)..]))
            .Distinct()
            .ToList();

        missing.Should().BeEmpty();
    }

    [Fact]
    public void Sentences_With_A_Value_Keep_Their_Placeholder()
    {
        var english = Strings("en");
        foreach (var file in ViewFiles())
        {
            foreach (Match m in Regex.Matches(File.ReadAllText(file), "\\{loc:LocFormat (?<k>\\w+)"))
            {
                english[m.Groups["k"].Value].Should().Contain("{0", $"{m.Groups["k"].Value} formats a value");
            }
        }
    }

    private static bool IsWords(string v) => Regex.IsMatch(System.Net.WebUtility.HtmlDecode(v), "[A-Za-z]{2,}");

    private static Dictionary<string, string> Strings(string language) =>
        JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(Repo, "src", "Winhance.WPF", "Localization", language + ".json")))!;

    private static IEnumerable<string> ViewFiles() =>
        Directory.GetFiles(Path.Combine(Repo, "src", "Winhance.WPF", "Features", "FileManager", "Views"), "*.xaml")
            .Append(Path.Combine(Repo, "src", "Winhance.WPF", "Features", "AdvancedTools", "Views", "MemoryCleanerView.xaml"))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase);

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
