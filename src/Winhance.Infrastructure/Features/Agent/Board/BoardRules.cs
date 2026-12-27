using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Board;

/// <summary>
/// What on the board needs somebody, one rule each. A rule only looks at what it is given and at the time, and says nothing
/// about what is not known: an agent without a time, a task that may not have been read.
/// </summary>
public static class BoardRules
{
    /// <summary>HermesProof asks for a sign of life every few minutes; a build or a test run may take longer.</summary>
    public static readonly TimeSpan SilentAfter = TimeSpan.FromMinutes(15);

    /// <summary>How long a request may wait when the asker named no time.</summary>
    public static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(30);

    /// <summary>What an agent says it waits for, and its call for help, count this long; after that nobody waits any more.</summary>
    private static readonly TimeSpan StillWaits = TimeSpan.FromDays(1);

    /// <summary>What an agent that completed its work says of itself.</summary>
    private const string Finished = "done";

    /// <summary>Every finding, the most severe first.</summary>
    /// <param name="hasJustWoken">The PC slept until a moment ago. Nobody could give a sign of life, renew a lock or answer
    /// meanwhile, so that is not held against an agent yet.</param>
    public static IReadOnlyList<BoardFinding> Find(IReadOnlyList<BoardProject> projects, DateTime nowUtc, bool hasJustWoken = false)
    {
        ArgumentNullException.ThrowIfNull(projects);
        return projects.SelectMany(p => (hasJustWoken ? Array.Empty<BoardFinding>() : SilentAgents(p, nowUtc).Concat(RanOut(p, nowUtc)).Concat(NoAnswer(p, nowUtc))).Concat(StuckTasks(p, nowUtc)).Concat(BrokenLedger(p)))
            .Concat(SeparateFolders(projects, nowUtc))
            .OrderByDescending(f => f.Severity).ThenBy(f => f.ProjectName, StringComparer.CurrentCultureIgnoreCase).ThenBy(f => f.Kind, StringComparer.Ordinal).ThenBy(f => f.What, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>An agent that still holds locks or a claimed task and has not been heard of for a while, although it did not
    /// say it would be quiet; or that said a while ago that it is done.</summary>
    public static IEnumerable<BoardFinding> SilentAgents(BoardProject project, DateTime nowUtc)
    {
        foreach (var agent in project.Agents.Where(a => IsSilent(a, nowUtc) || (a.Status == Finished && nowUtc - a.SeenUtc > SilentAfter)))
        {
            var locks = project.Locks.Where(l => l.Owner == agent.Name && !l.HasRunOut(nowUtc)).ToList();
            var tasks = ClaimsOf(project, agent.Name).Where(t => !(t.ExpiresUtc < nowUtc)).Select(t => t.Task.Id).ToList();
            if (locks.Count == 0 && tasks.Count == 0)
            {
                continue; // it holds nothing, or only what has run out, which is told by itself
            }

            // Named by everything it has, so that it stays the same finding while one after the other runs out.
            var all = project.Locks.Where(l => l.Owner == agent.Name).Select(l => l.TaskId).Concat(ClaimsOf(project, agent.Name).Select(t => t.Task.Id)).Distinct().Order(StringComparer.Ordinal);
            var holds = string.Join(", and ", new[] { locks.Count > 0 ? (locks.Count == 1 ? "a lock on " : "locks on ") + HermesBridge.Few(locks.Select(l => l.File).ToList()) : null, tasks.Count > 0 ? (tasks.Count == 1 ? "the task " : "the tasks ") + HermesBridge.Few(tasks) : null }.OfType<string>());
            var isDone = agent.Status == Finished;
            yield return Finding(project, "silent_agent", Level(project, agent.Name, tasks), string.Join('|', all.Prepend(agent.Name)),
                isDone ? $"{OutsideText.Name(agent.Name)} said that it is done, but still holds {holds}." : $"{OutsideText.Name(agent.Name)} gives no sign of life and still holds {holds}.",
                isDone ? "Ask it to give back what it does not need any more." : "Ask it whether it still works on this. If it has ended, another agent can take the work over in HermesProof.",
                isDone ? $"HermesProof: you said that you are done, but still hold {holds}. Give the files back with hermes_release_files. If the task is finished, call hermes_release_task; if it is not, tell me what is left."
                : $"HermesProof: you still hold {holds}, but gave no sign of life since {Utc(agent.SeenUtc!.Value)}. If you still work on it, call hermes_heartbeat. If it is finished, call hermes_complete_work. If you stopped before that, do not complete or release the task: that would count it as done. Give the files back with hermes_release_files and tell me how far it is.") with
            {
                Agent = agent.Name,
                SinceUtc = agent.SeenUtc,
            };
        }
    }

    /// <summary>Whether an agent was heard of before, but not for a while, and did not say that it would be quiet or is done.</summary>
    public static bool IsSilent(BoardAgent agent, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(agent);
        return agent.Status != Finished && nowUtc - agent.SeenUtc > SilentAfter && !(agent.QuietUntilUtc > nowUtc);
    }

    /// <summary>Locks and claims whose time is over. HermesProof still refuses the files to others until somebody recovers them.</summary>
    public static IEnumerable<BoardFinding> RanOut(BoardProject project, DateTime nowUtc)
    {
        foreach (var of in project.Locks.Where(l => l.HasRunOut(nowUtc)).GroupBy(l => (l.Owner, l.TaskId)))
        {
            var files = HermesBridge.Few(of.Select(l => l.File).ToList());
            var since = of.Min(l => l.ExpiresUtc!.Value);
            yield return Finding(project, "lock_ran_out", Level(project, of.Key.Owner, Array.Empty<string>()), $"{of.Key.Owner}|{of.Key.TaskId}",
                $"A lock of {OutsideText.Name(of.Key.Owner)} ran out: {files}.",
                "Nobody else gets these files until the lock is renewed or cleared. Ask the agent, or let another one clear it in HermesProof.",
                $"HermesProof: your lock on {files} ran out at {Utc(since)}. If you still work on it, call hermes_heartbeat before you edit. If not, call hermes_release_files. Any other agent can clear it with hermes_recover_stale_locks.") with
            {
                Agent = of.Key.Owner,
                SinceUtc = since,
            };
        }

        foreach (var task in project.Tasks.Where(t => t.Task is { IsOpen: true, State: "claimed" } && t.ExpiresUtc < nowUtc))
        {
            yield return Finding(project, "claim_ran_out", Level(project, task.Task.Owner, new[] { task.Task.Id }), $"{task.Task.Owner}|{task.Task.Id}",
                $"The claim of {OutsideText.Name(task.Task.Owner)} on the task {OutsideText.Name(task.Task.Id)} ran out.",
                "No other agent gets this task until it is put back. Ask the agent, or let another one put it back in HermesProof.",
                $"HermesProof: your claim on the task {OutsideText.Name(task.Task.Id)} ran out at {Utc(task.ExpiresUtc!.Value)}. If you still work on it, call hermes_heartbeat. If not, any agent can put it back in the queue with hermes_recover_stale_tasks.") with
            {
                Agent = task.Task.Owner,
                SinceUtc = task.ExpiresUtc,
            };
        }
    }

    /// <summary>Tasks and agents that wait for a task that is over, that does not exist, or that waits for them.</summary>
    public static IEnumerable<BoardFinding> StuckTasks(BoardProject project, DateTime nowUtc)
    {
        var open = project.Tasks.Where(t => t.Task.IsOpen).DistinctBy(t => t.Task.Id).ToDictionary(t => t.Task.Id, StringComparer.Ordinal);
        foreach (var circle in Circles(open))
        {
            var names = HermesBridge.Few(circle, 6);
            yield return Finding(project, "waits_in_circle", BoardSeverity.High, string.Join('|', circle),
                circle.Count == 1 ? $"The task {names} waits for itself, so it can never start." : $"These tasks wait for each other, so none of them can be finished: {names}.",
                circle.Count == 1 ? "Decide whether it can start as it is, and tell its agent." : "Decide which of them can start without the other, and tell its agent.",
                $"HermesProof: {(circle.Count == 1 ? $"the task {names} waits for itself" : $"these tasks wait for each other: {names}")}. Tell me what could start without the rest, and wait for my answer. Do not edit HermesProof's files.");
        }

        foreach (var task in open.Values)
        {
            if (project.KnowsAllTasks && task.Task.DependsOn.Where(d => !open.ContainsKey(d) && !project.Done.ContainsKey(d)).ToList() is { Count: > 0 } unknown)
            {
                var names = HermesBridge.Few(unknown);
                yield return Finding(project, "waits_for_unknown", BoardSeverity.Medium, $"{task.Task.Id}|{string.Join('|', unknown.Order(StringComparer.Ordinal))}",
                    $"The task {OutsideText.Name(task.Task.Id)} waits for {names}, which is no task of this project.",
                    "Tell its agent which task is meant, or let it add the missing one.",
                    $"HermesProof: the task {OutsideText.Name(task.Task.Id)} waits for {names}, which is no task of this project. Add it with hermes_enqueue_task if it is missing, or tell me which task is meant. Do not edit HermesProof's files.") with
                {
                    Agent = task.Task.Owner,
                };
            }

            // A task that is blocked for a reason of its own stays blocked, whatever its dependencies do.
            if (task.Task is { State: "blocked", DependsOn: { Count: > 0 } needs } && needs.All(d => IsLongDone(project, d, nowUtc))
                && (task.BlockedReason is "" or "blocked" || needs.Any(d => Names(task.BlockedReason, d))))
            {
                yield return IsDone(project, $"The task {OutsideText.Name(task.Task.Id)}", task.Task.Id, task.Task.Owner, HermesBridge.Few(needs));
            }
        }

        foreach (var agent in project.Agents.Where(a => a.Status != Finished && nowUtc - a.SeenUtc < StillWaits && IsLongDone(project, a.WaitsFor, nowUtc)))
        {
            yield return IsDone(project, OutsideText.Name(agent.Name), agent.Name, agent.Name, OutsideText.Name(agent.WaitsFor));
        }
    }

    /// <summary>Requests past the time their asker gave, or half an hour old when it gave none. An agent that asks for the same
    /// again and again is one finding, and so is one that calls the same agents for help.</summary>
    public static IEnumerable<BoardFinding> NoAnswer(BoardProject project, DateTime nowUtc)
    {
        foreach (var same in project.Requests.Where(r => (r.AnswerByUtc ?? r.AskedUtc + AnswerWithin) < nowUtc && (r.Kind != BoardRequestKind.Help || nowUtc - r.AskedUtc < StillWaits))
                     .GroupBy(r => $"{r.Kind}|{r.From}|{string.Join(',', r.To)}|{(r.Kind == BoardRequestKind.Help ? string.Empty : r.What)}"))
        {
            var request = same.MinBy(r => r.AskedUtc)!;
            var to = HermesBridge.Few(request.To);
            var from = OutsideText.Name(request.From);
            var what = request.Kind == BoardRequestKind.Unlock ? request.What : HermesBridge.Few(same.Select(r => r.What).Distinct().ToList()); // files are named by the bridge
            var asks = request.Kind switch
            {
                BoardRequestKind.Unlock => $"asked {to} for {what}",
                BoardRequestKind.Handoff => $"wants to hand work to {to}: {what}",
                _ => $"asked {to} for help: {what}",
            };
            var answer = request.Id.StartsWith("handoff_", StringComparison.Ordinal) ? "hermes_approve_handoff: approve or deny it" : "hermes_ack_message";
            yield return Finding(project, "no_answer", request.Kind == BoardRequestKind.Help ? BoardSeverity.Low : BoardSeverity.Medium, same.Key,
                $"{from} {asks}. Nobody answered.",
                $"Remind {to}. Until there is an answer, {from} may be waiting.",
                $"HermesProof: {from} {asks} ({OutsideText.Name(request.Id)}{(request.AskedUtc is { } asked ? ", " + Utc(asked) : string.Empty)}). Answer with {answer}.") with
            {
                Agent = request.To.Count == 1 ? request.To[0] : string.Empty,
                SinceUtc = request.AskedUtc,
            };
        }
    }

    /// <summary>A ledger that is not as it was written.</summary>
    public static IEnumerable<BoardFinding> BrokenLedger(BoardProject project)
    {
        if (project.Ledger is { State: LedgerState.Broken, Detail: { } detail })
        {
            yield return Finding(project, "ledger_broken", BoardSeverity.High, "ledger",
                detail,
                "Do not rely on this project's evidence until you know what happened. An agent can list the broken entries.",
                $"HermesProof: the evidence ledger of this project is not whole. {detail} Call hermes_verify_evidence and tell me which entries are concerned. Do not rewrite any entry.");
        }
    }

    /// <summary>Checkouts of one repository with open work in more than one coordination folder.</summary>
    public static IEnumerable<BoardFinding> SeparateFolders(IReadOnlyList<BoardProject> projects, DateTime nowUtc)
    {
        var told = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects.Where(p => p.HasCoordinator && p.Repository.Count > 0))
        {
            // The pinned checkouts of its repository, and the ones only their Git folder knows.
            var pinned = projects.Where(p => p.HasCoordinator && p.Repository.Intersect(project.Repository).Any()).ToList();
            var places = pinned.Where(p => p.HasOpenWork(nowUtc)).Select(p => (p.Name, p.Place))
                .Concat(pinned.SelectMany(p => p.Twins).Where(t => t.HasOpenWork(nowUtc) && projects.All(p => p.Place != t.Place)).Select(t => (t.Name, t.Place)))
                .DistinctBy(p => p.Place).OrderBy(p => p.Place, StringComparer.Ordinal).ToList();
            var key = string.Join('|', places.Select(p => p.Place));
            if (places.Count < 2 || !told.Add(key))
            {
                continue;
            }

            var names = HermesBridge.Few(places.Select(p => p.Name).Order(StringComparer.CurrentCultureIgnoreCase).ToList());
            yield return Finding(project, "separate_folders", BoardSeverity.Medium, key,
                $"Copies of this project have open work in separate HermesProof folders: {names}. Agents in one do not see the locks of the other.",
                "Let all agents of this project use one folder, normally that of the main checkout.",
                $"HermesProof: this project has open work in separate coordination folders: {names}. Ask me which of them is the right one, connect to it with hermes_connect_project, and do not lock or claim anything in the others.");
        }
    }

    private static IEnumerable<BoardTask> ClaimsOf(BoardProject project, string agent) => project.Tasks.Where(t => t.Task is { IsOpen: true, State: "claimed" } && t.Task.Owner == agent);

    /// <summary>High when others wait for the agent: a request to it, a task that needs one of its own, or an agent that says so.</summary>
    private static BoardSeverity Level(BoardProject project, string agent, IReadOnlyCollection<string> tasks) =>
        project.Requests.Any(r => r.Kind != BoardRequestKind.Help && r.To.Contains(agent))
        || project.Tasks.Any(t => t.Task.IsOpen && t.Task.DependsOn.Any(tasks.Contains))
        || project.Agents.Any(a => a.Name != agent && (a.WaitsFor == agent || tasks.Contains(a.WaitsFor)))
            ? BoardSeverity.High
            : BoardSeverity.Medium;

    /// <summary>Whether a task was over for so long that whoever waits for it should have noticed: an agent only looks now and then.</summary>
    private static bool IsLongDone(BoardProject project, string task, DateTime nowUtc) => project.Done.TryGetValue(task, out var over) && nowUtc - over > SilentAfter;

    private static BoardFinding IsDone(BoardProject project, string who, string key, string agent, string needs) =>
        Finding(project, "waits_for_done", BoardSeverity.Medium, $"{key}|{needs}",
            $"{who} still waits for {needs}, which is done.",
            "Tell the agent that it can go on.",
            $"HermesProof: {who} still waits for {needs}, which is done. Go on with it, or say what else it waits for.") with
        {
            Agent = agent,
        };

    /// <summary>The groups of open tasks that wait for each other, each once (Kosaraju's way, without recursion).</summary>
    private static IEnumerable<IReadOnlyList<string>> Circles(Dictionary<string, BoardTask> open)
    {
        // First every task after those it waits for, as far as that is possible...
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in open.Keys.Where(seen.Add))
        {
            var path = new Stack<(string Id, int Next)>();
            path.Push((start, 0));
            while (path.TryPop(out var at))
            {
                var needs = open[at.Id].Task.DependsOn;
                if (at.Next == needs.Count)
                {
                    order.Add(at.Id);
                    continue;
                }

                path.Push((at.Id, at.Next + 1));
                if (open.ContainsKey(needs[at.Next]) && seen.Add(needs[at.Next]))
                {
                    path.Push((needs[at.Next], 0));
                }
            }
        }

        // ...then back from the last one: whoever waits for it and was not placed yet is in a circle with it.
        var waiting = open.Values.SelectMany(t => t.Task.DependsOn.Where(open.ContainsKey).Select(d => (Needs: d, By: t.Task.Id))).ToLookup(p => p.Needs, p => p.By, StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in Enumerable.Reverse(order).Where(placed.Add))
        {
            var group = new List<string> { start };
            for (var i = 0; i < group.Count; i++)
            {
                group.AddRange(waiting[group[i]].Where(placed.Add));
            }

            if (group.Count > 1 || open[start].Task.DependsOn.Contains(start))
            {
                yield return group.Order(StringComparer.Ordinal).ToList();
            }
        }
    }

    /// <summary>Whether a text names a task, as a word of its own.</summary>
    private static bool Names(string text, string id)
    {
        for (var at = text.IndexOf(id, StringComparison.Ordinal); at >= 0; at = text.IndexOf(id, at + 1, StringComparison.Ordinal))
        {
            if ((at == 0 || !IsPart(text[at - 1])) && (at + id.Length == text.Length || !IsPart(text[at + id.Length])))
            {
                return true;
            }
        }

        return false;

        static bool IsPart(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_';
    }

    private static string Utc(DateTime at) => at.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);

    private static BoardFinding Finding(BoardProject project, string kind, BoardSeverity severity, string key, string what, string nextStep, string message) =>
        new("fnd-" + AgentFiles.Hash($"{project.ProjectId}|{kind}|{key}"), kind, severity, project.ProjectId, project.Name, what, nextStep, message);
}
