using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>
/// Adds up a plan while its files go by. What it keeps in memory is bounded: one line per reason, the ids of files with
/// several names, the largest candidates, and one line per folder that is summed up as a whole (written to the ledger in
/// between when there are many).
/// </summary>
internal sealed class StorageTally(StorageGoal goal, Action<StorageOmission> ledger)
{
    public const int MaxReasons = 400;
    public const int MaxUnits = 20_000;
    public const int MaxCandidates = 1_000;
    public const int MaxExamples = 5;
    public const int MaxProblems = 50;

    private readonly Dictionary<(StorageClass, string), Sum> _reasons = new();
    private readonly Dictionary<string, UnitSum> _units = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<StoredFileId> _several = new();
    private readonly PriorityQueue<StorageCandidate, long> _candidates = new();
    private readonly List<StorageProblem> _problems = new();
    private readonly Dictionary<Bucket, long> _buckets = new();
    private StorageTotals _totals = new();

    private enum Bucket
    {
        Protected,
        Likely,
        Verified,
        RecycleBin,
    }

    public long Folders { get; set; }

    public long Files => _totals.Files;

    public long OmittedFiles { get; private set; }

    public long OmittedBytes { get; private set; }

    public long OmissionLines { get; private set; }

    public long IncludedFiles { get; private set; }

    public long DestinationBytes { get; private set; }

    public long ProblemCount { get; private set; }

    public long CandidatesNotListed { get; private set; }

    public IReadOnlyList<StorageProblem> Problems => _problems;

    /// <summary>Counts a file once, whatever names it has, and says what it adds.</summary>
    public long Count(StoredFile file, bool onlineOnly)
    {
        var again = file.Links > 1 && file.Id is { } id && !_several.Add(id);
        var adds = again ? 0 : file.Allocated;
        var thin = !again && !onlineOnly && file.Allocated < file.Length;
        _totals = _totals with
        {
            Files = _totals.Files + 1,
            LogicalBytes = _totals.LogicalBytes + file.Length,
            AllocatedBytes = _totals.AllocatedBytes + adds,
            ExtraNames = _totals.ExtraNames + (again ? 1 : 0),
            ExtraNameBytes = _totals.ExtraNameBytes + (again ? file.Allocated : 0),
            ThinFiles = _totals.ThinFiles + (thin ? 1 : 0),
            ThinBytes = _totals.ThinBytes + (thin ? file.Length - file.Allocated : 0),
            OnlineOnlyFiles = _totals.OnlineOnlyFiles + (onlineOnly ? 1 : 0),
            OnlineOnlyLength = _totals.OnlineOnlyLength + (onlineOnly ? file.Length : 0),
            StreamFiles = _totals.StreamFiles + (file.HasOwnStreams ? 1 : 0),
        };
        return adds;
    }

    /// <summary>Puts a counted file into its class, and into the ledger when the goal leaves it out.</summary>
    /// <param name="unit">The folder it is summed up with, if any.</param>
    public void Place(string path, StoredFile file, long bytes, Verdict verdict, string? unit = null)
    {
        var omitted = Omits(verdict);
        if (unit != null)
        {
            Unit(unit, verdict).Add(omitted || goal == StorageGoal.Inspect, bytes, file);
        }

        if (goal == StorageGoal.Inspect && file.Links > 1 && verdict.Class is StorageClass.Generated or StorageClass.Redistributable or StorageClass.VerifiedElsewhere)
        {
            verdict = new Verdict(StorageClass.Protected, "files with several names (hard links); removing one name frees nothing");
        }

        Add(verdict, path, 1, bytes);

        if (!omitted)
        {
            IncludedFiles++;
            DestinationBytes += file.Length + file.StreamLength;
            return;
        }

        OmittedFiles++;
        OmittedBytes += bytes;
        if (unit == null)
        {
            Write(new StorageOmission(path, 1, bytes, verdict.Class, verdict.Reason));
        }
    }

    /// <summary>A file that stays although the folder it is in is summed up as rebuilt.</summary>
    public void PlaceKept(string path, StoredFile file, long bytes, Verdict verdict, FolderFacts rebuilt)
    {
        Unit(rebuilt.Unit!, rebuilt.Rebuilt!.Value).Kept++;
        Place(path, file, bytes, verdict);
    }

    /// <summary>Files found to be something else after all (an exact copy, for one).</summary>
    public void Move(Verdict from, Verdict to, string path, long bytes, bool verified)
    {
        Add(from, null, -1, -bytes);
        _reasons.GetValueOrDefault((from.Class, from.Reason))?.Examples.RemoveAll(e => e.Path == path);
        Add(to, path, 1, bytes, verified ? Bucket.Verified : null);
    }

    public void Link(string path)
    {
        _totals = _totals with { LinksNotFollowed = _totals.LinksNotFollowed + 1 };
        Write(new StorageOmission(path, 0, 0, StorageClass.Unknown, "a link or mounted drive; it was not followed"));
    }

    /// <summary>A folder whose files are listed only by the cloud; opening it would ask the cloud.</summary>
    public void CloudFolder(string path) => Write(new StorageOmission(path, 0, 0, StorageClass.Unknown, "a folder kept only in the cloud; it was not opened"));

    public void Problem(string path, string reason, FolderFacts at)
    {
        ProblemCount++;
        if ((at.Rebuilt != null ? at : at.Around) is { Rebuilt: { } rebuilt } unit)
        {
            Unit(unit.Unit!, rebuilt).Unread++;
        }

        if (_problems.Count < MaxProblems)
        {
            _problems.Add(new StorageProblem(path, reason));
        }

        Write(new StorageOmission(path, 0, 0, StorageClass.Unknown, "could not be read: " + reason));
    }

    /// <summary>Keeps the largest candidates.</summary>
    public void Offer(StorageCandidate candidate)
    {
        _candidates.Enqueue(candidate, candidate.Bytes);
        if (_candidates.Count > MaxCandidates)
        {
            _candidates.Dequeue();
            CandidatesNotListed++;
        }
    }

    /// <summary>Ends the folders that are summed up. Call once, after the last file.</summary>
    public void Finish() => Flush(null);

    public StorageTotals Totals() => _totals with
    {
        Folders = Folders,
        ProtectedBytes = _buckets.GetValueOrDefault(Bucket.Protected),
        LikelyBytes = _buckets.GetValueOrDefault(Bucket.Likely),
        VerifiedBytes = _buckets.GetValueOrDefault(Bucket.Verified),
        RecycleBinBytes = _buckets.GetValueOrDefault(Bucket.RecycleBin),
    };

    public IReadOnlyList<StorageReason> Reasons() => _reasons
        .Where(r => r.Value.Files > 0)
        .OrderByDescending(r => r.Value.Bytes).ThenByDescending(r => r.Value.Files).ThenBy(r => r.Key.Item2, StringComparer.Ordinal)
        .Select(r => new StorageReason(r.Key.Item1, r.Key.Item2, r.Value.Files, r.Value.Bytes, r.Value.Examples.OrderByDescending(e => e.Bytes).Select(e => e.Path).ToList()))
        .ToList();

    public IReadOnlyList<StorageCandidate> Candidates() => _candidates.UnorderedItems.Select(c => c.Element)
        .OrderByDescending(c => c.IsVerified).ThenByDescending(c => c.Bytes).ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
        .Select((c, i) => c with { Number = i + 1 })
        .ToList();

    /// <summary>Which number a judgement counts towards. For a move, whatever can be moved comes free once the copy at the
    /// other end is verified.</summary>
    private Bucket Of(Verdict verdict) => verdict.Class switch
    {
        StorageClass.RecycleBin => Bucket.RecycleBin,
        StorageClass.System => Bucket.Protected,
        StorageClass.VerifiedElsewhere => goal == StorageGoal.Inspect ? Bucket.Likely : Bucket.Verified,
        StorageClass.Generated or StorageClass.Redistributable => Bucket.Likely,
        _ => goal == StorageGoal.Relocate && !verdict.Stays && !verdict.OnlineOnly ? Bucket.Likely : Bucket.Protected,
    };

    /// <summary>Whether the goal leaves a file out. Only what is known to be made or had again is; never an unknown file.</summary>
    private bool Omits(Verdict verdict) => goal switch
    {
        StorageGoal.Inspect => false,
        StorageGoal.Relocate => verdict.OnlineOnly || verdict.Stays || verdict.Class is StorageClass.RecycleBin or StorageClass.System or StorageClass.Generated,
        _ => verdict.OnlineOnly || verdict.Class is StorageClass.RecycleBin or StorageClass.System or StorageClass.Generated or StorageClass.Redistributable or StorageClass.VerifiedElsewhere,
    };

    private void Add(Verdict verdict, string? example, long files, long bytes, Bucket? into = null)
    {
        var bucket = into ?? Of(verdict);
        _buckets[bucket] = _buckets.GetValueOrDefault(bucket) + bytes;
        var key = (verdict.Class, verdict.Reason);
        if (!_reasons.TryGetValue(key, out var sum))
        {
            if (_reasons.Count >= MaxReasons)
            {
                key = (verdict.Class, "other reasons");
            }

            if (!_reasons.TryGetValue(key, out sum))
            {
                _reasons[key] = sum = new Sum();
            }
        }

        sum.Files += files;
        sum.Bytes += bytes;
        if (example != null && !verdict.Private)
        {
            sum.Example(example, bytes);
        }
    }

    private UnitSum Unit(string folder, Verdict verdict)
    {
        if (!_units.TryGetValue(folder, out var sum))
        {
            if (_units.Count >= MaxUnits)
            {
                Flush(folder);
            }

            _units[folder] = sum = new UnitSum(verdict);
        }

        return sum;
    }

    /// <summary>Folders are walked one whole tree after the other, so every folder is finished but the present one and those
    /// around it.</summary>
    private void Flush(string? present)
    {
        foreach (var (folder, sum) in _units.Where(u => present?.StartsWith(u.Key + "\\", StringComparison.OrdinalIgnoreCase) != true).ToList())
        {
            _units.Remove(folder);
            if (goal != StorageGoal.Inspect)
            {
                if (sum.Files > 0)
                {
                    Write(new StorageOmission(folder, sum.Files, sum.Bytes, sum.Verdict.Class, sum.Verdict.Reason, sum.Kept));
                }
            }
            else if (sum.Verdict.Class == StorageClass.Generated && sum.Frees > 0)
            {
                Offer(new StorageCandidate(0, StorageCandidateKind.Rebuildable, Path.GetFileName(folder) + " in " + Path.GetFileName(Path.GetDirectoryName(folder)), new[] { new StorageCandidateItem(folder, true, sum.Files, sum.Length, null, default) }, sum.Frees, "Only if you can build it again: " + sum.Verdict.Reason + ".")
                {
                    Blocked = sum.Kept > 0 ? $"{sum.Kept} {(sum.Kept == 1 ? "file" : "files")} inside may be your own work. Move {(sum.Kept == 1 ? "it" : "them")} out first."
                        : sum.Unread > 0 ? "Part of it could not be read, so it may hold more than what a tool made." : null,
                });
            }
        }
    }

    private void Write(StorageOmission line)
    {
        OmissionLines++;
        ledger(line);
    }

    private sealed class Sum
    {
        public long Files { get; set; }

        public long Bytes { get; set; }

        public List<(string Path, long Bytes)> Examples { get; } = new();

        public void Example(string path, long bytes)
        {
            if (Examples.Count < MaxExamples)
            {
                Examples.Add((path, bytes));
                return;
            }

            var least = Examples.MinBy(e => e.Bytes);
            if (bytes > least.Bytes)
            {
                Examples.Remove(least);
                Examples.Add((path, bytes));
            }
        }
    }

    private sealed class UnitSum(Verdict verdict)
    {
        public Verdict Verdict { get; } = verdict;

        public long Files { get; private set; }

        public long Bytes { get; private set; }

        /// <summary>Gets what removing the folder gives back: nothing of files that have another name.</summary>
        public long Frees { get; private set; }

        public long Length { get; private set; }

        public long Kept { get; set; }

        public long Unread { get; set; }

        public void Add(bool counts, long bytes, StoredFile file)
        {
            if (counts)
            {
                (Files, Bytes, Frees, Length) = (Files + 1, Bytes + bytes, Frees + (file.Links == 1 ? bytes : 0), Length + file.Length);
            }
        }
    }
}
