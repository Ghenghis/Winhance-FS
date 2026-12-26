using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// What the receipts of this area were made with, as it is now (see <see cref="IEvidenceInputSource"/>). No tool is started.
/// <list type="bullet">
/// <item><c>tool:engine</c> is the editor the project asks for, <c>tool:node</c> and the like the version a terminal gets,
/// <c>editor:Godot 4.3</c> whether that editor is installed, and <c>tools</c> which of them are not what the project asks
/// for;</item>
/// <item><c>app:Game.exe</c>: the contents of the chosen build; <c>crashes</c>: whether that build crashed;</item>
/// <item><c>export:Godot:Web:template</c>: how one part of an export stands;</item>
/// <item><c>graph</c>: which files those of the check use (<c>graph:all</c>: every file it may use), so that a new one counts.</item>
/// </list>
/// </summary>
public sealed class ToolInputs(IProjectSetups setups, IVolumeIdentityService volumes, Func<ToolMachine>? pc = null, IAppRunSource? runs = null) : IEvidenceInputSource
{
    private readonly Func<ToolMachine> _pc = pc ?? ToolMachine.ThisPc;

    // Never held while something is read: a check in the background can wait there for a build to end.
    private readonly object _gate = new();

    // A check names many tools; they are looked for once each time its inputs are asked for.
    private (IReadOnlyList<EvidenceInput> For, IReadOnlyDictionary<string, string> Inputs)? _tools;
    private (IReadOnlyList<EvidenceInput> For, IReadOnlyDictionary<string, string> Inputs)? _exports;

    // Reading it takes long and holding it takes room, so it is only kept while nothing else needs that.
    private (string Seen, WeakReference<ProjectGraph> Graph, IReadOnlyList<string> Results)? _graph;

    /// <inheritdoc/>
    public bool Reads(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name is "tools" or "graph" or "graph:all" or AppSmoke.CrashInput
            || new[] { "tool:", "editor:", "app:", "export:" }.Any(p => name.StartsWith(p, StringComparison.Ordinal));
    }

    /// <inheritdoc/>
    public string? Read(ProjectLocation at, string name) => Read(at, name, new List<EvidenceInput>());

    /// <inheritdoc/>
    public string? Read(ProjectLocation at, string name, IReadOnlyList<EvidenceInput> all)
    {
        ArgumentNullException.ThrowIfNull(at);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(all);
        if (at.Path is not { } root)
        {
            return null;
        }

        try
        {
            return name == "tool:engine" ? Engine(EngineEditors.Pin(root))
                : name is "graph" or "graph:all" ? Files(root, name, all)
                : name == AppSmoke.CrashInput ? runs == null ? null : AppSmoke.Crashes(setups.Of(at.Project.Id), root, _pc(), volumes, runs)
                : name.StartsWith("app:", StringComparison.Ordinal) ? App(at.Project.Id, name[4..])
                : name.StartsWith("export:", StringComparison.Ordinal) ? Once(ref _exports, all, () => Exports(at.Project.Id, root)).GetValueOrDefault(name, "not there")
                : name.StartsWith("tool:", StringComparison.Ordinal) && !ToolLocator.Kinds.Any(k => k.Id == name[5..]) ? null // not a tool that is looked for here
                : Once(ref _tools, all, () => Tools(root)).GetValueOrDefault(name, "not there");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The engine a result is tied to, in one spelling.</summary>
    internal static string Engine(EditorPin? pin) => pin == null ? "none" : $"{pin.Engine} {pin.Version}";

    /// <summary>The tools and editors as the inputs of a receipt.</summary>
    internal static IReadOnlyList<EvidenceInput> Of(IEnumerable<ToolFinding> tools, IEnumerable<EngineEditor> editors) =>
        tools.Select(t => new EvidenceInput("tool:" + t.Tool, t.Version ?? (t.Path == null ? "none" : "unknown")))
            .Concat(editors.Select(e => new EvidenceInput($"editor:{e.Engine} {e.Version}", "installed"))).DistinctBy(i => i.Name).ToList();

    /// <summary>Whether the tools are what the project asks for. It can ask for others while the tools stay as they are.</summary>
    internal static EvidenceInput Fits(IEnumerable<ToolFinding> tools) =>
        new("tools", string.Join(", ", tools.Where(t => t.State != ToolState.Ok).Select(t => $"{t.Tool} {t.State}")) is { Length: > 0 } wrong ? wrong : "right");

    /// <summary>An export as the inputs of its receipt.</summary>
    internal static IReadOnlyList<EvidenceInput> Of(ExportPreflight export) =>
        export.Checks.Select(c => (c.Id, State: c.State.ToString())).Append(("drive", export.VolumeId ?? "none")).Select(c => new EvidenceInput($"export:{export.Engine}:{export.Target}:{c.Item1}", c.Item2)).DistinctBy(i => i.Name).ToList();

    private IReadOnlyDictionary<string, string> Once(ref (IReadOnlyList<EvidenceInput> For, IReadOnlyDictionary<string, string> Inputs)? kept, IReadOnlyList<EvidenceInput> all, Func<IEnumerable<EvidenceInput>> look)
    {
        lock (_gate)
        {
            if (kept is { } seen && ReferenceEquals(seen.For, all))
            {
                return seen.Inputs;
            }
        }

        var inputs = look().DistinctBy(i => i.Name).ToDictionary(i => i.Name, i => i.Fingerprint, StringComparer.Ordinal);
        lock (_gate)
        {
            kept = (all, inputs);
        }

        return inputs;
    }

    private IEnumerable<EvidenceInput> Tools(string root)
    {
        var machine = _pc();
        var tools = ToolchainDoctor.Check(machine, root).Tools;
        return Of(tools, EngineEditors.Installed(machine)).Append(Fits(tools));
    }

    private IEnumerable<EvidenceInput> Exports(string projectId, string root)
    {
        var machine = _pc();
        return EngineEditors.Pin(root) is not { } pin ? Array.Empty<EvidenceInput>()
            : new ExportChecks(machine, volumes, ExportChecks.FreeSpace).Check(root, setups.Of(projectId), pin, EngineEditors.Installed(machine), CancellationToken.None).SelectMany(Of);
    }

    /// <summary>The files are listed each time; what uses what is only read again when one of them changed.</summary>
    private string Files(string root, string name, IReadOnlyList<EvidenceInput> all)
    {
        var listing = ProjectFiles.List(root, generated: false, CancellationToken.None);
        var seen = AgentFiles.Hash(root + string.Concat(listing.Files.Select(f => $"|{f.Relative}|{f.Size}|{f.ModifiedUtc.Ticks}")));
        ProjectGraph? graph = null;
        IReadOnlyList<string> results = Array.Empty<string>();
        lock (_gate)
        {
            if (_graph is { } kept && kept.Seen == seen && kept.Graph.TryGetTarget(out graph))
            {
                results = kept.Results;
            }
        }

        if (graph == null)
        {
            (graph, results) = (ProjectGraph.Read(listing, code: true, CancellationToken.None), EngineTestResults.Read(listing).Files);
            lock (_gate)
            {
                _graph = (seen, new WeakReference<ProjectGraph>(graph), results);
            }
        }

        return graph.Names(name == "graph:all" ? null : all.Where(i => i.Name.StartsWith("file:", StringComparison.Ordinal)).Select(i => i.Name[5..]).ToList(), results);
    }

    private string? App(string projectId, string file)
    {
        var setup = setups.Of(projectId);
        if (setup.AppExe is not { } exe || (setup.AppVolumeId != null && volumes.VolumeIdOf(exe) != setup.AppVolumeId))
        {
            return null;
        }

        var found = AppRecords.Programs(exe).SelectMany(AppSmoke.BuildFiles).FirstOrDefault(f => Path.GetFileName(f).Equals(file, StringComparison.OrdinalIgnoreCase));
        return found == null ? EvidenceChecks.Missing : ProjectFiles.Fingerprint(found);
    }
}
