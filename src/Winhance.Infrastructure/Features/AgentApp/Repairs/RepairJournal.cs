using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

internal enum JournalKind
{
    Begin,

    /// <summary>The user continued the run: a new approval.</summary>
    Continue,

    /// <summary>A step is about to be made.</summary>
    Prepared,
    Applied,
    Verified,

    /// <summary>A step was made and its check did not pass. It is checked again, not made again.</summary>
    Unverified,
    Skipped,
    Failed,

    /// <summary>A step is about to be taken back.</summary>
    Undoing,
    Compensated,
    Kept,
    End,
}

/// <summary>One line of a journal.</summary>
internal sealed record JournalEntry(JournalKind Kind, DateTime Utc)
{
    public int? Step { get; init; }

    public string? Problem { get; init; }

    public IReadOnlyDictionary<string, string>? Undo { get; init; }

    public RepairPlan? Plan { get; init; }

    public string? User { get; init; }

    public IReadOnlyDictionary<string, int>? Volumes { get; init; }

    public IReadOnlyDictionary<string, string>? Roots { get; init; }
}

/// <summary>
/// What was done to a plan (agent contract WF-36), one file per plan. Every line is on the disk before the next thing
/// happens, and each is sealed together with the line before it: lines cannot be changed, taken out or put in. That the
/// file must be new is also what makes a plan run once, so a journal under another plan's name is not one.
/// </summary>
internal sealed class RepairJournal : IDisposable
{
    private readonly LineLog _log;
    private readonly RepairSeal _seal;
    private string _last;

    private RepairJournal(LineLog log, RepairSeal seal, string last) => (_log, _seal, _last) = (log, seal, last);

    /// <exception cref="IOException">The plan has a journal already.</exception>
    public static RepairJournal Create(string file, RepairSeal seal, JournalEntry begin)
    {
        var journal = new RepairJournal(new LineLog(file, mustBeNew: true), seal, string.Empty);
        try
        {
            journal.Add(begin);
            return journal;
        }
        catch
        {
            // The disk is full or away. Nothing was done yet, and without its first line the file would say that something was.
            journal.Dispose();
            File.Delete(file);
            throw;
        }
    }

    /// <summary>Opens a journal to add to it; null when a line of it does not have its seal.</summary>
    /// <exception cref="IOException">It is being written now.</exception>
    public static RepairJournal? Open(string file, RepairSeal seal)
    {
        var log = new LineLog(file);
        if (Parse(file, log.Lines, seal) != null)
        {
            return new RepairJournal(log, seal, log.Lines[^1][..64]);
        }

        log.Dispose();
        return null;
    }

    public void Add(JournalEntry entry)
    {
        var text = JsonSerializer.Serialize(entry, AgentFiles.Json);
        var seal = _seal.Of(_last + text);
        _log.Add(seal + " " + text);
        _last = seal;
    }

    public void Dispose() => _log.Dispose();

    /// <summary>The run a journal tells of.</summary>
    public static RepairRun Read(string file, RepairSeal seal)
    {
        var id = Path.GetFileNameWithoutExtension(file);
        var held = LineLog.IsHeld(file);
        var lines = LineLog.Read(file);
        if (lines == null || Parse(file, lines, seal) is not { } entries)
        {
            return new RepairRun(id, RepairRunState.Unverified, null, Array.Empty<RepairStepRecord>(), File.GetCreationTimeUtc(file))
            {
                Problem = lines is { Count: 0 }
                    ? "Its record is empty: Winhance ended before the first step, or another program emptied the file. Look at it yourself and make a new plan."
                    : "The record of this repair is damaged, or it was not written by this version of Winhance on this PC. Nothing is continued or undone from it.",
            };
        }

        return Fold(id, entries, held);
    }

    /// <summary>The run of a plan.</summary>
    public static string RunId(string planId) => "run-" + planId["plan-".Length..];

    /// <summary>The entries; null when there is none, one does not have its seal or is not understood (another version), or they are of
    /// another plan than the file is.</summary>
    private static List<JournalEntry>? Parse(string file, IReadOnlyList<string> lines, RepairSeal seal)
    {
        var (entries, last) = (new List<JournalEntry>(), string.Empty);
        foreach (var line in lines)
        {
            if (line.Length < 66 || !seal.Fits(last + line[65..], line[..64]) || Entry(line[65..]) is not { } entry)
            {
                return null;
            }

            entries.Add(entry);
            last = line[..64];
        }

        return entries is [{ Kind: JournalKind.Begin, Plan: { } plan }, ..] && WholeValue.Is(plan) && plan.Id.StartsWith("plan-", StringComparison.Ordinal) && RunId(plan.Id) == Path.GetFileNameWithoutExtension(file) ? entries : null;
    }

    private static JournalEntry? Entry(string text)
    {
        try
        {
            return JsonSerializer.Deserialize<JournalEntry>(text, AgentFiles.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static RepairRun Fold(string id, List<JournalEntry> entries, bool held)
    {
        var plan = entries[0].Plan!;
        var steps = plan.Steps.Select(_ => new RepairStepRecord(RepairStepState.Waiting, null, null)).ToArray();
        var undoing = false;
        foreach (var e in entries.Where(e => e.Step is { } n && n >= 0 && n < steps.Length))
        {
            var step = steps[e.Step!.Value];
            steps[e.Step.Value] = e.Kind switch
            {
                JournalKind.Prepared => new RepairStepRecord(RepairStepState.Prepared, null, step.Result),
                JournalKind.Applied => new RepairStepRecord(RepairStepState.Applied, null, new RepairStepResult(true) { Undo = e.Undo ?? new Dictionary<string, string>() }),
                JournalKind.Verified => step with { State = RepairStepState.Verified, Problem = null },
                JournalKind.Unverified => step with { State = RepairStepState.Applied, Problem = e.Problem },
                JournalKind.Skipped => step with { State = RepairStepState.Skipped, Problem = e.Problem },
                JournalKind.Failed => new RepairStepRecord(RepairStepState.Failed, e.Problem, e.Undo == null ? step.Result : new RepairStepResult(false, e.Problem) { Undo = e.Undo }),
                JournalKind.Compensated => step with { State = RepairStepState.Compensated, Problem = null },
                JournalKind.Kept => step with { State = RepairStepState.Kept, Problem = e.Problem },
                _ => step,
            };
            undoing |= e.Kind == JournalKind.Undoing;
        }

        var ended = entries[^1].Kind == JournalKind.End;
        var state = held ? RepairRunState.Running
            : undoing ? ended && steps.All(s => s.State is RepairStepState.Compensated or RepairStepState.Waiting or RepairStepState.Skipped or RepairStepState.Failed && !RepairBroker.IsUnsure(s)) ? RepairRunState.Undone : RepairRunState.PartlyUndone
            : !ended ? RepairRunState.Interrupted
            : steps.All(s => s.State == RepairStepState.Verified) ? RepairRunState.Done
            : RepairRunState.Stopped;
        var roots = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (volume, root) in entries.Where(e => e.Roots != null).SelectMany(e => e.Roots!))
        {
            roots[volume] = root; // a drive that was away at the end keeps the place it had before
        }

        var approved = entries.Last(e => e.Kind is JournalKind.Begin or JournalKind.Continue);
        return new RepairRun(id, state, plan, steps, entries[0].Utc)
        {
            EndedUtc = ended ? entries[^1].Utc : null,
            Problem = ended ? entries[^1].Problem : null,
            Volumes = approved.Volumes ?? new Dictionary<string, int>(),
            Roots = roots,
        };
    }
}
