using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Agent;

/// <summary>One change of a plan, typed by its operation; never a command line.</summary>
/// <param name="Verb">What is done, in words for the review: "set value", "copy file", "close app"...</param>
/// <param name="Target">What it is done to, as shown to the user.</param>
/// <param name="Before">The state it expects; the step is skipped when it is not so any more.</param>
/// <param name="After">The state it leaves.</param>
public sealed record RepairStep(string Verb, string Target, string? Before, string? After)
{
    /// <summary>Why a step cannot run whose words are not those of <see cref="Data"/>.</summary>
    public const string Unlike = "What this plan says is not what it would do, so it does not run. Reject it and make a new one.";

    /// <summary>Gets what the operation needs to run the step (its own keys). The page does not show it, so an operation
    /// compares the words with it (<see cref="ReadsLike"/>): any program of the user can write a plan file.</summary>
    public IReadOnlyDictionary<string, string> Data { get; init; } = new Dictionary<string, string>();

    /// <summary>Whether the user reads the same in both steps: what is done to what, and how it is before and after.</summary>
    public bool ReadsLike(RepairStep other) =>
        other != null && (Verb, Target, Before, After) == (other.Verb, other.Target, other.Before, other.After);
}

/// <summary>A frozen plan of one operation. Made by an inspection, reviewed by the user, run by the app.</summary>
public sealed record RepairPlan(string Id, string Operation, string Title, IReadOnlyList<RepairStep> Steps, DateTime CreatedUtc, DateTime ExpiresUtc)
{
    /// <summary>Gets who asked for it (the assistant's name), if anyone.</summary>
    public string? Principal { get; init; }

    public string? ProjectId { get; init; }

    /// <summary>Gets the volumes it touches and their attachment numbers (<c>vol-... → 4</c>); it does not run on others.</summary>
    public IReadOnlyDictionary<string, int> Volumes { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets what could go wrong, what is left out and why, for the review.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether undo restores everything it changes.</summary>
    public bool Reversible { get; init; } = true;
}

/// <summary>What happened to a step.</summary>
public sealed record RepairStepResult(bool Ok, string? Problem = null)
{
    /// <summary>Gets what undo needs (saved in the journal before the next step runs).</summary>
    public IReadOnlyDictionary<string, string> Undo { get; init; } = new Dictionary<string, string>();

    public static RepairStepResult Done { get; } = new(true);

    public static RepairStepResult Refused(string problem) => new(false, problem);
}

/// <summary>
/// A kind of change Winhance can make after the user approves it. The list of operations is fixed in the app: a plan
/// naming another one is refused. An operation checks everything itself; a plan file is not trusted.
/// </summary>
public interface IRepairOperation
{
    /// <summary>Gets its name in plans and tools, e.g. <c>path_fix</c>.</summary>
    string Name { get; }

    string Title { get; }

    /// <summary>Gets a value indicating whether it may run without the user first turning it on in the review page. Only
    /// for changes that are fully undone and touch nothing of Windows.</summary>
    bool OnByDefault { get; }

    /// <summary>Gets a value indicating whether its steps find their drive by its identity and not by a letter, so that undo
    /// also works after the drive got another one.</summary>
    bool WorksUnderAnyLetter => false;

    /// <summary>Why the step may not run now; null when it may. Called for the review and again right before it runs. A step
    /// whose words say something else than its data does may never run.</summary>
    string? Check(RepairPlan plan, RepairStep step);

    Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken);

    /// <summary>Takes a finished step back, checking first that nothing changed since.</summary>
    Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken);
}

/// <summary>The plans inspections made (both the app and the MCP server write them; only the app runs them).</summary>
public interface IRepairPlans
{
    /// <summary>Gives the plan an id and an expiry time and saves it.</summary>
    RepairPlan Save(string operation, string title, IReadOnlyList<RepairStep> steps, Func<RepairPlan, RepairPlan>? with = null);

    /// <summary>The plan as it was made; null when there is none, it was changed since, or it has expired.</summary>
    RepairPlan? Load(string planId);
}
