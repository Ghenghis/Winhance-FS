using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly IVolumeLeases? _leases;
    private readonly ReadPace? _pace;

    /// <param name="remember">Whether results are written down as receipts (the app); the MCP server only reads them.</param>
    public ProjectChecks(IVolumeIdentityService volumes, IEvidenceStore evidence, IFeedbackInbox feedback, IProjectSetups setups, IAppRunSource runs, bool remember, Func<ToolMachine>? pc = null, Func<string, long?>? freeSpace = null, IVolumeLeases? leases = null, ReadPace? pace = null)
    {
        _volumes = volumes;
        _evidence = evidence;
        _feedback = feedback;
        _setups = setups;
        _runs = runs;
        _remember = remember;
        _leases = leases;
        _pace = pace;
        _pc = pc ?? ToolMachine.ThisPc;
        _freeSpace = freeSpace ?? ExportChecks.FreeSpace;
    }

    public ToolchainReport Tools(string projectId, CancellationToken cancellationToken = default) => On(projectId, cancellationToken, (root, book, token) =>
    {
        var pc = _pc();
        var (tools, notes) = ToolchainDoctor.Check(pc, root);
        var editors = EngineEditors.Installed(pc);
        var pin = EngineEditors.Pin(root);
        var exports = pin == null ? Array.Empty<ExportPreflight>() : new ExportChecks(pc, _volumes, _freeSpace).Check(
            root, _setups.Of(projectId), pin, editors, token);
        var now = ToolInputs.Of(tools, editors);
        var drift = Drift(book.Last("toolchain"), now);
        var bad = tools.Count(t => t.State is ToolState.Conflict or ToolState.Missing);
        Note(book, "toolchain", bad > 0 ? EvidenceOutcome.Failed : tools.Any(t => t.State == ToolState.Unknown) ? EvidenceOutcome.Partial : EvidenceOutcome.Passed, now.Append(ToolInputs.Fits(tools)).ToList(),
            bad > 0 ? $"{bad} of {tools.Count} tools are not what the project asks for." : $"{tools.Count} tools looked at.");
        foreach (var export in exports.Where(e => e.Target.Length > 0))
        {
            Note(book, ExportId(export.Engine, export.Target), export.State switch { PreflightState.Ok => EvidenceOutcome.Passed, PreflightState.Stop => EvidenceOutcome.Failed, _ => EvidenceOutcome.Partial },
                ToolInputs.Of(export),
                $"Export of {export.Engine} for {export.Target}: {export.State switch { PreflightState.Ok => "ready", PreflightState.Stop => "would fail", _ => "not certain" }}.");
        }

        Close(book, "export:", exports.Select(e => ExportId(e.Engine, e.Target)), "The project does not set this export up any more.");
        return new ToolchainReport(tools, editors, exports, drift) { Notes = notes };
    });

    public GateSummary Gates(string projectId, CancellationToken cancellationToken = default) => On(projectId, cancellationToken, (root, book, token) =>
    {
        var setup = _setups.Of(projectId);
        var feedback = _feedback.Of(projectId);
        var listing = ProjectFiles.List(root, generated: true, token);
        var pin = EngineEditors.Pin(root);
        var runs = EngineTestResults.Read(listing);
        var isGame = pin != null || runs.Tests.Any(t => t.Categories.Any(c => c.StartsWith("gate:", StringComparison.OrdinalIgnoreCase)));
        var graph = ProjectGraph.Read(listing, code: isGame || ReplayLibrary.Any(listing), token);
        var gates = isGame ? GateChecks.Read(runs, graph, book, ToolInputs.Engine(pin), feedback) : Array.Empty<GateResult>();
        token.ThrowIfCancellationRequested();
        var replays = ReplayLibrary.Read(graph, book, pin);
        if (listing.Problem == null)
        {
            Close(book, "replay:", ReplayLibrary.Checks(listing), "The recording is not in the project any more.");
        }

        var captures = PerformanceLibrary.Read(listing);
        var (before, after) = PerformanceLibrary.Pair(captures, setup.PerformanceBaseline);
        var notes = runs.Problems.Concat(new[] { graph.Problem, listing.Links }.OfType<string>().Select(p => $"{p} A change there may not be noticed.")).ToList();
        return new GateSummary(gates, isGame ? GateChecks.Decide(gates, GateChecks.Review(GateChecks.Polish, string.Empty, feedback)) : new GateDecision("not_a_game", Array.Empty<string>(), Array.Empty<string>()))
        {
            Replays = replays,
            Captures = captures,
            Performance = Written(book, before, after, replays),
            App = AppSmoke.Read(setup, root, _pc(), _volumes, _runs, book),
            Assets = AssetCatalog.Read(graph, setup.Assets, token),
            Feedback = feedback,
            Notes = notes,
        };
    });

    public PerformanceComparison Compare(string projectId, string before, string after, CancellationToken cancellationToken = default) => On(projectId, cancellationToken, (root, book, token) =>
    {
        var listing = ProjectFiles.List(root, generated: false, token);
        var graph = ProjectGraph.Read(listing, code: ReplayLibrary.Any(listing), token);
        var captures = PerformanceLibrary.Read(listing);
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
            Array.Empty<EvidenceInput>(), // the graphics card is written in the captures, which are inputs already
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
        if (last?.Outcome != outcome || !last.Inputs.Where(i => i.Name != "result").SequenceEqual(inputs.Append(ReceiptBook.Policy)))
        {
            var now = DateTime.UtcNow;
            book.Stand(new CheckRun(check, outcome, AgentFiles.Hash(now.Ticks + check), now, now, Array.Empty<string>(), inputs, summary));
        }
    }

    /// <summary>Ends the failures of what the project no longer has: nothing could clear them, and a release would wait for
    /// them for ever.</summary>
    private static void Close(ReceiptBook book, string kind, IEnumerable<string> there, string why)
    {
        foreach (var check in book.Failed(kind).Except(there).ToList())
        {
            Note(book, check, EvidenceOutcome.Partial, Array.Empty<EvidenceInput>(), why);
        }
    }

    /// <summary>Runs a check on the project where it is now, and throws its result away when the drive went or moved
    /// meanwhile: it would be about files nobody can vouch for.</summary>
    private T On<T>(string projectId, CancellationToken cancellationToken, Func<string, ReceiptBook, CancellationToken, T> check)
    {
        var before = _volumes.Locate(projectId);
        if (before is not { State: ProjectState.Ready, Path: { } root })
        {
            throw new InvalidOperationException(before?.Problem ?? "No pinned project has that id.");
        }

        var book = new ReceiptBook(_evidence, projectId, root, _remember);
        var result = DriveWork.ReadAsync(_leases, new[] { before.Volume?.Id }, "Project checks", token => Task.FromResult(check(root, book, token)), cancellationToken, _pace).GetAwaiter().GetResult(); // it runs on this thread
        var after = _volumes.Locate(projectId);
        if (after?.State != ProjectState.Ready || after.Path != root || after.Volume?.Generation != before.Volume?.Generation)
        {
            throw new DirectoryNotFoundException("The project's drive was removed or moved while it was being looked at.");
        }

        book.Commit();
        return result;
    }
}
