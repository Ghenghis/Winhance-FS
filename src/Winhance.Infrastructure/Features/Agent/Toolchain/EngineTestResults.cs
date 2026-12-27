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
/// <param name="StartedUtc">When its run began: what was changed later was not tested.</param>
/// <param name="EndedUtc">When its run ended.</param>
internal sealed record EngineTest(string Name, string Home, string Outcome, IReadOnlyList<string> Categories, DateTime StartedUtc, DateTime EndedUtc, string File);

/// <param name="Tests">The newest result of every test.</param>
/// <param name="Files">Every result file that was found. They are written by a run, so no result depends on them.</param>
/// <param name="Problems">What could not be read.</param>
internal sealed record EngineTestRuns(IReadOnlyList<EngineTest> Tests, IReadOnlyList<string> Files, IReadOnlyList<string> Problems);

/// <summary>
/// Reads the result files engines write: Unity's Test Framework (NUnit XML), Godot's GUT and gdUnit (JUnit XML) and
/// Unreal's automation report (JSON). No test is started.
/// </summary>
internal static class EngineTestResults
{
    private const int MaxFiles = 200;
    private const long MaxSize = 64L * 1024 * 1024;

    /// <summary>How deep suites are inside each other at most; engines write a few dozen levels. (Reading into a tree looks up through all
    /// the levels for every element, so a small file with thousands of them would take minutes.)</summary>
    private const int MaxDepth = 500;

    private static readonly string[] Places = { "testresults", "test-results", "test_results", "test-reports", "tests", "test", "reports", "report", "results", "artifacts", "logs", "automation", "coverage", "junit", "saved" };

    public static EngineTestRuns Read(ProjectListing listing)
    {
        var tests = new List<EngineTest>();
        var files = new List<string>();
        var problems = new List<string>();
        string PathOf(ProjectFile file) => Path.Combine(listing.Root, file.Relative.Replace('/', '\\'));
        foreach (var file in listing.Files.Where(IsPlace).OrderByDescending(f => f.ModifiedUtc).Where(f => LooksLikeResults(f, ProjectFiles.Text(PathOf(f), 16 * 1024) ?? string.Empty)).Take(MaxFiles))
        {
            var path = PathOf(file);
            files.Add(file.Relative);
            try
            {
                if (file.Size > MaxSize || ProjectFiles.Text(path, (int)MaxSize) is not { } text)
                {
                    problems.Add($"{file.Relative} is too large or could not be read.");
                    continue;
                }

                tests.AddRange(file.Extension == ".json" ? Unreal(text, file) : Xml(text, file));
            }
            catch (Exception ex) when (ex is XmlException or JsonException or InvalidOperationException or KeyNotFoundException)
            {
                problems.Add($"{file.Relative} is damaged or was not finished, so its tests do not count.");
            }
        }

        return new EngineTestRuns(tests.GroupBy(t => t.Name, StringComparer.Ordinal).Select(g => g.OrderByDescending(t => t.EndedUtc).First()).ToList(), files, problems);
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
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using (var levels = XmlReader.Create(new StringReader(text), settings))
        {
            while (levels.Read())
            {
                if (levels.Depth > MaxDepth)
                {
                    throw new XmlException("No test report has so many levels.");
                }
            }
        }

        using var reader = XmlReader.Create(new StringReader(text), settings);
        var root = XDocument.Load(reader).Root!;
        return root.Name.LocalName == "test-run" ? NUnit(root, file) : JUnit(root, file);
    }

    private static List<EngineTest> NUnit(XElement run, ProjectFile file)
    {
        var (started, ended) = Span(file, Time(run, "start-time"), Time(run, "end-time"), Seconds(run, "duration"));

        // Read once for each suite: one with thousands of tests would else be gone through again for every one of them.
        var known = new Dictionary<XElement, IReadOnlyList<string>>();
        IReadOnlyList<string> Categories(XElement of)
        {
            if (!known.TryGetValue(of, out var names))
            {
                known[of] = names = of.Elements("properties").Elements("property").Where(p => (string?)p.Attribute("name") == "Category").Select(p => (string?)p.Attribute("value") ?? string.Empty).ToList();
            }

            return names;
        }

        return run.Descendants("test-case").Select(t => new EngineTest(
            (string?)t.Attribute("fullname") ?? (string?)t.Attribute("name") ?? string.Empty,
            (string?)t.Attribute("classname") ?? string.Empty,
            (string?)t.Attribute("result") switch { "Passed" => "passed", "Failed" => "failed", "Skipped" => "skipped", _ => "unfinished" },
            t.AncestorsAndSelf().SelectMany(Categories).Distinct().ToList(),
            started,
            ended,
            file.Relative)).ToList();
    }

    private static List<EngineTest> JUnit(XElement root, ProjectFile file)
    {
        // Every suite has its own time, but the code of all of them was loaded before the first one began.
        var told = root.DescendantsAndSelf().Select(e => Time(e, "timestamp")).Where(t => t != null).Min();
        var seconds = new[] { Seconds(root, "time"), root.Elements("testsuite").Sum(s => Seconds(s, "time")), root.Descendants("testcase").Sum(t => Seconds(t, "time")) }.Max();
        var (started, ended) = Span(file, told, null, seconds);
        return root.DescendantsAndSelf("testcase").Select(t =>
        {
            var home = (string?)t.Attribute("classname") is { Length: > 0 } c ? c : (string?)t.Parent?.Attribute("name") ?? string.Empty;
            return new EngineTest($"{home}.{(string?)t.Attribute("name")}", home, Outcome(t), Array.Empty<string>(), started, ended, file.Relative);
        }).ToList();
    }

    /// <summary>How a JUnit test ended. Many tools only write a child for what went wrong; others also say it in "status" and
    /// "result", as GoogleTest does for a test that is turned off (notrun, suppressed) and so has no child at all.</summary>
    private static string Outcome(XElement test)
    {
        var words = new[] { "status", "result" }.Select(n => ((string?)test.Attribute(n) ?? string.Empty).Trim().ToLowerInvariant()).Where(w => w.Length > 0).ToList();
        return test.Element("failure") != null || test.Element("error") != null || words.Exists(w => w is "fail" or "failed" or "failure" or "error") ? "failed"
            : test.Element("skipped") != null || words.Exists(w => w is "notrun" or "suppressed" or "skip" or "skipped" or "disabled" or "ignored" or "pending") ? "skipped"
            : words.TrueForAll(w => w is "pass" or "passed" or "success" or "ok" or "run" or "completed") ? "passed"
            : "unfinished";
    }

    private static List<EngineTest> Unreal(string text, ProjectFile file)
    {
        using var json = JsonDocument.Parse(text);
        var created = ToolPins.String(json.RootElement, "reportCreatedOn");
        var (started, ended) = Span(
            file,
            null,
            DateTime.TryParseExact(created, "yyyy.MM.dd-HH.mm.ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : null,
            ReplayLibrary.Number(json.RootElement, "totalDuration") ?? 0);
        return json.RootElement.GetProperty("tests").EnumerateArray().Select(t =>
        {
            var name = ToolPins.String(t, "fullTestPath") ?? string.Empty;
            return new EngineTest(name, name, ToolPins.String(t, "state") switch { "Success" => "passed", "Fail" => "failed", "Skipped" or "NotRun" => "skipped", _ => "unfinished" }, Array.Empty<string>(), started, ended, file.Relative);
        }).ToList();
    }

    /// <summary>When a run began and ended: what the file says, but never later than the file itself. A result copied here
    /// later is as old as its run. The start is at least the length of the run before the end, whatever is said of it.</summary>
    /// <param name="seconds">How long the run took; 0 when the file does not say.</param>
    internal static (DateTime Started, DateTime Ended) Span(ProjectFile file, DateTime? started, DateTime? ended, double seconds)
    {
        var length = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, 7 * 24 * 3600));
        var end = ended ?? started + length;
        var last = end < file.ModifiedUtc ? end.Value : file.ModifiedUtc;
        var first = last - length;
        return (started < first ? started.Value : first, last);
    }

    private static DateTime? Time(XElement element, string name) =>
        DateTimeOffset.TryParse((string?)element.Attribute(name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at) ? at.UtcDateTime : null;

    private static double Seconds(XElement element, string name) =>
        double.TryParse((string?)element.Attribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && double.IsFinite(seconds) ? seconds : 0;
}
