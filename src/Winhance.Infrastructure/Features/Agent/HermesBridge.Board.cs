using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Board;
using Winhance.Infrastructure.Features.Agent.Projects;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>What the board shows of a project: its agents, tasks, locks, open requests, tickets and the state of its ledger.</summary>
public sealed partial class HermesBridge
{
    private const string Presence = "presence";
    private const string Handoffs = "handoffs";
    private const string Tickets = "bug_tickets";

    /// <summary>How many of the tasks that are over are shown.</summary>
    private const int DoneShown = 20;

    private const int MaxCheckouts = 50;

    /// <summary>How long HermesProof waits for an answer when the asker names no time.</summary>
    private const double DefaultAnswerMinutes = 30;

    private static readonly string[] BoardParts = HermesFiles.Queue.Concat(new[] { HermesFiles.Locks, HermesFiles.Tasks, HermesFiles.Done, Presence, Handoffs, Tickets, HermesFiles.Inbox }).ToArray();

    private static readonly string[] WorkParts = HermesFiles.Queue.Concat(new[] { HermesFiles.Locks, HermesFiles.Tasks }).ToArray();

    /// <summary>The last check of each ledger, which holds while the file is the same.</summary>
    private readonly ConcurrentDictionary<string, (string Stamp, HermesLedger.Result Result)> _ledgers = new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public BoardProject Look(string projectId, BoardProject? before = null, CancellationToken cancellationToken = default)
    {
        var at = volumes.Locate(projectId);
        if (at is not { State: ProjectState.Ready, Path: { } root })
        {
            return new BoardProject(projectId, at?.Project.Name ?? string.Empty) { Problem = at?.Problem ?? "No pinned project has that id." };
        }

        var empty = new BoardProject(projectId, at.Project.Name);
        var folder = Path.Combine(root, FolderName);
        if (!Directory.Exists(folder))
        {
            return empty;
        }

        if (HermesFiles.IsLink(folder))
        {
            return empty with { Problem = LinkedFolder };
        }

        try
        {
            var (common, origin) = ProjectMarkers.Repository(root);
            var twins = Twins(common, root);
            var ledger = Path.Combine(folder, "evidence", "ledger.ndjson");
            var ledgerStamp = StampOf(ledger) + StampOf(HermesLedger.CheckpointOf(root));
            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var files = new HermesFiles(folder, BoardParts);
                var stamp = AgentFiles.Hash(string.Join('\n', twins.Select(t => t.Folder + t.Files.Stamp).Concat(new[] { root, at.Volume?.Generation.ToString() ?? string.Empty, at.Project.Name, common, origin, ledgerStamp, files.Stamp })));
                if (before?.Stamp == stamp)
                {
                    return before;
                }

                var read = ReadBoard(empty, files, CheckLedger(ledger, ledgerStamp, root, cancellationToken));

                // A task moves from one folder to the next while it is read, so what was read counts only when nothing moved.
                var after = new HermesFiles(folder, BoardParts);
                var isSame = after.Stamp == files.Stamp && after.IsSettled;
                if (!isSame && attempt < 3)
                {
                    cancellationToken.WaitHandle.WaitOne(HermesFiles.Tick);
                    continue;
                }

                if (volumes.Locate(projectId) is not { State: ProjectState.Ready } still || still.Volume?.Generation != at.Volume?.Generation)
                {
                    return empty with { Problem = "Its drive went away while it was read." };
                }

                return read with
                {
                    Stamp = isSame ? stamp : string.Empty,
                    KnowsAllTasks = isSame && read.KnowsAllTasks,
                    Notes = isSame ? read.Notes : read.Notes.Append("Its agents changed it while it was read, so some of it may be a moment old.").ToList(),
                    Place = PlaceOf(root),
                    Repository = new[] { common == null ? null : "folder|" + common, origin == null ? null : "address|" + Address(origin) }.OfType<string>().Select(k => AgentFiles.Hash(k.ToUpperInvariant())).ToList(),
                    Twins = twins.Select(t => Twin(t.Folder, t.Files)).ToList(),
                };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return empty with { Problem = "Its HermesProof folder cannot be read now." };
        }
    }

    private BoardProject ReadBoard(BoardProject project, HermesFiles files, HermesLedger.Result ledger)
    {
        var locks = Locks(files);
        var tasks = Tasks(files, HermesFiles.Queue);
        var over = files.Read(HermesFiles.Done, DoneShown).Select(t => Task(files, t, HermesFiles.Done)).OfType<BoardTask>();
        var open = tasks.Where(t => t.Task.IsOpen).Select(t => t.Task.Id).ToHashSet(StringComparer.Ordinal);
        var done = files.Of(HermesFiles.Done).Select(f => (Id: Path.GetFileNameWithoutExtension(f.Name), Utc: f.LastWriteTimeUtc))
            .Concat(tasks.Where(t => !t.Task.IsOpen).Select(t => (t.Task.Id, Utc: t.SeenUtc ?? DateTime.MinValue)))
            .Where(t => !open.Contains(t.Id)).DistinctBy(t => t.Id).ToDictionary(t => t.Id, t => t.Utc, StringComparer.Ordinal);
        var agents = Agents(files, locks, tasks, ledger.Seen);
        var tickets = OpenTickets(files);
        var requests = Requests(files, locks.Select(l => l.Lock).ToList()); // last: the letters are the most to read
        return project with
        {
            HasCoordinator = true,
            Agents = agents,
            Tasks = tasks.Where(t => t.Task.IsOpen)
                .Concat(tasks.Where(t => !t.Task.IsOpen).Concat(over).DistinctBy(t => t.Task.Id).Where(t => done.ContainsKey(t.Task.Id)).OrderByDescending(t => t.SeenUtc).Take(DoneShown)).ToList(),
            Done = done,
            KnowsAllTasks = HermesFiles.Queue.Append(HermesFiles.Tasks).Append(HermesFiles.Done).All(p => files.ProblemOf(p) == null),
            Locks = locks.Select(l => l.Lock).ToList(),
            Requests = requests,
            Tickets = tickets,
            Ledger = ledger.Ledger,
            SeenUtc = agents.Select(a => a.SeenUtc).Concat(requests.Select(r => r.AskedUtc)).Concat(ledger.Seen.Values.Select(v => (DateTime?)v)).Max(),
            Notes = files.Problems.Take(5).ToList(),
        };
    }

    /// <summary>Who is there, and who only holds something there. An agent that sends heartbeats for its locks, or adds
    /// evidence, is alive even when it does not renew its presence.</summary>
    private static List<BoardAgent> Agents(HermesFiles files, List<(HermesLock Lock, DateTime? SeenUtc)> locks, List<BoardTask> tasks, IReadOnlyDictionary<string, DateTime> ledger)
    {
        var agents = new Dictionary<string, BoardAgent>(StringComparer.Ordinal);
        foreach (var p in files.Read(Presence))
        {
            if (Word(p, "owner") is { } name)
            {
                agents.TryAdd(name, new BoardAgent(name, State(p, "status") ?? "unknown")
                {
                    TaskId = Word(p, "task_id") ?? string.Empty,
                    WaitsFor = Word(p, "waiting_on") ?? string.Empty,
                    Note = Word(p, "note") ?? string.Empty,
                    SeenUtc = Time(p, "updated_utc"),
                    QuietUntilUtc = Time(p, "expires_utc"),
                });
            }
        }

        var held = tasks.Where(t => t.Task is { State: "claimed", Owner.Length: > 0 }).Select(t => (t.Task.Owner, t.Task.Id, t.SeenUtc))
            .Concat(locks.Where(l => l.Lock.Owner != "unknown").Select(l => (l.Lock.Owner, Id: l.Lock.TaskId, l.SeenUtc)));
        foreach (var of in held.GroupBy(h => h.Owner, StringComparer.Ordinal))
        {
            var agent = agents.GetValueOrDefault(of.Key) ?? new BoardAgent(of.Key, "unknown");
            agents[of.Key] = agent with
            {
                TaskId = agent.TaskId.Length > 0 ? agent.TaskId : of.Select(h => h.Id).FirstOrDefault(i => i.Length > 0) ?? string.Empty,
                SeenUtc = of.Select(h => h.SeenUtc).Append(agent.SeenUtc).Max(),
            };
        }

        return agents.Values.Select(a => ledger.TryGetValue(a.Name, out var wrote) && (a.SeenUtc == null || a.SeenUtc < wrote) ? a with { SeenUtc = wrote } : a)
            .OrderByDescending(a => a.SeenUtc).ThenBy(a => a.Name, StringComparer.Ordinal).ToList();
    }

    /// <summary>The requests nobody answered: for files (HermesProof keeps them as handoffs), to take over work, and for help.</summary>
    private static List<BoardRequest> Requests(HermesFiles files, List<HermesLock> locks)
    {
        var letters = files.Read(HermesFiles.Inbox).ToList();
        var requests = new List<BoardRequest>();
        foreach (var r in files.Read(Handoffs).Where(r => Word(r, "status") == "requested"))
        {
            var owner = Word(r, "current_owner") ?? string.Empty;
            var wanted = Words(r.GetValueOrDefault("files"));
            if (Word(r, "id") is not { } id || (files.ProblemOf(HermesFiles.Locks) == null && !locks.Any(l => l.Owner == owner && wanted.Contains(l.File, StringComparer.OrdinalIgnoreCase))))
            {
                continue; // the files are free or somebody else's by now, so there is nothing left to answer
            }

            var asked = Time(r, "requested_utc");
            var letter = letters.FirstOrDefault(m => Data(m, "handoff_request_id") as string == id);
            requests.Add(new BoardRequest(id, BoardRequestKind.Unlock, Word(r, "requester") ?? "unknown", new[] { owner }, Few(wanted), asked, letter == null ? null : AnswerBy(letter, asked)));
        }

        foreach (var same in letters.Where(m => m.GetValueOrDefault("requires_ack") is true && Data(m, "handoff_request_id") == null && KindOf(m) != null)
                     .GroupBy(m => (Kind: KindOf(m)!.Value, From: Word(m, "sender") ?? "unknown", Subject: Word(m, "subject") ?? string.Empty, At: Word(m, "created_utc"))))
        {
            // Help is asked of several agents at once; one that says yes is enough.
            var open = same.Where(m => Word(m, "acked_utc") == null).ToList();
            if (open.Count == 0 || same.Any(m => Word(m, "ack_status") is "acknowledged" or "done"))
            {
                continue;
            }

            var asked = Time(open[0], "created_utc");
            requests.Add(new BoardRequest(Word(open[0], "id") ?? string.Empty, same.Key.Kind, same.Key.From, open.Select(m => Word(m, "recipient")).OfType<string>().Order(StringComparer.Ordinal).ToList(), same.Key.Subject, asked, AnswerBy(open[0], asked)));
        }

        return requests.OrderBy(r => r.AskedUtc).ThenBy(r => r.Id, StringComparer.Ordinal).ToList();

        static BoardRequestKind? KindOf(Dictionary<string, object?> letter) => Word(letter, "type") switch
        {
            "unlock_request" => BoardRequestKind.Unlock,
            "handoff" => BoardRequestKind.Handoff,
            "assistance_request" => BoardRequestKind.Help,
            _ => null,
        };

        static object? Data(Dictionary<string, object?> letter, string name) => (letter.GetValueOrDefault("metadata") as Dictionary<string, object?>)?.GetValueOrDefault(name);

        static DateTime? AnswerBy(Dictionary<string, object?> letter, DateTime? asked) =>
            letter.GetValueOrDefault("metadata") is Dictionary<string, object?> m
                ? Time(m, "needed_by_utc") ?? Time(m, "response_deadline_utc") ?? (m.GetValueOrDefault("deadline_minutes") is double minutes and > 0 and <= 1440 ? asked?.AddMinutes(minutes) : null)
                : null;
    }

    private static List<BoardTicket> OpenTickets(HermesFiles files)
    {
        var ranks = new[] { "critical", "high", "medium", "low", "info" };
        var tickets = new List<BoardTicket>();
        foreach (var t in files.Read(Tickets))
        {
            var id = Word(t, "ticket_id");
            if (id != null && t.GetValueOrDefault("ticket_schema_version") is { } version && version is not TaskVersion)
            {
                files.Say(Tickets, $"{OutsideText.Name(id)} is in a format this version of Winhance-FS does not know, so it is not shown.");
            }
            else if (id != null && State(t, "status") is not ("closed" or "wontfix" or "duplicate"))
            {
                tickets.Add(new BoardTicket(id, Word(t, "title") ?? string.Empty, State(t, "severity") ?? "unknown", State(t, "status") ?? "unknown", Word(t, "assignee") ?? string.Empty, t.GetValueOrDefault("release_blocker") is true, Time(t, "updated_utc")));
            }
        }

        return tickets.OrderBy(t => Array.IndexOf(ranks, t.Severity) is >= 0 and var rank ? rank : ranks.Length).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
    }

    /// <summary>"Assets/Art, README.md and 3 more".</summary>
    internal static string Few(IReadOnlyList<string> names, int most = 3) =>
        string.Join(", ", names.Take(most).Select(OutsideText.Name)) + (names.Count > most ? $" and {names.Count - most} more" : string.Empty);

    private HermesLedger.Result CheckLedger(string file, string stamp, string root, CancellationToken cancellationToken)
    {
        if (_ledgers.TryGetValue(file, out var known) && known.Stamp == stamp)
        {
            return known.Result;
        }

        var result = HermesLedger.Check(file, root, cancellationToken: cancellationToken);
        _ledgers[file] = (stamp, result);
        return result;
    }

    /// <summary>The other checkouts that the same Git folder knows of, and what their coordination folders hold. Only on
    /// drives of this PC, and never through a link.</summary>
    private List<(string Folder, HermesFiles Files)> Twins(string? common, string root)
    {
        var twins = new List<(string, HermesFiles)>();
        try
        {
            foreach (var place in Checkouts(common).Where(p => PlaceOf(p) != PlaceOf(root)).Order(StringComparer.OrdinalIgnoreCase))
            {
                var folder = Path.Combine(place, FolderName);
                if (volumes.VolumeIdOf(place) != null && Directory.Exists(folder) && !HermesFiles.IsLink(place) && !HermesFiles.IsLink(folder))
                {
                    twins.Add((place, new HermesFiles(folder, WorkParts)));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // What Git knows cannot be read now; the project itself still can.
        }

        return twins;
    }

    private static IEnumerable<string> Checkouts(string? common)
    {
        if (common != null && Path.GetFileName(common).Equals(".git", StringComparison.OrdinalIgnoreCase) && Path.GetDirectoryName(common) is { } main)
        {
            yield return main;
        }

        var linked = common == null ? null : Path.Combine(common, "worktrees");
        foreach (var entry in Directory.Exists(linked) && !HermesFiles.IsLink(linked) ? Directory.EnumerateDirectories(linked).Take(MaxCheckouts) : Array.Empty<string>())
        {
            if (SharedFile.Text(Path.Combine(entry, "gitdir"), 4096)?.Trim() is { Length: > 0 } named && SharedFile.FullPath(named, entry) is { } file && Path.GetDirectoryName(file) is { } folder)
            {
                yield return folder;
            }
        }
    }

    private static BoardTwin Twin(string folder, HermesFiles files)
    {
        var locks = Locks(files);
        return new BoardTwin(Path.GetFileName(folder), PlaceOf(folder), Tasks(files, HermesFiles.Queue).Any(t => t.Task.IsOpen), locks.Select(l => (DateTime?)(l.Lock.ExpiresUtc ?? DateTime.MaxValue)).Max());
    }

    private static string PlaceOf(string folder) => AgentFiles.Hash(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)).ToUpperInvariant());

    /// <summary>An address without what does not tell repositories apart: a login, ".git" and a slash at the end.</summary>
    private static string Address(string origin)
    {
        var address = origin.TrimEnd('/');
        address = address.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? address[..^4] : address;
        var host = address.IndexOf("://", StringComparison.Ordinal) is >= 0 and var scheme ? scheme + 3 : 0;
        var login = address.IndexOf('@', host);
        return host > 0 && login >= 0 && address.IndexOf('/', host) is var path && (path < 0 || login < path) ? address[..host] + address[(login + 1)..] : address;
    }

    private static string StampOf(string file)
    {
        var info = new FileInfo(file);
        return info.Exists ? $"{info.Length}|{info.LastWriteTimeUtc.Ticks};" : "-;";
    }
}
