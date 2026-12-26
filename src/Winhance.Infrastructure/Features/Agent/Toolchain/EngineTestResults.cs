using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>How one engine test ended the last time it ran.</summary>
/// <param name="Name">Its full name.</param>
/// <param name="Home">The class, script or test path it is written in.</param>
/// <param name="Outcome">"passed", "failed", "skipped" or "unfinished".</param>
/// <param name="RanUtc">When its run ended.</param>
internal sealed record EngineTest(string Name, string Home, string Outcome, IReadOnlyList<string> Categories, DateTime RanUtc, string File);

/// <summary>
/// Reads the result files engines write: Unity's Test Framework (NUnit XML), Godot's GUT and gdUnit (JUnit XML) and
/// Unreal's automation report (JSON). No test is started.
/// </summary>
internal static class EngineTestResults
{
    private const int MaxFiles = 200;
    private const long MaxSize = 64L * 1024 * 1024;

    private static readonly string[] Places = { "testresults", "test-results", "test_results", "test-reports", "tests", "test", "reports", "report", "results", "artifacts", "logs", "automation", "coverage", "junit", "saved" };

    /// <summary>The newest result of every test, and what could not be read.</summary>
    public static (IReadOnlyList<EngineTest> Tests, IReadOnlyList<string> Problems) Read(ProjectListing listing)
    {
        var tests = new List<EngineTest>();
        var problems = new List<string>();
        string PathOf(ProjectFile file) => Path.Combine(listing.Root, file.Relative.Replace('/', '\\'));
        foreach (var file in listing.Files.Where(IsPlace).OrderByDescending(f => f.ModifiedUtc).Where(f => LooksLikeResults(f, ProjectFiles.Text(PathOf(f), 16 * 1024) ?? string.Empty)).Take(MaxFiles))
        {
            var path = PathOf(file);
            try
            {
                if (file.Size > MaxSize || ProjectFiles.Text(path, (int)MaxSize) is not { } text)
                {
                    problems.Add($"{file.Relative} is too large or could not be read.");
                    continue;
                }

                tests.AddRange(file.Extension == ".json" ? Unreal(text, file) : Xml(text, file));
            }
            catch (Exception ex) when (ex is XmlException or JsonException or InvalidOperationException)
            {
                problems.Add($"{file.Relative} is damaged or was not finished, so its tests do not count.");
            }
        }

        return (tests.GroupBy(t => t.Name, StringComparer.Ordinal).Select(g => g.OrderByDescending(t => t.RanUtc).First()).ToList(), problems);
    }

    /// <summary>Result files are looked for at the project's top and in folders named for them, not among its assets.</summary>
    private static bool IsPlace(ProjectFile file) =>
        (file.Extension == ".xml" || file.Name.Equals("index.json", StringComparison.OrdinalIgnoreCase)) && file.Relative.Split('/')[..^1] is var folders
        && (folders.Length == 0 || (file.Generated ? folders[0].ToLowerInvariant() is "saved" or "logs" : folders.Any(f => Places.Contains(f.ToLowerInvariant()))));

    private static bool LooksLikeResults(ProjectFile file, string start) => file.Extension == ".json"
        ? start.Contains("\"reportCreatedOn\"", StringComparison.Ordinal)
        : start.Contains("<test-run", StringComparison.Ordinal) || start.Contains("<testsuite", StringComparison.Ordinal);

    private static IEnumerable<EngineTest> Xml(string text, ProjectFile file)
    {
        using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var root = XDocument.Load(reader).Root!;
        return root.Name.LocalName == "test-run" ? NUnit(root, file) : JUnit(root, file);
    }

    private static List<EngineTest> NUnit(XElement run, ProjectFile file)
    {
        var ran = Ran(file, (string?)run.Attribute("end-time"));
        return run.Descendants("test-case").Select(t => new EngineTest(
            (string?)t.Attribute("fullname") ?? (string?)t.Attribute("name") ?? string.Empty,
            (string?)t.Attribute("classname") ?? string.Empty,
            (string?)t.Attribute("result") switch { "Passed" => "passed", "Failed" => "failed", "Skipped" => "skipped", _ => "unfinished" },
            t.AncestorsAndSelf().Elements("properties").Elements("property").Where(p => (string?)p.Attribute("name") == "Category").Select(p => (string?)p.Attribute("value") ?? string.Empty).Distinct().ToList(),
            ran,
            file.Relative)).ToList();
    }

    private static List<EngineTest> JUnit(XElement root, ProjectFile file) =>
        root.DescendantsAndSelf("testcase").Select(t =>
        {
            var suite = t.Parent;
            var home = (string?)t.Attribute("classname") is { Length: > 0 } c ? c : (string?)suite?.Attribute("name") ?? string.Empty;
            var outcome = t.Element("failure") != null || t.Element("error") != null ? "failed" : t.Element("skipped") != null ? "skipped" : "passed";
            return new EngineTest($"{home}.{(string?)t.Attribute("name")}", home, outcome, Array.Empty<string>(), Ran(file, (string?)suite?.Attribute("timestamp") ?? (string?)root.Attribute("timestamp")), file.Relative);
        }).ToList();

    private static List<EngineTest> Unreal(string text, ProjectFile file)
    {
        using var json = JsonDocument.Parse(text);
        var created = ToolPins.String(json.RootElement, "reportCreatedOn");
        var ran = DateTime.TryParseExact(created, "yyyy.MM.dd-HH.mm.ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) && at < file.ModifiedUtc ? at : file.ModifiedUtc;
        return json.RootElement.GetProperty("tests").EnumerateArray().Select(t =>
        {
            var name = ToolPins.String(t, "fullTestPath") ?? string.Empty;
            return new EngineTest(name, name, ToolPins.String(t, "state") switch { "Success" => "passed", "Fail" => "failed", "Skipped" or "NotRun" => "skipped", _ => "unfinished" }, Array.Empty<string>(), ran, file.Relative);
        }).ToList();
    }

    /// <summary>When a run ended: what the file says, but never later than the file itself. A result copied here later is as old as its run.</summary>
    private static DateTime Ran(ProjectFile file, string? told) =>
        DateTimeOffset.TryParse(told, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) && at.UtcDateTime < file.ModifiedUtc ? at.UtcDateTime : file.ModifiedUtc;
}
