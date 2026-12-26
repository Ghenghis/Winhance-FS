using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// What the receipts of this area were made with, as it is now (see <see cref="IEvidenceInputSource"/>): <c>tool:engine</c>
/// is the editor the project asks for, <c>tool:node</c> and the like the version a terminal gets, <c>editor:Godot 4.3</c>
/// whether that editor is installed, and <c>app:Game.exe</c> the contents of the chosen build. No tool is started.
/// </summary>
public sealed class ToolInputs(IProjectSetups setups, IVolumeGuard volumes, Func<ToolMachine>? pc = null) : IEvidenceInputSource
{
    /// <summary>A receipt names many tools; they are looked for once.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    private readonly Func<ToolMachine> _pc = pc ?? ToolMachine.ThisPc;
    private readonly object _gate = new();
    private (string Root, long Ticks, IReadOnlyDictionary<string, string> Tools)? _seen;

    /// <inheritdoc/>
    public bool Reads(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.StartsWith("tool:", StringComparison.Ordinal) || name.StartsWith("editor:", StringComparison.Ordinal) || name.StartsWith("app:", StringComparison.Ordinal);
    }

    /// <inheritdoc/>
    public string? Read(ProjectLocation at, string name)
    {
        ArgumentNullException.ThrowIfNull(at);
        ArgumentNullException.ThrowIfNull(name);
        if (at.Path is not { } root)
        {
            return null;
        }

        try
        {
            return name == "tool:engine" ? Engine(EngineEditors.Pin(root))
                : name.StartsWith("app:", StringComparison.Ordinal) ? App(at.Project.Id, name[4..])
                : name.StartsWith("tool:", StringComparison.Ordinal) && !ToolLocator.Kinds.Any(k => k.Id == name[5..]) ? null // not a tool that is looked for here
                : Tools(root).GetValueOrDefault(name, "not there");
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

    private IReadOnlyDictionary<string, string> Tools(string root)
    {
        lock (_gate)
        {
            if (_seen is not { } seen || seen.Root != root || Environment.TickCount64 - seen.Ticks > Fresh.TotalMilliseconds)
            {
                var machine = _pc();
                _seen = seen = (root, Environment.TickCount64, Of(ToolchainDoctor.Check(machine, root).Tools, EngineEditors.Installed(machine)).ToDictionary(i => i.Name, i => i.Fingerprint, StringComparer.Ordinal));
            }

            return seen.Tools;
        }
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
