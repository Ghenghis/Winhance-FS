using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// The gates a game must pass in plain boxes before anyone works on how it looks (WF-43), from the engine's own test
/// results, and what they and the user's review allow (WF-49).
/// </summary>
public static partial class GateChecks
{
    /// <summary>The work that waits for every gate.</summary>
    public const string Polish = "visual_polish";

    /// <summary>The gates, in the order they are usually built.</summary>
    public static readonly IReadOnlyList<string> Ids = new[] { "input", "controls", "camera", "geometry", "collision", "physics", "loop" };

    /// <summary>What makes a test's name speak for a gate: a word anywhere in it, two words in a row, or (with "=") a word that
    /// is all there is between two dots or slashes, apart from "test". A wrong match would pass a gate nothing tests, so
    /// "AudioController", "InputField" and "TextMeshPro" must not count. A category "gate:collision" (or just "collision")
    /// on the test is always taken.</summary>
    private static readonly Dictionary<string, string[]> Words = new(StringComparer.Ordinal)
    {
        ["input"] = new[] { "=input", "=inputs", "player input", "input action", "input actions", "input system", "input manager", "input map", "input binding", "input bindings" },
        ["controls"] = new[] { "=controls", "movement", "locomotion", "player control", "player controls", "player controller", "character control", "character controls", "character controller", "vehicle controller" },
        ["camera"] = new[] { "camera", "cameras" },
        ["geometry"] = new[] { "geometry", "navmesh", "nav mesh", "blockout", "graybox", "greybox" },
        ["collision"] = new[] { "collision", "collisions", "collider", "colliders", "collide", "collides", "hitbox", "hitboxes" },
        ["physics"] = new[] { "physics", "rigidbody", "gravity" },
        ["loop"] = new[] { "gameloop", "coreloop", "game loop", "core loop" },
    };

    /// <summary>Project settings a gate depends on besides code and scenes.</summary>
    private static readonly Dictionary<string, string[]> Settings = new(StringComparer.Ordinal)
    {
        ["input"] = new[] { "ProjectSettings/InputManager.asset", "project.godot", "Config/DefaultInput.ini" },
        ["controls"] = new[] { "ProjectSettings/InputManager.asset", "project.godot", "Config/DefaultInput.ini" },
        ["collision"] = new[] { "ProjectSettings/DynamicsManager.asset", "ProjectSettings/Physics2DSettings.asset", "ProjectSettings/TagManager.asset", "project.godot", "Config/DefaultEngine.ini" },
        ["physics"] = new[] { "ProjectSettings/DynamicsManager.asset", "ProjectSettings/Physics2DSettings.asset", "ProjectSettings/TimeManager.asset", "project.godot", "Config/DefaultEngine.ini" },
    };

    /// <summary>What the gates and the review allow. A failed or missing gate holds the art whatever was said about it,
    /// and saying nothing never counts as yes: also not to a question about how it looks that still waits.</summary>
    /// <param name="feedback">The user's feedback on the project.</param>
    public static GateDecision Decide(IReadOnlyList<GateResult> gates, IReadOnlyList<FeedbackItem> feedback)
    {
        var polish = Review(Polish, string.Empty, feedback);
        var asked = feedback.Any(i => i.State == FeedbackState.Pending && i.Affects.Contains(Polish));
        var reopened = gates.Where(g => g.Review == FeedbackState.Changes).Select(g => g.Id)
            .Concat(polish == FeedbackState.Changes ? new[] { Polish } : Array.Empty<string>()).ToList();
        var passed = gates.All(g => g.State == GateState.Passed);
        var blocked = passed && reopened.All(r => r == Polish) ? Array.Empty<string>() : new[] { Polish };
        return new GateDecision(
            reopened.Count > 0 ? "reopen_affected"
            : !passed ? "hold_art"
            : gates.All(g => g.Review == FeedbackState.Accepted) && !asked ? "continue"
            : "provisional_continue",
            blocked,
            reopened);
    }

    /// <summary>The gates a test speaks for.</summary>
    internal static IReadOnlyList<string> Of(EngineTest test)
    {
        var told = Told(test);
        if (told.Count > 0)
        {
            return told;
        }

        var parts = test.Name.Split('.', '/', ':', '\\').Select(part => WordPattern().Matches(part).Select(m => m.Value.ToLowerInvariant()).Where(w => w.Length > 1 && w is not ("test" or "tests")).ToList()).Where(p => p.Count > 0).ToList();
        var said = parts.SelectMany(p => p.Concat(p.Zip(p.Skip(1), Pair)))
            .Concat(parts.Where(p => p.Count == 1).Select(p => "=" + p[0]))
            .Concat(parts.Zip(parts.Skip(1)).Where(n => n.First.Count == 1 && n.Second.Count == 1).Select(n => Pair(n.First[0], n.Second[0])))
            .ToHashSet(StringComparer.Ordinal);
        return Ids.Where(id => Words[id].Any(said.Contains)).ToList();
    }

    private static string Pair(string first, string second) => first + " " + second;

    /// <summary>The gates a test's categories name.</summary>
    private static List<string> Told(EngineTest test) =>
        test.Categories.Select(c => c.StartsWith("gate:", StringComparison.OrdinalIgnoreCase) ? c[5..] : c).Select(c => c.ToLowerInvariant()).Where(Ids.Contains).Distinct().ToList();

    /// <summary>Reads each gate from the newest results of its tests.</summary>
    /// <param name="reviews">The user's feedback on the project.</param>
    internal static IReadOnlyList<GateResult> Read(EngineTestRuns runs, ProjectGraph graph, ReceiptBook book, string engine, IReadOnlyList<FeedbackItem> reviews)
    {
        var byGate = runs.Tests.SelectMany(t => Of(t).Select(id => (Id: id, Test: t))).ToLookup(p => p.Id, p => p.Test, StringComparer.Ordinal);
        return Ids.Select(id =>
        {
            var gate = One(id, byGate[id].ToList(), runs.Files, graph, book, engine);
            return gate with { Review = Review(id, gate.Evidence, reviews) };
        }).ToList();
    }

    /// <summary>What the user says about a part as it is now. A wish for changes stays until that item itself is accepted or
    /// there is new evidence, and an item that still waits is an open question, whatever was said about others.</summary>
    public static FeedbackState Review(string part, string evidence, IReadOnlyList<FeedbackItem> items)
    {
        var about = items.Where(i => i.Affects.Contains(part)).ToList();
        var decided = about.Where(i => i.State != FeedbackState.Pending && i.Reviewed.GetValueOrDefault(part, string.Empty) == evidence).ToList();
        return decided.Exists(i => i.State == FeedbackState.Changes) ? FeedbackState.Changes
            : decided.Count == 0 || about.Exists(i => i.State == FeedbackState.Pending) ? FeedbackState.Pending
            : FeedbackState.Accepted;
    }

    /// <param name="results">The files the runs wrote themselves.</param>
    private static GateResult One(string id, IReadOnlyList<EngineTest> tests, IReadOnlyList<string> results, ProjectGraph graph, ReceiptBook book, string engine)
    {
        if (tests.Count == 0)
        {
            return new GateResult(id, GateState.Missing, 0, 0, $"No test result speaks for it. A test counts by a plain name or, without a doubt, by the category gate:{id}.") { Evidence = "none" };
        }

        var ran = tests.Where(t => t.Outcome != "skipped").ToList();
        var bad = ran.Where(t => t.Outcome != "passed").ToList();
        var outcome = string.Join('\n', tests.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => t.Name + "=" + t.Outcome));
        if (ran.Count == 0)
        {
            return new GateResult(id, GateState.Missing, tests.Count, 0, tests.Count == 1 ? "Its only test was skipped." : $"All {tests.Count} of its tests were skipped.") { Evidence = AgentFiles.Hash(outcome) };
        }

        var homes = tests.Select(t => graph.Homes(t.Home)).ToList();
        var any = homes.Exists(h => h.Count == 0);
        var files = any
            ? graph.Behaviour.Select(f => f.Relative).Except(results, StringComparer.OrdinalIgnoreCase).ToList() // a test whose code is not found may depend on anything
            : graph.DependsOn(homes.SelectMany(h => h));
        files = files.Concat((Settings.GetValueOrDefault(id) ?? Array.Empty<string>()).Append("Packages/packages-lock.json").Where(f => graph.File(f) != null)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        var standing = book.Stand(new CheckRun(
            "gate:" + id,
            bad.Count > 0 ? EvidenceOutcome.Failed : EvidenceOutcome.Passed,
            AgentFiles.Hash(outcome + tests.Max(t => t.EndedUtc).Ticks),
            tests.Min(t => t.StartedUtc),
            tests.Max(t => t.EndedUtc),
            files,
            new[] { new EvidenceInput("tool:engine", engine), any ? new EvidenceInput("graph:all", graph.Names(null, results)) : new EvidenceInput("graph", graph.Names(files, results)) },
            $"{ran.Count - bad.Count} of {ran.Count} tests passed.")
        {
            Numbers = new Dictionary<string, double> { ["passed"] = ran.Count - bad.Count, ["failed"] = bad.Count, ["skipped"] = tests.Count - ran.Count },
            LocalRefs = tests.Select(t => t.File).Distinct().ToList(),
        });

        // The evidence is what was tested and how it ended, so running the same again changes no review.
        var evidence = AgentFiles.Hash(outcome + string.Join('\n', standing.Inputs.Where(i => i.Name != "result").Select(i => i.Name + "=" + i.Fingerprint)));
        var (state, reason) = bad.Count > 0 ? (GateState.Failed, bad.Count == 1 ? $"{Short(bad[0].Name)} {(bad[0].Outcome == "failed" ? "failed" : "did not finish")}." : $"{bad.Count} of {ran.Count} tests did not pass, first {Short(bad[0].Name)}.")
            : !standing.Holds ? (GateState.Stale, standing.Changed.Count == 1 ? $"It passed, but {Plain(standing.Changed[0])} changed since. Run its tests again." : $"It passed, but {standing.Changed.Count} things it depends on changed since. Run its tests again.")
            : (GateState.Passed, (ran.Count == 1 ? "Its test passed" : $"All {ran.Count} tests passed") + (tests.Any(t => Told(t).Contains(id)) ? "." : $", taken by {(ran.Count == 1 ? "its name" : "their names")}: {string.Join(", ", ran.Take(3).Select(t => Short(t.Name)))}{(ran.Count > 3 ? $" and {ran.Count - 3} more" : string.Empty)}."));
        return new GateResult(id, state, ran.Count, bad.Count, reason) { Changed = state == GateState.Stale ? standing.Changed.Select(Plain).ToList() : Array.Empty<string>(), ReceiptId = standing.ReceiptId, Evidence = evidence };
    }

    internal static string Plain(string input) => input == "tool:engine" ? "the engine version" : input.StartsWith("file:", StringComparison.Ordinal) ? input[5..] : input;

    private static string Short(string name) => OutsideText.Name(name.Length <= 100 ? name : "..." + name[^97..]);

    [GeneratedRegex(@"[A-Z]+(?![a-z])|[A-Z]?[a-z]+")]
    private static partial Regex WordPattern();
}
