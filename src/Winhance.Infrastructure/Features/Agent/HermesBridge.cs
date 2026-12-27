using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Board;
using Winhance.Infrastructure.Features.Agent.Repairs;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Reads HermesProof's folder inside a pinned project (see <see cref="IHermesBridge"/>, WF-29): its tasks, locks and the
/// end of its evidence ledger, and for the board everything it says about who does what. Only small files directly in that
/// folder are read, never through a link, and nothing is ever written there. What its texts say is shown, not obeyed.
/// </summary>
public sealed partial class HermesBridge(IVolumeIdentityService volumes, IEvidenceStore evidence, Func<DateTime>? clock = null) : IHermesBridge
{
    public const string FolderName = ".hermes3d_orchestrator";

    /// <summary>The version of <see cref="EvidenceExchange"/> this program writes.</summary>
    public const int SchemaVersion = 1;

    /// <summary>The version of a task's file this program knows. HermesProof does not touch one of another version either.</summary>
    private const double TaskVersion = 1;

    private const int LedgerTail = 256 * 1024;
    private const int MaxEntries = 50;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <inheritdoc/>
    public HermesState Read(string projectId) => Open(projectId, folder =>
    {
        var files = new HermesFiles(folder, HermesFiles.Queue.Append(HermesFiles.Tasks).Append(HermesFiles.Done).Append(HermesFiles.Locks));
        var locks = Locks(files).Select(l => l.Lock).ToList();
        var tasks = Tasks(files, HermesFiles.Queue.Append(HermesFiles.Done)).Select(t => t.Task).ToList();
        var problems = files.Problems.ToList();
        var (entries, linked) = Ledger(Path.Combine(folder, "evidence", "ledger.ndjson"), problems);
        return new HermesState(true, problems.FirstOrDefault()) { Tasks = tasks, Locks = locks, Evidence = entries, LedgerLinked = linked };
    });

    /// <summary>Only who has locked what: whether that is certain does not depend on the tasks beside it.</summary>
    private HermesState ReadLocks(string projectId) => Open(projectId, folder =>
    {
        var files = new HermesFiles(folder, new[] { HermesFiles.Locks });
        var locks = Locks(files).Select(l => l.Lock).ToList();
        return new HermesState(true, files.Problems.FirstOrDefault()) { Locks = locks };
    });

    private HermesState Open(string projectId, Func<string, HermesState> read)
    {
        if (volumes.Locate(projectId) is not { State: ProjectState.Ready, Path: { } project })
        {
            return new HermesState(false, "The project is not there now, so its coordinator cannot be asked.");
        }

        var folder = Path.Combine(project, FolderName);
        return !Directory.Exists(folder) ? new HermesState(false, null)
            : HermesFiles.IsLink(folder) ? new HermesState(true, LinkedFolder)
            : read(folder);
    }

    private const string LinkedFolder = "HermesProof's folder is a link to another place, so it is not read.";

    /// <inheritdoc/>
    public string? WhyNotEditable(string projectId, string relativePath, string? agent)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        var state = ReadLocks(projectId);
        if (!state.Present)
        {
            return state.Problem ?? "No coordinator holds locks for this project. Propose the change; the user decides in Winhance-FS.";
        }

        if (state.Problem != null)
        {
            return $"HermesProof's locks are not certain ({state.Problem})";
        }

        var path = relativePath.Replace('\\', '/');
        if (!IsPlain(path) || volumes.Locate(projectId)?.Path is not { } root || EvidenceChecks.Inside(root, "file:" + path) == null)
        {
            return "That is not a plain place in the project, so no lock can speak for it. Give the path from the project's folder, without '..', a drive, a shortened name or a link in it.";
        }

        // Every lock on it, above it or below it counts, not only the agent's own.
        var live = state.Locks.Where(l => !l.HasRunOut(_clock())).Select(l => (Lock: l, File: Place(l.File))).ToList();
        if (live.FirstOrDefault(l => l.File == null && l.Lock.Owner != agent).Lock is { } odd)
        {
            return $"{OutsideText.Name(odd.Owner)} has a lock that names no plain place in the project ({OutsideText.Name(odd.File)}), so it is not certain what may be edited.";
        }

        var held = live.Where(l => l.File != null && (Covers(l.File, path) || Covers(path, l.File))).ToList();
        return held.FirstOrDefault(l => l.Lock.Owner != agent).Lock is { } other ? $"{OutsideText.Name(path)} is locked by {OutsideText.Name(other.Owner)} for {OutsideText.Name(other.TaskId)}."
            : held.Any(l => Covers(l.File!, path)) ? null
            : $"Nobody has locked {OutsideText.Name(path)} in HermesProof. Claim it there first.";
    }

    /// <inheritdoc/>
    public string? LockOn(string fullPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);
        var now = volumes.Current();
        foreach (var project in now.Projects)
        {
            // Asked before every step of a repair: only the projects the path is in are looked at on the disk.
            if (now.Volumes.FirstOrDefault(v => v.Id == project.VolumeId)?.Root is not { } drive || !VolumeRef.IsBelow(fullPath, Path.Combine(drive, project.RelativePath))
                || volumes.Locate(project.Id) is not { State: ProjectState.Ready, Path: { } root } || !VolumeRef.IsBelow(fullPath, root) || ReadLocks(project.Id) is not { Present: true } state)
            {
                continue;
            }

            if (state.Problem != null)
            {
                return $"HermesProof looks after {project.Name}, and its locks are not certain ({state.Problem})";
            }

            // A lock that names no plain place may be on this one.
            var path = Path.GetRelativePath(root, fullPath).Replace('\\', '/');
            path = path == "." ? string.Empty : path;
            if (state.Locks.FirstOrDefault(l => !l.HasRunOut(_clock()) && (Place(l.File) is not { } place || Covers(place, path) || Covers(path, place))) is { } held)
            {
                return $"{OutsideText.Name(held.Owner)} has a lock in HermesProof on {OutsideText.Name(held.File)} in {project.Name}, for {OutsideText.Name(held.TaskId)}. Wait until it is released.";
            }
        }

        return null;
    }

    private static bool Covers(string folder, string path) =>
        folder.Length == 0 || path.Equals(folder, StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a path is written in the one way that can be compared with a lock. PHYSIC~1 is a second name
    /// Windows gives a folder.</summary>
    private static bool IsPlain(string path) =>
        path.Split('/').All(p => p.Length > 0 && p is not ("." or "..") && p.AsSpan().IndexOfAny(":*?") < 0 && !p.Zip(p.Skip(1)).Any(c => c.First == '~' && char.IsAsciiDigit(c.Second)));

    /// <summary>What a lock is on, as "Assets/Physics" (empty for the whole project); null when that cannot be told.</summary>
    private static string? Place(string file)
    {
        var path = string.Join('/', file.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(p => p != "."));
        return !file.StartsWith('/') && (path.Length == 0 || IsPlain(path)) ? path : null;
    }

    /// <inheritdoc/>
    public EvidenceExchange? Exchange(string projectId)
    {
        if (volumes.Locate(projectId) is not { } at)
        {
            return null;
        }

        var receipts = evidence.Of(projectId).DistinctBy(r => r.CheckId).Take(100).Select(EvidenceStore.Reference).ToList();
        return new EvidenceExchange(SchemaVersion, projectId, RootRef(at.Project), at.Project.Marker, _clock(), Read(projectId).Tasks.Where(t => t.IsOpen).Take(100).ToList(), receipts);
    }

    internal static string RootRef(KnownProject project) => $"{project.VolumeId}:{project.RelativePath.Replace('\\', '/')}";

    /// <summary>The locks and their last heartbeat. HermesProof keeps each as a folder, <c>locks/&lt;id&gt;.lockdir/metadata.json</c>.</summary>
    private static List<(HermesLock Lock, DateTime? SeenUtc)> Locks(HermesFiles files)
    {
        var locks = new List<(HermesLock, DateTime?)>();
        foreach (var l in files.Read(HermesFiles.Locks))
        {
            if (l.GetValueOrDefault("file") is string { Length: > 0 } named && Clean(named) is var file) // as it is written: it is compared with real files
            {
                locks.Add((new HermesLock(file.Replace('\\', '/'), Word(l, "owner") ?? "unknown", Word(l, "task_id") ?? string.Empty, Time(l, "expires_utc")), Time(l, "heartbeat_utc") ?? Time(l, "acquired_utc")));
            }
            else
            {
                files.Say(HermesFiles.Locks, "A lock does not say which file it is on.");
            }
        }

        return locks.OrderBy(l => l.Item1.File, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>The tasks agents claimed directly and those of the queue. One that is in both is the one that is still open.</summary>
    private static List<BoardTask> Tasks(HermesFiles files, IEnumerable<string> queue) => files.Read(HermesFiles.Tasks).Select(t => Task(files, t, null))
        .Concat(queue.SelectMany(part => files.Read(part).Select(t => Task(files, t, part))))
        .OfType<BoardTask>().OrderBy(t => t.Task.IsOpen ? 0 : 1).ThenBy(t => t.Task.Id, StringComparer.Ordinal).DistinctBy(t => t.Task.Id).ToList();

    /// <param name="part">The queue folder it lies in, which says how it stands; null for a task claimed directly.</param>
    private static BoardTask? Task(HermesFiles files, Dictionary<string, object?> t, string? part)
    {
        if ((Word(t, "id") ?? Word(t, "task_id")) is not { } id)
        {
            files.Say(part ?? HermesFiles.Tasks, "A task has no id.");
            return null;
        }

        if (t.GetValueOrDefault("task_schema_version") is { } version && version is not TaskVersion)
        {
            files.Say(part ?? HermesFiles.Tasks, $"{OutsideText.Name(id)} is in a format this version of Winhance-FS does not know, so it is not shown.");
            return null;
        }

        var state = State(t, "status") ?? part?[(HermesFiles.Tasks.Length + 1)..] ?? (Word(t, "done_utc") != null ? "done" : Word(t, "claimed_by") != null ? "claimed" : "pending");
        var data = t.GetValueOrDefault("data") as Dictionary<string, object?>;
        var needs = t.GetValueOrDefault("depends_on") ?? t.GetValueOrDefault("dependencies") ?? data?.GetValueOrDefault("depends_on") ?? data?.GetValueOrDefault("dependencies");
        var task = new HermesTask(id, Word(t, "title") ?? string.Empty, Word(t, "owner") ?? Word(t, "claimed_by") ?? string.Empty, state, Words(needs).Select(OutsideText.Line).ToList());
        var seen = Time(t, "released_utc") ?? Time(t, "done_utc") ?? Time(t, "heartbeat_utc") ?? Time(t, "claimed_utc");
        var minutes = t.GetValueOrDefault("ttl_minutes") is double ttl and >= 1 and <= 10080 ? ttl : 120;
        return new BoardTask(task)
        {
            BlockedReason = state == "blocked" ? Word(t, "blocked_reason") ?? string.Empty : string.Empty,
            SeenUtc = seen,

            // A claim of the queue runs out as HermesProof counts it; a task claimed directly never does.
            ExpiresUtc = part != null && state == "claimed" ? seen?.AddMinutes(minutes) : null,
        };
    }

    /// <summary>The newest entries of the ledger, newest first, and whether each names the hash of the one before.</summary>
    private static (List<HermesEvidence> Entries, bool Linked) Ledger(string file, List<string> problems)
    {
        var entries = new List<HermesEvidence>();
        if (!File.Exists(file) || HermesFiles.IsLink(Path.GetDirectoryName(file)!) || HermesFiles.IsLink(file))
        {
            return (entries, false);
        }

        byte[]? tail;
        try
        {
            tail = HermesFiles.Bytes(file, LedgerTail, tail: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add("Its evidence ledger cannot be read.");
            return (entries, false);
        }

        var linked = true;
        string? before = null;
        var lines = Encoding.UTF8.GetString(tail ?? Array.Empty<byte>()).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines.Skip(tail?.Length == LedgerTail ? 1 : 0))
        {
            if (HermesJson.Parse(Encoding.UTF8.GetBytes(line)) is not { } entry || Word(entry, "id") is not { } id)
            {
                linked = false; // a damaged line breaks the chain
                before = null;
                continue;
            }

            var hash = Word(entry, "entry_hash") ?? string.Empty;
            linked &= before == null || Word(entry, "prev_hash") == before;
            before = hash;
            entries.Add(new HermesEvidence(id, Word(entry, "kind") ?? string.Empty, Word(entry, "task_id") ?? string.Empty, Word(entry, "summary") ?? string.Empty, Time(entry, "ts_utc"), hash));
        }

        entries.Reverse();
        return (entries.Take(MaxEntries).ToList(), linked && entries.Count > 0);
    }

    internal static string? Word(IReadOnlyDictionary<string, object?> o, string name) => o.GetValueOrDefault(name) is string { Length: > 0 } s ? OutsideText.Line(Clean(s)) : null;

    /// <summary>How something stands, which is one word. A sentence there would read as Winhance's own ruling.</summary>
    private static string? State(IReadOnlyDictionary<string, object?> o, string name) =>
        Word(o, name) is { Length: <= 40 } word && word.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? word : null;

    /// <summary>A time; null when there is none, or one that no agent can have written (counting on from year 9999 fails).</summary>
    internal static DateTime? Time(IReadOnlyDictionary<string, object?> o, string name) =>
        DateTimeOffset.TryParse(Word(o, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at.Year is >= 2000 and < 3000 ? at.UtcDateTime : null;

    private static List<string> Words(object? list) => (list as List<object?>)?.OfType<string>().Where(s => s.Length > 0).Take(50).Select(Clean).ToList() ?? new List<string>();

    /// <summary>One line of at most 300 characters.</summary>
    private static string Clean(string text) => new(text.Take(300).Select((c, i) => char.IsControl(c) ? ' ' : IsHalf(text, i) ? '\uFFFD' : c).ToArray());

    /// <summary>Whether a character is one half of a pair whose other half is missing or cut off.</summary>
    private static bool IsHalf(string text, int at) =>
        char.IsHighSurrogate(text[at]) ? at + 1 >= Math.Min(text.Length, 300) || !char.IsLowSurrogate(text[at + 1])
        : char.IsLowSurrogate(text[at]) && (at == 0 || !char.IsHighSurrogate(text[at - 1]));
}
