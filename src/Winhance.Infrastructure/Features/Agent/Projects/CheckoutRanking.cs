using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>What decides between the places one project was found in.</summary>
internal sealed record CheckoutFacts(string Id)
{
    /// <summary>Gets what it can never be when it is one of these; null for a checkout or a copy.</summary>
    public CheckoutKind? Fixed { get; init; }

    public bool IsPinned { get; init; }

    /// <summary>Gets a value indicating whether its drive cannot be mistaken for another one.</summary>
    public bool VolumeCertain { get; init; }

    public bool HasHistory { get; init; }

    public string? Branch { get; init; }

    /// <summary>Gets a value indicating whether commits, stashes or edits of tracked files are only here.</summary>
    public bool HasOwnChanges { get; init; }

    /// <summary>Gets how many of the other places' current commits its repository holds, and how many places have one.</summary>
    public (int Held, int Others) Commits { get; init; }

    /// <summary>Gets a value indicating whether another place's repository holds the commit it is on.</summary>
    public bool IsHeldElsewhere { get; init; }

    /// <summary>Gets a value indicating whether a project file names an engine and an identity (a GUID or name).</summary>
    public bool HasProjectFile { get; init; }

    /// <summary>Gets a value indicating whether it is a linked worktree.</summary>
    public bool IsLinked { get; init; }

    /// <summary>Gets a value indicating whether the checkout that holds a linked worktree's commits was found too.</summary>
    public bool RepositoryIsHere { get; init; }
}

/// <summary>The places in order, what each is for, and which one to work in.</summary>
internal sealed record CheckoutOrder(IReadOnlyList<(string Id, CheckoutKind Kind, IReadOnlyList<string> Because)> Ranked, string? WorkIn, string Choice, string Reason);

/// <summary>
/// Chooses the checkout to work in (agent contract WF-13). The user's pin decides; without one, evidence is weighed, and
/// when it does not clearly favour one place none is chosen. Exported games, bare repositories and submodules never are.
/// </summary>
internal static class CheckoutRanking
{
    /// <summary>Puts the places in order; those of equal weight stay in the order given.</summary>
    public static CheckoutOrder Rank(IReadOnlyList<CheckoutFacts> places)
    {
        var weighed = places.Select(p => (Place: p, Weight: Weigh(p, out var because), Because: because)).OrderByDescending(p => p.Weight).ToList();
        var able = weighed.Where(p => p.Weight >= 0).ToList();
        var (workIn, choice, reason) = Choose(able, places);
        var ranked = weighed.OrderByDescending(p => p.Place.Id == workIn).Select(p => (p.Place.Id, KindOf(p.Place, workIn), p.Because)).ToList();
        return new CheckoutOrder(ranked, workIn, choice, reason);
    }

    private static (string? WorkIn, string Choice, string Reason) Choose(List<(CheckoutFacts Place, int Weight, IReadOnlyList<string> Because)> able, IReadOnlyList<CheckoutFacts> all)
    {
        if (able.Count == 0)
        {
            return all.Any(p => p.Fixed == null)
                ? (null, "undecided", "It cannot be told which drive it is on, so no copy is chosen.")
                : (null, "no_source", all.All(p => p.Fixed == CheckoutKind.PlayerBuild) ? "Only an exported game was found here. It is not source." : "No checkout to work in was found here.");
        }

        var pinned = able.Where(p => p.Place.IsPinned).ToList();
        if (pinned.Count > 0)
        {
            return pinned.Count == 1 ? (pinned[0].Place.Id, "pinned", "You pinned this copy.") : (null, "undecided", "More than one copy is pinned. Unpin the ones you do not work in.");
        }

        if (able.Count == 1)
        {
            return (able[0].Place.Id, "only_one", "It is the only copy with source that was found here.");
        }

        if (able.Count(p => p.Place.HasOwnChanges) > 1)
        {
            return (null, "undecided", "More than one copy holds changes of its own. Pin the one to work in.");
        }

        return able[0].Weight - able[1].Weight >= 20
            ? (able[0].Place.Id, "likely", able[0].Because[0])
            : (null, "undecided", "The copies are too alike to choose one. Pin the one to work in.");
    }

    /// <summary>More for more evidence that people work here; below zero when it must not be chosen.</summary>
    private static int Weigh(CheckoutFacts place, out IReadOnlyList<string> because)
    {
        var reasons = new List<string>();
        because = reasons;
        if (place.Fixed is { } kind)
        {
            reasons.Add(kind switch
            {
                CheckoutKind.PlayerBuild => "It is an exported game, not source.",
                CheckoutKind.BareRepository => "It has no working files.",
                _ => "It belongs to the project around it.",
            });
            return -2;
        }

        if (!place.VolumeCertain)
        {
            reasons.Add("Its drive cannot be told from another one.");
            return -1;
        }

        var weight = 0;
        Count(place.IsPinned, 1000, "You pinned it.");
        if (place.RepositoryIsHere && !place.IsPinned)
        {
            reasons.Add("It is a worktree of another checkout here.");
            return -1;
        }

        Count(place.HasOwnChanges, 100, "It holds commits or edits of its own.");
        Count(place.HasHistory, 40, "It has its Git history.");
        Count(place.Commits.Others > 0 && place.Commits.Held == place.Commits.Others, 30, "Its repository holds the commits of all other copies.");
        Count(place.Branch != null, 20, $"It is on the branch {OutsideText.Name(place.Branch ?? string.Empty)}.");
        Count(place.HasProjectFile, 10, "Its project file is here.");
        if (reasons.Count == 0)
        {
            reasons.Add("Nothing here tells what it is for.");
        }

        return weight;

        void Count(bool holds, int more, string reason)
        {
            if (holds)
            {
                weight += more;
                reasons.Add(reason);
            }
        }
    }

    private static CheckoutKind KindOf(CheckoutFacts place, string? workIn)
    {
        if (place.Fixed is { } kind)
        {
            return kind;
        }

        if (place.IsLinked)
        {
            return CheckoutKind.LinkedWorktree;
        }

        if (place.Id == workIn || (place.HasHistory && place.HasOwnChanges))
        {
            return CheckoutKind.Authoring;
        }

        return !place.HasHistory ? CheckoutKind.Copy
            : workIn != null && place.IsHeldElsewhere ? CheckoutKind.ValidationClone
            : CheckoutKind.Clone;
    }
}
