using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Repairs;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Reads HermesProof's folder inside a pinned project (see <see cref="IHermesBridge"/>, WF-29): its tasks, locks and the
/// end of its evidence ledger. Only small files directly in that folder are read, never through a link, and nothing is
/// ever written there. What its texts say is shown, not obeyed.
/// </summary>
public sealed class HermesBridge(IVolumeIdentityService volumes, IEvidenceStore evidence, Func<DateTime>? clock = null) : IHermesBridge
{
    public const string FolderName = ".hermes3d_orchestrator";

    /// <summary>The version of <see cref="EvidenceExchange"/> this program writes.</summary>
    public const int SchemaVersion = 1;

    private const int MaxFiles = 500;
    private const int MaxFile = 256 * 1024;
    private const int MaxEntries = 50;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <inheritdoc/>
    public HermesState Read(string projectId)
    {
        if (volumes.Locate(projectId) is not { State: ProjectState.Ready, Path: { } project })
        {
            return new HermesState(false, "The project is not there now, so its coordinator cannot be asked.");
        }

        var folder = Path.Combine(project, FolderName);
        if (!Directory.Exists(folder))
        {
            return new HermesState(false, null);
        }

        if (IsLink(folder))
        {
            return new HermesState(true, "HermesProof's folder is a link to another place, so it is not read.");
        }

        var problems = new List<string>();
        var tasks = Files(folder, "tasks", problems).Select(f => Task(Parse(f, problems), null))
            .Concat(new[] { "pending", "claimed", "blocked", "done" }.SelectMany(s => Files(folder, Path.Combine("tasks", s), problems).Select(f => Task(Parse(f, problems), s))))
            .OfType<HermesTask>().DistinctBy(t => t.Id).ToList();
        var locks = Files(folder, "locks", problems).Select(f => Parse(f, problems))
            .Select(l => l != null && Word(l, "file") is { } file ? new HermesLock(file.Replace('\\', '/'), Word(l, "owner") ?? "unknown", Word(l, "task_id") ?? string.Empty, Time(l, "expires_utc")) : null)
            .OfType<HermesLock>().ToList();
        var (entries, linked) = Ledger(Path.Combine(folder, "evidence", "ledger.ndjson"), problems);
        return new HermesState(true, problems.Count == 0 ? null : problems[0]) { Tasks = tasks, Locks = locks, Evidence = entries, LedgerLinked = linked };
    }

    /// <inheritdoc/>
    public string? WhyNotEditable(string projectId, string relativePath, string? agent)
    {
        ArgumentException.ThrowIfNullOrEmpty(relativePath);
        var state = Read(projectId);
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
        var live = state.Locks.Where(l => l.ExpiresUtc == null || l.ExpiresUtc > _clock()).Select(l => (Lock: l, File: Place(l.File))).ToList();
        if (live.FirstOrDefault(l => l.File == null && l.Lock.Owner != agent).Lock is { } odd)
        {
            return $"{odd.Owner} has a lock that names no plain place in the project ({odd.File}), so it is not certain what may be edited.";
        }

        var held = live.Where(l => l.File != null && (Covers(l.File, path) || Covers(path, l.File))).ToList();
        return held.FirstOrDefault(l => l.Lock.Owner != agent).Lock is { } other ? $"{path} is locked by {other.Owner} for {other.TaskId}."
            : held.Any(l => Covers(l.File!, path)) ? null
            : $"Nobody has locked {path} in HermesProof. Claim it there first.";
    }

    /// <inheritdoc/>
    public string? LockOn(string fullPath)
    {
        ArgumentException.ThrowIfNullOrEmpty(fullPath);
        foreach (var project in volumes.Current().Projects)
        {
            if (volumes.Locate(project.Id) is not { State: ProjectState.Ready, Path: { } root } || !VolumeRef.IsBelow(fullPath, root) || Read(project.Id) is not { Present: true } state)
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
            if (state.Locks.FirstOrDefault(l => (l.ExpiresUtc == null || l.ExpiresUtc > _clock()) && (Place(l.File) is not { } place || Covers(place, path) || Covers(path, place))) is { } held)
            {
                return $"{held.Owner} has a lock in HermesProof on {held.File} in {project.Name}, for {held.TaskId}. Wait until it is released.";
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

    /// <param name="folder">The queue folder it lies in, which says how it stands when the task itself does not.</param>
    private static HermesTask? Task(JsonObject? t, string? folder)
    {
        var id = t == null ? null : Word(t, "id") ?? Word(t, "task_id");
        if (id == null)
        {
            return null;
        }

        var state = Word(t!, "status") ?? folder ?? (t!["done_utc"] != null ? "done" : Word(t, "claimed_by") != null ? "claimed" : "pending");
        var needs = (t!["depends_on"] ?? t["dependencies"] ?? (t["data"] as JsonObject)?["depends_on"] ?? (t["data"] as JsonObject)?["dependencies"]) as JsonArray;
        return new HermesTask(id, Word(t, "title") ?? string.Empty, Word(t, "owner") ?? Word(t, "claimed_by") ?? string.Empty, state,
            needs?.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? Clean(s) : null).OfType<string>().Take(50).ToList() ?? new List<string>());
    }

    /// <summary>The newest entries of the ledger, newest first, and whether each names the hash of the one before.</summary>
    private static (List<HermesEvidence> Entries, bool Linked) Ledger(string file, List<string> problems)
    {
        var entries = new List<HermesEvidence>();
        if (!File.Exists(file) || IsLink(Path.GetDirectoryName(file)!) || IsLink(file))
        {
            return (entries, false);
        }

        string text;
        bool whole;
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            whole = stream.Length <= MaxFile;
            stream.Position = Math.Max(0, stream.Length - MaxFile);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add("Its evidence ledger cannot be read.");
            return (entries, false);
        }

        var linked = true;
        string? before = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(whole ? 0 : 1))
        {
            if (ParseText(line) is not { } entry || Word(entry, "id") is not { } id)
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

    private static IEnumerable<string> Files(string folder, string name, List<string> problems)
    {
        var at = Path.Combine(folder, name);
        try
        {
            if (!Directory.Exists(at))
            {
                return Array.Empty<string>();
            }

            if (IsLink(at))
            {
                problems.Add($"Its {name} are behind a link to another place, so they are not read.");
                return Array.Empty<string>();
            }

            var files = Directory.EnumerateFiles(at, "*.json").Take(MaxFiles + 1).ToList();
            if (files.Count > MaxFiles)
            {
                problems.Add($"It has more than {MaxFiles} {name}; the rest is not read.");
            }

            return files.Take(MaxFiles);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            problems.Add($"Its {name} cannot be read.");
            return Array.Empty<string>();
        }
    }

    private static JsonObject? Parse(string file, List<string> problems)
    {
        try
        {
            var info = new FileInfo(file);
            if (info.Length <= MaxFile && !info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                if (ParseText(reader.ReadToEnd()) is { } o)
                {
                    return o;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Said below.
        }

        problems.Add($"{Path.GetFileName(file)} cannot be read.");
        return null;
    }

    private static JsonObject? ParseText(string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Word(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? Clean(s) : null;

    private static DateTime? Time(JsonObject o, string name) =>
        DateTimeOffset.TryParse(Word(o, name), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at.UtcDateTime : null;

    /// <summary>One line of at most 300 characters.</summary>
    private static string Clean(string text) => new(text.Take(300).Select(c => char.IsControl(c) ? ' ' : c).ToArray());

    private static bool IsLink(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true; // what cannot be looked at is not followed
        }
    }
}
