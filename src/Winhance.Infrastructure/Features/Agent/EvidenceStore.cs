using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Receipts as one JSON file each, in a folder per project (see <see cref="IEvidenceStore"/>).</summary>
/// <param name="jobs">Tells whether a check that was started is still running; without it nothing is joined.</param>
/// <param name="volumes">Tells whether the project is still there; without it that is not asked.</param>
public sealed class EvidenceStore(string? folder = null, IAgentJobs? jobs = null, IVolumeIdentityService? volumes = null) : IEvidenceStore
{
    /// <summary>How many receipts are kept for each check of a project.</summary>
    public const int KeepPerCheck = 20;

    private readonly string _folder = folder ?? AgentFiles.Folder("evidence");
    private readonly object _sync = new();
    private Known _known = new(string.Empty);

    public void Record(EvidenceReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!AgentFiles.IsId(receipt.Id, "rcp-") || !AgentFiles.IsId(receipt.ProjectId, "prj-"))
        {
            throw new ArgumentException("Not a receipt of a pinned project.", nameof(receipt));
        }

        AgentFiles.Write(FileOf(receipt), receipt);
        lock (_sync)
        {
            _known.Files.Remove(receipt.Id + ".json"); // written twice within one tick of the clock, it would look the same
        }

        foreach (var old in Of(receipt.ProjectId).Where(r => r.CheckId == receipt.CheckId).Skip(KeepPerCheck))
        {
            AgentFiles.Clear(FileOf(old));
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<EvidenceReceipt> Of(string projectId)
    {
        if (!AgentFiles.IsId(projectId, "prj-"))
        {
            return Array.Empty<EvidenceReceipt>();
        }

        // Asked several times for every check, and a receipt can name thousands of files: each is read once, and they are
        // only looked at again when one was added or replaced.
        lock (_sync)
        {
            var before = _known.ProjectId == projectId ? _known : new Known(projectId);
            var settled = AgentFiles.SettledUtc(Path.Combine(_folder, projectId));
            if (settled != null && settled == before.SettledUtc)
            {
                return before.Newest;
            }

            var now = new Known(projectId) { Inputs = before.Inputs };
            var files = Files(Path.Combine(_folder, projectId)).ToLookup(f => before.Files.TryGetValue(f.Name, out var kept) && kept.WrittenUtc == f.WrittenUtc && kept.Length == f.Length);
            foreach (var (name, _, _) in files[true])
            {
                now.Files[name] = before.Files[name];
            }

            // Several at a time: a project looked at for the first time can have thousands.
            foreach (var ((name, written, length), read) in files[false].AsParallel().Select(f => (f, AgentFiles.Read<EvidenceReceipt>(Path.Combine(_folder, projectId, f.Name)))))
            {
                if (read is { Inputs: not null } receipt && receipt.ProjectId == projectId && AgentFiles.IsId(receipt.Id, "rcp-"))
                {
                    now.Files[name] = (written, length, receipt with { Inputs = receipt.Inputs.Select(now.Shared).ToList() });
                }
                else
                {
                    settled = null; // a virus scanner may hold it for a moment, so it is tried again
                }
            }

            now.SettledUtc = settled;
            now.Newest = now.Files.Values.Select(f => f.Receipt).OrderByDescending(r => r.EndedUtc).ToList();
            _known = now;
            return now.Newest;
        }
    }

    /// <summary>Remembers which job runs a check, and on what, so that the same check is joined and not run twice.</summary>
    public void Begin(string projectId, string checkId, IReadOnlyList<EvidenceInput> inputs, string jobId) =>
        AgentFiles.Write(RunFile(projectId, checkId), new EvidenceRunning(jobId, inputs));

    /// <summary>The job that runs a check now, and on what; null when none does.</summary>
    public EvidenceRunning? Running(string projectId, string checkId) =>
        AgentFiles.IsId(projectId, "prj-") && AgentFiles.Read<EvidenceRunning>(RunFile(projectId, checkId)) is { JobId: not null, Inputs: not null } run
        && jobs?.Status(run.JobId)?.State is AgentJobState.Queued or AgentJobState.Running
            ? run
            : null;

    /// <inheritdoc/>
    public EvidenceDecision Look(string projectId, string checkId, IReadOnlyList<EvidenceInput> now)
    {
        ArgumentNullException.ThrowIfNull(now);
        var last = Of(projectId).FirstOrDefault(r => r.CheckId == checkId);

        // What cannot be seen cannot be confirmed. The receipt stays: the same contents may come back with the drive.
        if (volumes?.Locate(projectId) is { State: not ProjectState.Ready } at)
        {
            return new EvidenceDecision("invalidate", last, new[] { "source" }, Array.Empty<string>()) { Reasons = new[] { at.Problem ?? "The project is not there now." } };
        }

        var current = now.GroupBy(i => i.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Fingerprint, StringComparer.Ordinal);
        if (Running(projectId, checkId) is { } run)
        {
            var (runChanged, runMissing) = Compare(run.Inputs, current);
            if (runChanged.Count + runMissing.Count == 0)
            {
                return new EvidenceDecision("join", last, Array.Empty<string>(), Array.Empty<string>()) { JobId = run.JobId, Reasons = new[] { "The same check is running on the same contents now." } };
            }
        }

        if (last == null)
        {
            return new EvidenceDecision("rerun_affected", null, Array.Empty<string>(), Array.Empty<string>()) { Reasons = new[] { "This check has no result yet." } };
        }

        var (changed, missing) = Compare(last.Inputs, current);
        var reasons = new List<string>();
        if (last.Outcome == EvidenceOutcome.Partial)
        {
            reasons.Add("Its last run was not complete.");
        }
        else if (last.Outcome == EvidenceOutcome.Failed)
        {
            reasons.Add(changed.Count + missing.Count == 0 ? "It failed, and nothing it depends on has changed since." : "It failed last time.");
        }

        if (last.Inputs.Count == 0)
        {
            reasons.Add("Its result does not say what it depended on.");
        }

        if (changed.Count > 0)
        {
            reasons.Add($"Changed since: {Names(changed)}.");
        }

        if (missing.Count > 0)
        {
            reasons.Add($"Cannot be told now: {Names(missing)}.");
        }

        return reasons.Count == 0
            ? new EvidenceDecision("reuse", last, changed, missing) { Reasons = new[] { "It passed, and nothing it depends on has changed since." } }
            : new EvidenceDecision("rerun_affected", last, changed, missing) { Reasons = reasons };
    }

    /// <summary>SHA-256 over a receipt, so that another program can name exactly this one.</summary>
    public static string Digest(EvidenceReceipt receipt) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(receipt, AgentFiles.Json))).ToLowerInvariant();

    internal static EvidenceRef Reference(EvidenceReceipt receipt) => new(receipt.Id, receipt.CheckId, receipt.Outcome, receipt.EndedUtc, Digest(receipt));

    /// <summary>The first few inputs, for a sentence.</summary>
    internal static string Names(IReadOnlyList<string> names) =>
        string.Join(", ", names.Take(3).Select(Plain)) + (names.Count > 3 ? $" and {names.Count - 3} more" : string.Empty);

    private static string Plain(string name) => name switch
    {
        "graph" or "graph:all" => "which files it uses",
        "crashes" => "the app's crash records",
        "tools" => "which tools the project asks for",
        "policy" => "the rules Winhance judges by",
        _ when name.StartsWith("file:", StringComparison.Ordinal) || name.StartsWith("folder:", StringComparison.Ordinal) => name[(name.IndexOf(':', StringComparison.Ordinal) + 1)..],
        _ => name,
    };

    private static (List<string> Changed, List<string> Missing) Compare(IReadOnlyList<EvidenceInput> then, Dictionary<string, string> now) =>
        (then.Where(i => now.TryGetValue(i.Name, out var f) && f != i.Fingerprint).Select(i => i.Name).ToList(),
         then.Where(i => !now.ContainsKey(i.Name)).Select(i => i.Name).ToList());

    /// <summary>The receipts in a folder as its list has them, without opening one.</summary>
    private static IEnumerable<(string Name, DateTime WrittenUtc, long Length)> Files(string folder) => !Directory.Exists(folder)
        ? Array.Empty<(string, DateTime, long)>()
        : new FileSystemEnumerable<(string, DateTime, long)>(folder, (ref FileSystemEntry e) => (e.FileName.ToString(), e.LastWriteTimeUtc.UtcDateTime, e.Length))
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory && e.FileName.StartsWith("rcp-", StringComparison.Ordinal) && e.FileName.EndsWith(".json", StringComparison.Ordinal),
        };

    private string FileOf(EvidenceReceipt receipt) => Path.Combine(_folder, receipt.ProjectId, receipt.Id + ".json");

    private string RunFile(string projectId, string checkId) => Path.Combine(_folder, projectId, "run-" + AgentFiles.Hash(checkId) + ".json");

    /// <summary>The receipts of the project that was asked for last, as their files were.</summary>
    private sealed class Known(string projectId)
    {
        public string ProjectId { get; } = projectId;

        public Dictionary<string, (DateTime WrittenUtc, long Length, EvidenceReceipt Receipt)> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<EvidenceReceipt> Newest { get; set; } = Array.Empty<EvidenceReceipt>();

        /// <summary>Gets when their folder last changed (see <see cref="AgentFiles.SettledUtc"/>).</summary>
        public DateTime? SettledUtc { get; set; }

        public HashSet<EvidenceInput> Inputs { get; init; } = new();

        /// <summary>Twenty receipts of a check name mostly the same files with the same contents; those are held once.</summary>
        public EvidenceInput Shared(EvidenceInput input)
        {
            if (Inputs.TryGetValue(input, out var same))
            {
                return same;
            }

            Inputs.Add(input);
            return input;
        }
    }
}
