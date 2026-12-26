using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>The checks of one project, put together (see <see cref="IProjectChecks"/>).</summary>
public sealed class ProjectChecks : IProjectChecks
{
    private readonly IVolumeIdentityService _volumes;
    private readonly IEvidenceStore _evidence;
    private readonly IFeedbackInbox _feedback;
    private readonly IProjectSetups _setups;
    private readonly IAppRunSource _runs;
    private readonly Func<ToolMachine> _pc;
    private readonly Func<string, long?> _freeSpace;
    private readonly bool _remember;

    /// <param name="remember">Whether results are written down as receipts (the app); the MCP server only reads them.</param>
    public ProjectChecks(IVolumeIdentityService volumes, IEvidenceStore evidence, IFeedbackInbox feedback, IProjectSetups setups, IAppRunSource runs, bool remember, Func<ToolMachine>? pc = null, Func<string, long?>? freeSpace = null)
    {
        _volumes = volumes;
        _evidence = evidence;
        _feedback = feedback;
        _setups = setups;
        _runs = runs;
        _remember = remember;
        _pc = pc ?? ToolMachine.ThisPc;
        _freeSpace = freeSpace ?? ExportChecks.FreeSpace;
    }

    public ToolchainReport Tools(string projectId, CancellationToken cancellationToken = default) => On(projectId, (root, book) =>
    {
        var pc = _pc();
        var (tools, notes) = ToolchainDoctor.Check(pc, root);
        var editors = EngineEditors.Installed(pc);
        var pin = EngineEditors.Pin(root);
        var exports = pin == null ? Array.Empty<ExportPreflight>() : new ExportChecks(pc, _volumes, _freeSpace).Check(
            root, _setups.Of(projectId), pin, editors, (engine, target) => book.Last(ExportId(engine, target))?.Inputs.FirstOrDefault(i => i.Name == "volume")?.Fingerprint, cancellationToken);
        var now = tools.Select(t => new EvidenceInput("tool:" + t.Tool, t.Version ?? (t.Path == null ? "none" : "unknown"))).Concat(editors.Select(e => new EvidenceInput($"editor:{e.Engine} {e.Version}", "installed"))).DistinctBy(i => i.Name).ToList();
        var drift = Drift(book.Last("toolchain"), now);
        var bad = tools.Count(t => t.State is ToolState.Conflict or ToolState.Missing);
        Note(book, "toolchain", bad > 0 ? EvidenceOutcome.Failed : tools.Any(t => t.State == ToolState.Unknown) ? EvidenceOutcome.Partial : EvidenceOutcome.Passed, now,
            bad > 0 ? $"{bad} of {tools.Count} tools are not what the project asks for." : $"{tools.Count} tools looked at.");
        foreach (var export in exports.Where(e => e.Target.Length > 0))
        {
            Note(book, ExportId(export.Engine, export.Target), export.State switch { PreflightState.Ok => EvidenceOutcome.Passed, PreflightState.Stop => EvidenceOutcome.Failed, _ => EvidenceOutcome.Partial },
                export.Checks.Select(c => new EvidenceInput("export:" + c.Id, c.State.ToString())).Concat(export.VolumeId == null ? Array.Empty<EvidenceInput>() : new[] { new EvidenceInput("volume", export.VolumeId) }).ToList(),
                $"Export of {export.Engine} for {export.Target}: {export.State switch { PreflightState.Ok => "ready", PreflightState.Stop => "would fail", _ => "not certain" }}.");
        }

        return new ToolchainReport(tools, editors, exports, drift) { Notes = notes };
    });

    public GateSummary Gates(string projectId, CancellationToken cancellationToken = default) => On(projectId, (root, book) =>
    {
        var setup = _setups.Of(projectId);
        var feedback = _feedback.Of(projectId);
        var graph = ProjectGraph.Read(ProjectFiles.List(root, generated: true, cancellationToken), cancellationToken);
        var pin = EngineEditors.Pin(root);
        var (tests, problems) = EngineTestResults.Read(graph.Listing);
        var isGame = pin != null || tests.Any(t => t.Categories.Any(c => c.StartsWith("gate:", StringComparison.OrdinalIgnoreCase)));
        var gates = isGame ? GateChecks.Read(tests, graph, book, pin == null ? "none" : $"{pin.Engine} {pin.Version}", feedback) : Array.Empty<GateResult>();
        cancellationToken.ThrowIfCancellationRequested();
        var replays = ReplayLibrary.Read(graph, book, pin);
        var captures = PerformanceLibrary.Read(graph.Listing);
        var (before, after) = PerformanceLibrary.Pair(captures, setup.PerformanceBaseline);
        var notes = problems.ToList();
        if (graph.Problem != null)
        {
            notes.Add($"{graph.Problem} A change there may not be noticed.");
        }

        return new GateSummary(gates, isGame ? GateChecks.Decide(gates, GateChecks.Review(GateChecks.Polish, string.Empty, feedback)) : new GateDecision("not_a_game", Array.Empty<string>(), Array.Empty<string>()))
        {
            Replays = replays,
            Captures = captures,
            Performance = Written(book, before, after, replays),
            App = AppSmoke.Read(setup, _pc(), _volumes, _runs, book),
            Assets = AssetCatalog.Read(graph, setup.Assets, cancellationToken),
            Feedback = feedback,
            Notes = notes,
        };
    });

    public PerformanceComparison Compare(string projectId, string before, string after, CancellationToken cancellationToken = default) => On(projectId, (root, book) =>
    {
        var graph = ProjectGraph.Read(ProjectFiles.List(root, generated: false, cancellationToken), cancellationToken);
        var captures = PerformanceLibrary.Read(graph.Listing);
        return Written(book, captures.FirstOrDefault(c => c.File == before), captures.FirstOrDefault(c => c.File == after), ReplayLibrary.Read(graph, book, EngineEditors.Pin(root)));
    });

    private static string ExportId(string engine, string target) => "export:" + AgentFiles.Hash(engine + "|" + target);

    private static PerformanceComparison Written(ReceiptBook book, PerformanceCapture? before, PerformanceCapture? after, IReadOnlyList<ReplayResult> replays)
    {
        var comparison = PerformanceLibrary.Compare(before, after, replays);
        if (before == null || after == null || comparison.Verdict == "none")
        {
            return comparison;
        }

        var now = DateTime.UtcNow;
        var standing = book.Stand(new CheckRun(
            "perf:" + AgentFiles.Hash((after.Route ?? after.File).ToLowerInvariant()),
            comparison.Verdict switch { "pass" => EvidenceOutcome.Passed, "regression" => EvidenceOutcome.Failed, _ => EvidenceOutcome.Partial },
            AgentFiles.Hash(string.Join('|', comparison.Verdict, before.File, after.File, string.Join(',', comparison.Metrics.Select(m => $"{m.Name}{m.Before:R}{m.After:R}")))),
            now,
            now,
            new[] { before.File, after.File }.Concat(replays.Where(r => r.Name == after.Replay || r.Name == before.Replay).Select(r => r.File)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            new[] { new EvidenceInput("gpu", after.Gpu ?? "unknown") },
            $"Performance: {comparison.Verdict}.")
        {
            Numbers = comparison.Metrics.ToDictionary(m => m.Name, m => m.After),
            LocalRefs = new[] { before.File, after.File },
        });
        return comparison with { ReceiptId = standing.ReceiptId };
    }

    private static List<ToolDrift> Drift(EvidenceReceipt? last, IReadOnlyList<EvidenceInput> now)
    {
        var before = last?.Inputs.Where(i => i.Name.StartsWith("tool:", StringComparison.Ordinal) || i.Name.StartsWith("editor:", StringComparison.Ordinal)).ToDictionary(i => i.Name, i => i.Fingerprint, StringComparer.Ordinal);
        return before == null ? new List<ToolDrift>()
            : before.Keys.Union(now.Select(i => i.Name))
                .Select(name => new ToolDrift(name[(name.IndexOf(':') + 1)..], before.GetValueOrDefault(name, "not there"), now.FirstOrDefault(i => i.Name == name)?.Fingerprint ?? "not there"))
                .Where(d => d.Was != d.Now).ToList();
    }

    /// <summary>Writes a check that was made just now, if it says something else than the last time.</summary>
    private static void Note(ReceiptBook book, string check, EvidenceOutcome outcome, IReadOnlyList<EvidenceInput> inputs, string summary)
    {
        var last = book.Last(check);
        if (last?.Outcome != outcome || !last.Inputs.Where(i => i.Name != "result").SequenceEqual(inputs))
        {
            var now = DateTime.UtcNow;
            book.Stand(new CheckRun(check, outcome, AgentFiles.Hash(now.Ticks + check), now, now, Array.Empty<string>(), inputs, summary));
        }
    }

    /// <summary>Runs a check on the project where it is now, and throws its result away when the drive went or moved
    /// meanwhile: it would be about files nobody can vouch for.</summary>
    private T On<T>(string projectId, Func<string, ReceiptBook, T> check)
    {
        var before = _volumes.Locate(projectId);
        if (before is not { State: ProjectState.Ready, Path: { } root })
        {
            throw new InvalidOperationException(before?.Problem ?? "No pinned project has that id.");
        }

        var book = new ReceiptBook(_evidence, projectId, root, _remember);
        var result = check(root, book);
        var after = _volumes.Locate(projectId);
        if (after?.State != ProjectState.Ready || after.Path != root || after.Volume?.Generation != before.Volume?.Generation)
        {
            throw new DirectoryNotFoundException("The project's drive was removed or moved while it was being looked at.");
        }

        book.Commit();
        return result;
    }
}
