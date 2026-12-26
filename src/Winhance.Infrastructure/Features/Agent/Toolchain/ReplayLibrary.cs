using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// Reads recorded input traces (<c>*.replay.json</c> anywhere in the project) and says which still prove something
/// (WF-44). A trace names the engine, build, seed, step, inputs with their times, the controllers it drives and the
/// state it ended in; <c>played</c> tells how it ended when it was last played again.
/// </summary>
internal static class ReplayLibrary
{
    public const string Extension = ".replay.json";

    private const int MaxTraces = 200;

    /// <summary>Whether a project has any trace.</summary>
    public static bool Any(ProjectListing listing) => listing.Files.Any(IsTrace);

    /// <summary>The checks of all traces the project has.</summary>
    public static IEnumerable<string> Checks(ProjectListing listing) => listing.Files.Where(IsTrace).Select(CheckOf);

    public static IReadOnlyList<ReplayResult> Read(ProjectGraph graph, ReceiptBook book, EditorPin? engine) =>
        graph.Listing.Files.Where(IsTrace)
            .OrderBy(f => f.Relative, StringComparer.OrdinalIgnoreCase).Take(MaxTraces)
            .Select(f => One(f, graph, book, engine)).ToList();

    private static string CheckOf(ProjectFile file) => "replay:" + AgentFiles.Hash(file.Relative.ToLowerInvariant());

    private static bool IsTrace(ProjectFile file) => !file.Generated && file.Name.EndsWith(Extension, StringComparison.OrdinalIgnoreCase);

    private static ReplayResult One(ProjectFile file, ProjectGraph graph, ReceiptBook book, EditorPin? engine)
    {
        var name = file.Name[..^Extension.Length];
        var path = Path.Combine(graph.Listing.Root, file.Relative.Replace('/', '\\'));
        using var json = ToolPins.Json(path);
        if (json == null || json.RootElement.ValueKind != JsonValueKind.Object)
        {
            return new ReplayResult(name, file.Relative, ReplayState.Unusable, "The file is damaged or not finished.");
        }

        var trace = json.RootElement;
        var inputs = trace.TryGetProperty("inputs", out var list) && list.ValueKind == JsonValueKind.Array ? list : default;
        var times = inputs.ValueKind == JsonValueKind.Array ? inputs.EnumerateArray().Select(i => Number(i, "t")).ToList() : new List<double?>();
        var played = ToolPins.Object(trace, "played");
        var replay = new ReplayResult(ToolPins.Said(trace, "name") ?? name, file.Relative, ReplayState.Unusable, string.Empty)
        {
            Engine = ToolPins.Said(trace, "engine") ?? string.Empty,
            Build = ToolPins.Said(trace, "build") ?? string.Empty,
            Seed = trace.TryGetProperty("seed", out var seed) && seed.ValueKind == JsonValueKind.Number && seed.TryGetInt64(out var whole) ? whole : null,
            StepMs = Number(trace, "stepMs") ?? 0,
            DurationMs = Number(trace, "durationMs") ?? times.LastOrDefault() ?? 0,
            Inputs = times.Count,
            Gates = Strings(trace, "gates").Where(g => GateChecks.Ids.Contains(g)).ToList(),
            Samples = Strings(trace, "samples").Where(s => Sample(graph, file, s) != null).Select(s => Sample(graph, file, s)!).ToList(),
        };

        var missing = new[]
        {
            replay.Engine.Length == 0 ? "engine" : null, replay.Build.Length == 0 ? "build" : null, replay.Seed == null ? "seed" : null, replay.StepMs <= 0 ? "stepMs" : null,
            times.Count == 0 || times.Contains(null) ? "inputs with times" : null, ToolPins.String(trace, "endState") is not { Length: > 0 } ? "endState" : null,
        }.OfType<string>().ToList();
        if (missing.Count > 0)
        {
            return replay with { Reason = $"It cannot be repeated exactly: it has no {string.Join(", ", missing)}." };
        }

        if (times.Zip(times.Skip(1)).Any(p => p.Second < p.First))
        {
            return replay with { Reason = "It cannot be repeated exactly: its inputs are not in the order of their times." };
        }

        var controllers = Strings(trace, "controllers").ToList();
        var gone = controllers.Where(c => graph.Homes(c).Count == 0).ToList();
        if (controllers.Count == 0 || gone.Count > 0)
        {
            return replay with { State = controllers.Count == 0 ? ReplayState.Unusable : ReplayState.Stale, Reason = controllers.Count == 0 ? "It does not say which controllers it drives." : $"{HermesBridge.Few(gone)} is not in the project any more.", Changed = gone };
        }

        if (played is not { } again || ToolPins.String(again, "endState") is not { Length: > 0 } endState)
        {
            return replay with { State = ReplayState.Unplayed, Reason = "It was recorded, but not played again yet." };
        }

        var same = endState == ToolPins.String(trace, "endState");
        var (started, ended) = EngineTestResults.Span(file, null, DateTimeOffset.TryParse(ToolPins.String(again, "atUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null, replay.DurationMs / 1000);
        var files = graph.DependsOn(controllers.SelectMany(graph.Homes));
        var standing = book.Stand(new CheckRun(
            CheckOf(file),
            same ? EvidenceOutcome.Passed : EvidenceOutcome.Failed,
            ProjectFiles.Fingerprint(path) ?? "gone",
            started,
            ended,
            files,
            new[] { new EvidenceInput("tool:engine", Engine(engine, replay.Engine)), new EvidenceInput("graph", graph.Names(files, Array.Empty<string>())) },
            $"Build {OutsideText.Name(replay.Build[..Math.Min(replay.Build.Length, 40)])}, {replay.Inputs} inputs: played again, it ended {(same ? "the same" : "differently")}.")
        {
            Numbers = new Dictionary<string, double> { ["seed"] = replay.Seed!.Value, ["stepMs"] = replay.StepMs, ["durationMs"] = replay.DurationMs, ["inputs"] = replay.Inputs },
            LocalRefs = replay.Samples.Prepend(file.Relative).ToList(),
        });

        // Recorded with another engine version than the project has now: it was made for that one.
        var otherEngine = engine != null && !Mentions(replay.Engine, engine);
        var changed = standing.Changed.Select(GateChecks.Plain).Concat(otherEngine && !standing.Changed.Contains("tool:engine") ? new[] { "the engine version" } : Array.Empty<string>()).ToList();
        return replay with
        {
            State = changed.Count > 0 ? ReplayState.Stale : same ? ReplayState.Valid : ReplayState.Failed,
            Reason = changed.Count > 0 ? $"{(changed.Count == 1 ? changed[0] : $"{changed.Count} things it depends on")} changed since. Play it again." : same ? "Played again, it ended the same." : "Played again, it ended differently.",
            Changed = changed,
            ReceiptId = standing.ReceiptId,
        };
    }

    private static string Engine(EditorPin? pin, string recorded) => pin == null ? recorded : ToolInputs.Engine(pin);

    private static bool Mentions(string recorded, EditorPin pin) =>
        pin.Version.Length == 0 || pin.Version.StartsWith('{') || (recorded.Contains(pin.Engine, StringComparison.OrdinalIgnoreCase)
            && (pin.Engine == "Unity" ? recorded.EndsWith(pin.Version, StringComparison.OrdinalIgnoreCase) : VersionRule.Fits(string.Join('.', VersionRule.Numbers(pin.Version)), recorded) == true));

    /// <summary>A sample beside the trace or named from the project's top, if it is in the project and still there.</summary>
    private static string? Sample(ProjectGraph graph, ProjectFile trace, string name)
    {
        var folder = trace.Relative.Contains('/') ? trace.Relative[..(trace.Relative.LastIndexOf('/') + 1)] : string.Empty;
        var plain = name.Replace('\\', '/');
        return graph.File(folder + plain)?.Relative ?? graph.File(plain)?.Relative;
    }

    internal static double? Number(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;

    internal static IEnumerable<string> Strings(JsonElement json, string name) =>
        json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
            : Array.Empty<string>();
}
