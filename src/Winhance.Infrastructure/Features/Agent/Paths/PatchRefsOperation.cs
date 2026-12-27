using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>
/// Changes old folders to new ones in the files the path audit knows (agent contract WF-17). A plan is not trusted: the
/// file must be one of <see cref="PathPlaces"/>, and every edit must be one the audit itself would make right now.
/// </summary>
public sealed class PatchRefsOperation(IVolumeIdentityService volumes, IPathSources sources) : IRepairOperation
{
    public const string OperationName = "patch_refs";

    internal const string VolumeKey = "volume";
    internal const string CloseKey = "closeFirst";
    private const string FileKey = "file";
    private const string RowKey = "row";
    private const string EditsKey = "edits";
    private const string TextBefore = "before";
    private const string TextAfter = "after";
    private const string Changed = "It is not as it was when it was checked. Check the paths again.";
    private const string NotHere = "Its project or drive is not here now.";

    public string Name => OperationName;

    public string Title => "Fix paths left behind by a moved project";

    /// <summary>Gets a value indicating whether it is on: it only changes text settings, and undo puts back every byte.</summary>
    public bool OnByDefault => true;

    public string? Check(RepairPlan plan, RepairStep step) => Try(() => Prepare(plan, step, back: false, writing: false).Problem);

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken) =>
        Task.Run(() => Make(plan, step, back: false, done: null), cancellationToken);

    /// <summary>Takes the edits back from the plan itself, so it also works when a crash kept <paramref name="done"/> from being saved.</summary>
    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) =>
        Task.Run(() => Make(plan, step, back: true, done), cancellationToken);

    internal static RepairStep Step(PathPlace place, string? row, string? volumeId, IReadOnlyList<PathFinding> fixes)
    {
        var edits = fixes.Select(f => f.Edit!).ToList();
        var data = new Dictionary<string, string>
        {
            [FileKey] = place.File,
            [EditsKey] = JsonSerializer.Serialize(edits, AgentFiles.Json),
        };
        if (row != null)
        {
            data[RowKey] = row;
        }

        if (volumeId != null)
        {
            data[VolumeKey] = volumeId;
        }

        if (place.Program != null)
        {
            data[CloseKey] = place.Program.TrimEnd('*');
        }

        return Words(place.File, edits) with { Data = data };
    }

    /// <summary>What the user reads of these edits.</summary>
    private static RepairStep Words(string file, IReadOnlyList<PathEdit> edits)
    {
        string Lines(Func<PathSpan, string> side) => string.Join('\n', edits.SelectMany(e => e.Spans.Select(s => $"{PathEditor.Show(e.At)}: {side(s)}")));
        return new RepairStep("change path", file, Lines(s => s.Old), Lines(s => s.New));
    }

    /// <param name="done">What the step gave when it ran, when that is known.</param>
    private RepairStepResult Make(RepairPlan plan, RepairStep step, bool back, RepairStepResult? done)
    {
        RepairStepResult? result = null;
        var problem = Try(() =>
        {
            var (why, text, next) = Prepare(plan, step, back, writing: true);
            if (why != null)
            {
                return why;
            }

            if (next != null)
            {
                // When nothing else touched the text since, undo has to give exactly what was there.
                if (back && done?.Undo.GetValueOrDefault(TextAfter) == AgentFiles.Hash(text!.Text) && done.Undo.TryGetValue(TextBefore, out var before) && before != AgentFiles.Hash(next))
                {
                    return Changed;
                }

                if (text!.Save(next) is { } refused)
                {
                    return refused;
                }

                result = new RepairStepResult(true) { Undo = new Dictionary<string, string> { [TextBefore] = AgentFiles.Hash(text.Text), [TextAfter] = AgentFiles.Hash(next) } };
            }

            return null;
        });
        return problem != null ? RepairStepResult.Refused(problem) : result ?? RepairStepResult.Done;
    }

    /// <summary>Everything that must hold, and the text to write; no text when it already is as wanted (a crash came after
    /// the file was written).</summary>
    private (string? Problem, PathText? Text, string? Next) Prepare(RepairPlan plan, RepairStep step, bool back, bool writing)
    {
        const string notThere = "It is not one of the files Winhance fixes paths in, or its project is not here.";
        if (plan.Operation != OperationName || !step.Data.TryGetValue(FileKey, out var file) || !step.Data.TryGetValue(EditsKey, out var json)
            || JsonSerializer.Deserialize<List<PathEdit>>(json, AgentFiles.Json) is not { Count: > 0 } edits || edits.Any(e => e?.Spans == null || e.At == null))
        {
            return ("This is not a path fix.", null, null);
        }

        var now = volumes.Current();
        bool IsReady(string? projectId) => projectId != null && volumes.Locate(projectId) is { State: ProjectState.Ready };
        var place = PathPlaces.OfApps(sources).Concat(PathPlaces.OfProjects(now)).FirstOrDefault(p => string.Equals(p.File, file, StringComparison.OrdinalIgnoreCase));
        if (place == null)
        {
            return (notThere, null, null);
        }

        // A write that was cut short can have taken away the file its project is recognised by. Then the edits must fit
        // what is left of it, and the project is only asked for once the file is back.
        var cutShort = PathText.IsCutShort(place);
        if (!cutShort && place.ProjectId != null && !IsReady(place.ProjectId))
        {
            return (notThere, null, null);
        }

        if (volumes.VolumeIdOf(place.File) != step.Data.GetValueOrDefault(VolumeKey))
        {
            return ("Another drive is there now.", null, null);
        }

        if ((volumes.WhyNotWritable(place.File) ?? place.WhyLinked()) is { } guarded)
        {
            return (guarded, null, null);
        }

        // Attachment numbers are not compared: the app and the MCP server count their own. A drive that came back under
        // another letter is caught below, since the audit would no longer make these edits.
        if (!back && ((!cutShort && !IsReady(plan.ProjectId)) || plan.Volumes.Keys.Any(id => !now.Volumes.Any(v => v.Id == id && v.IsOnline && v.Match == VolumeMatch.Unique))))
        {
            return (NotHere, null, null);
        }

        if (place.Program is { } program && sources.IsRunning(program))
        {
            return ($"Close {program.TrimEnd('*')} first. It would write its own list over the change.", null, null);
        }

        if (place.LockFile is { } held && File.Exists(held))
        {
            using var probe = new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }

        var texts = PathText.Open(place);
        var row = step.Data.GetValueOrDefault(RowKey);
        var movedRow = row != null && edits.FirstOrDefault(e => e.At == e.AtAfter && e.At == "row") is { } name ? PathMatcher.Replace(row, name.Spans) : row;
        var (from, to) = back ? (movedRow, row) : (row, movedRow);
        var there = texts.FirstOrDefault(t => t.Row == to) is { } done && PathEditor.IsDone(place.Format, done.Text, edits, back) ? done : null;
        var text = there ?? texts.FirstOrDefault(t => t.Row == from);
        var next = text == null || there != null ? null : PathEditor.Apply(place.Format, text.Text, edits, back);
        if (text == null || (there == null && next == null))
        {
            return (Changed, null, null);
        }

        if (writing)
        {
            PathText.Recover(place);
        }

        var unlike = back || step.ReadsLike(Words(file, edits)) ? null : RepairStep.Unlike;
        if (cutShort)
        {
            if (!writing)
            {
                return (unlike, text, next);
            }

            if ((place.ProjectId != null && !IsReady(place.ProjectId)) || (!back && !IsReady(plan.ProjectId)))
            {
                return (NotHere, null, null);
            }
        }

        if (!back && there == null)
        {
            var moves = PathMoves.Of(volumes).Where(m => place.ProjectId == plan.ProjectId || m.Project.Id == plan.ProjectId).Select(m => (m, new PathMatcher(m))).ToList();
            var wanted = PathEditor.Find(place, text, moves, texts.Where(t => t != text && t.Row != null).Select(t => t.Row!).ToList()).Select(f => f.Edit).ToHashSet();
            if (!edits.All(wanted.Contains))
            {
                return (Changed, null, null);
            }
        }

        return (unlike, text, next);
    }

    /// <summary>What went wrong with a file, in words for the user; null when nothing did.</summary>
    internal static string? Try(Func<string?> work)
    {
        const int sharingViolation = unchecked((int)0x80070020);
        const int lockViolation = unchecked((int)0x80070021);
        try
        {
            return work();
        }
        catch (IOException ex) when (ex.HResult is sharingViolation or lockViolation)
        {
            return "It is open in another program. Close it there first.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or JsonException)
        {
            return ex.Message;
        }
    }
}
