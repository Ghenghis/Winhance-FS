using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>
/// Copies a folder, a file or a model and proves the copy (agent contract WF-23, WF-37): every file is read back from
/// the destination, and a sample is restored to this PC. Nothing is overwritten and no original is changed or removed.
/// An interruption keeps what was copied; it goes on only on the same two drives, after checking what is there.
/// </summary>
public sealed class CopyVerifiedOperation : ILongRepairOperation
{
    /// <summary>What is on the destination and noted at a time.</summary>
    public const int ChunkBytes = 16 << 20;

    private const int DiskFull = unchecked((int)0x80070070), HandleDiskFull = unchecked((int)0x80070027);

    private readonly IVolumeIdentityService _volumes;
    private readonly IFileTransferService _transfers;
    private readonly IModelRuntimes _runtimes;
    private readonly IEvidenceStore _evidence;
    private readonly RepairSeal _seal;
    private readonly ILogService? _log;
    private readonly string _folder;
    private readonly int _chunk;
    private readonly Func<string, long> _free;
    private Listed? _last;

    /// <param name="folder">Where manifests and checkpoints are (tests).</param>
    /// <param name="chunkBytes">See <see cref="ChunkBytes"/> (tests).</param>
    /// <param name="freeBytes">The free space of a drive (tests).</param>
    public CopyVerifiedOperation(IVolumeIdentityService volumes, IFileTransferService transfers, IModelRuntimes runtimes, IEvidenceStore evidence, RepairSeal seal, ILogService? log = null, string? folder = null, int chunkBytes = ChunkBytes, Func<string, long>? freeBytes = null)
    {
        (_volumes, _transfers, _runtimes, _evidence, _seal, _log) = (volumes, transfers, runtimes, evidence, seal, log);
        _folder = folder ?? CopyManifests.DefaultFolder();
        _chunk = chunkBytes;
        _free = freeBytes ?? (root => new DriveInfo(root).AvailableFreeSpace);
    }

    public event EventHandler<RepairProgress>? Progress;

    public string Name => RepairOperations.CopyVerified;

    public string Title => "Copy and check files";

    /// <summary>Gets a value indicating whether it may run without being turned on: it only adds files, and undo takes them away again.</summary>
    public bool OnByDefault => true;

    /// <summary>Gets or sets a test hook (see <see cref="FileCopier.ChunkDone"/>).</summary>
    internal Action<string, long>? ChunkDone { get; set; }

    /// <summary>Gets or sets a test hook (see <see cref="FileCopier.Written"/>).</summary>
    internal Action<SafeFileHandle>? Written { get; set; }

    public string? Check(RepairPlan plan, RepairStep step)
    {
        try
        {
            var job = Job(plan, step);
            var log = ReadLog(job);
            var goesOn = log.Folders.Count + log.Done.Count > 0 || log.Part != null;
            if (log.Invalid != null)
            {
                return log.Invalid;
            }

            // Once it began, the drives may have other letters than in its words, which the user read then.
            if (!goesOn && (!step.ReadsLike(job.Words()) || (plan.Reversible && !RecycleBinInfo.Available(job.TargetRoot))))
            {
                return RepairStep.Unlike;
            }

            if (job.LinkProblem(all: true) is { } moved)
            {
                return moved;
            }

            if (job.RuntimeProblem() is { } runs)
            {
                return runs;
            }

            if (CopyPlanner.SourceProblem(job.SourceRoot) is { } own)
            {
                return own;
            }

            if (!File.Exists(ExactPath.For(job.SourceRoot)) && !Directory.Exists(ExactPath.For(job.SourceRoot)))
            {
                return $"{job.SourceRoot} is not there any more.";
            }

            if (job.Store == null && !goesOn && (File.Exists(job.TargetRoot) || Directory.Exists(job.TargetRoot)))
            {
                return $"{job.TargetRoot} is there already. Nothing is ever overwritten.";
            }

            if (ChangeProposalRules.ProtectedDestination(job.TargetRoot) is { } why)
            {
                return $"{job.TargetRoot} is {why}.";
            }

            var (needed, free) = (CopyPlanner.RoomFor(Left(job, log).Select(i => job.Manifest.Files[i])) - Taken(job, log), _free(job.TargetVolume.Root!));
            return free >= needed ? null : $"{job.TargetVolume.DisplayName} has {CopyManifests.Size(free)} free and this needs {CopyManifests.Size(needed)}.";
        }
        catch (Exception ex) when (ex is CopyStoppedException or IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    public Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken) =>
        Task.Run(() => Stoppable(() => Copy(plan, step, cancellationToken)), CancellationToken.None);

    public Task<RepairStepResult> VerifyAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) =>
        Task.Run(() => Stoppable(() => Verify(plan, step, cancellationToken)), CancellationToken.None);

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) =>
        Task.Run(() => TakeBackAsync(plan, step, cancellationToken), CancellationToken.None);

    public RepairDetails Details(RepairPlan plan, RepairStep step)
    {
        var id = step.Data.GetValueOrDefault(CopyManifests.Manifest);
        if (Manifest(step) is not { } manifest)
        {
            return new RepairDetails(null, new[] { "The list of files is missing or was changed." });
        }

        const int most = 2000;
        var log = CopyLog.Read(LogFile(id!), _seal);
        string NameOf(int i) => manifest.Files[i].Path.Length == 0 ? Path.GetFileName(step.Target) : manifest.Files[i].Path;
        var lost = log.Done.OrderBy(d => d.Key).Where(d => d.Value.Lost != null).Select(d => (Path: NameOf(d.Key), Lost: d.Value.Lost!)).Concat(log.LostOfFolders.Select(f => (Path: f.Key.Length == 0 ? "the folder itself" : f.Key, Lost: f.Value))).ToList();
        var lines = log.Failed.OrderBy(f => f.Key).Select(f => $"Not copied: {NameOf(f.Key)}: {f.Value}")
            .Concat(log.Changed.Select(i => $"Changed since: {NameOf(i)}: the original changed or was removed after it was copied; the copy is the earlier state"))
            .Concat(lost.Select(l => $"Not kept: {l.Path}: {string.Join("; ", l.Lost)}"))
            .Concat(manifest.LeftOut.Select(l => $"Left out: {l.Path}: {l.Why}"))
            .Concat(manifest.Links.Select(l => $"Left out: {l.At[(l.At.IndexOf(':') + 1)..].Replace('/', '\\')}: a link to {l.Target}"))
            .Concat(manifest.Files.Select((f, i) => $"{NameOf(i)} ({CopyManifests.Size(f.Size)})"))
            .Take(most + 1).ToList();
        if (lines.Count > most)
        {
            lines[most] = $"... and more ({CopyManifests.Count(manifest.Files.Count, "file")} in all)";
        }

        var summary = log.Done.Count == 0 && log.Failed.Count == 0 ? null
            : $"{log.Done.Count.ToString("N0", CultureInfo.CurrentCulture)} of {CopyManifests.Count(manifest.Files.Count, "file")} copied and read back."
              + (log.Restored == null ? string.Empty : " " + log.Restored)
              + (log.Changed.Count == 0 ? string.Empty : $" {CopyManifests.Count(log.Changed.Count, "original")} changed or {(log.Changed.Count == 1 ? "was" : "were")} removed after being copied, so the copy is an earlier state; see the list.")
              + (log.Done.Count < manifest.Files.Count ? " This is not a complete copy." : manifest.LeftOut.Count + manifest.Links.Count > 0 ? " Some items were left out by plan; see the list." : string.Empty)
              + (lost.Count == 0 ? string.Empty : $" {CopyManifests.Count(lost.Count, "item")} could not keep everything; see the list.");
        return new RepairDetails(summary, lines);
    }

    /// <summary>The step's files and checkpoints, for what is offered after a copy of models.</summary>
    internal CopyJob Job(RepairPlan plan, RepairStep step) => new(plan, step, _folder, _volumes, _runtimes, Manifest(step));

    internal CopyLog ReadLog(CopyJob job) => CopyLog.Read(LogFile(job.Id), _seal);

    /// <summary>The same to add to it.</summary>
    internal CopyLog OpenLog(CopyJob job) => CopyLog.Open(LogFile(job.Id), _seal);

    private static RepairStepResult Stoppable(Func<RepairStepResult> work)
    {
        try
        {
            return work();
        }
        catch (CopyStoppedException stopped)
        {
            return RepairStepResult.Refused(stopped.Message);
        }
    }

    private static IEnumerable<int> Left(CopyJob job, CopyLog log) => Enumerable.Range(0, job.Manifest.Files.Count).Where(i => !log.Done.ContainsKey(i));

    /// <summary>What the unfinished copy of a file takes on the destination already.</summary>
    private static long Taken(CopyJob job, CopyLog log) => log.Part?.File is { } i && i < job.Manifest.Files.Count && File.Exists(job.Part(i)) ? job.Manifest.Files[i].Size : 0;

    private string LogFile(string manifest) => Path.Combine(_folder, manifest + ".log");

    /// <summary>The step's manifest. The last one is kept: the review and the run ask for the same one many times.</summary>
    private CopyManifest? Manifest(RepairStep step)
    {
        var id = step.Data.GetValueOrDefault(CopyManifests.Manifest) + "|" + step.Data.GetValueOrDefault(CopyManifests.ManifestDigest);
        if (_last is { } last && last.Key == id)
        {
            return last.Manifest;
        }

        var manifest = CopyManifests.Load(_folder, step.Data.GetValueOrDefault(CopyManifests.Manifest), step.Data.GetValueOrDefault(CopyManifests.ManifestDigest));
        if (manifest != null)
        {
            _last = new Listed(id, manifest);
        }

        return manifest;
    }

    private RepairStepResult Copy(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        var job = Job(plan, step);
        using var log = OpenLog(job);
        RequireValid(log);
        var files = job.Manifest.Files;
        var (total, done, told) = (job.Manifest.Bytes, 0L, DateTime.MinValue);
        void Tell(string name, bool always = false)
        {
            if (always || DateTime.UtcNow - told > TimeSpan.FromMilliseconds(250))
            {
                told = DateTime.UtcNow;
                Progress?.Invoke(this, new RepairProgress(plan.Id, Math.Min(done, total), total, name));
            }
        }

        var current = string.Empty;
        var copier = new FileCopier(job, log, _chunk, n =>
        {
            done += n;
            Tell(current);
        }) { ChunkDone = ChunkDone, Written = Written };

        var root = job.Manifest.Files is [{ Path.Length: 0 }] ? Path.GetDirectoryName(job.TargetRoot)! : job.TargetRoot;
        MakeFolder(job, log, root);
        foreach (var folder in job.Manifest.Folders)
        {
            MakeFolder(job, log, Path.Combine(job.TargetRoot, folder));
        }

        var left = Left(job, log).Sum(i => files[i].Size) - Taken(job, log);
        using (var room = Reserve(job, root, left))
        {
            for (var i = 0; i < files.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                current = files[i].Path.Length == 0 ? Path.GetFileName(job.TargetRoot) : files[i].Path;
                var before = done;
                if (log.Done.TryGetValue(i, out var mark))
                {
                    if (job.IsCopy(i, mark, strict: false))
                    {
                        done += files[i].Size;
                        Tell(current);
                        continue;
                    }

                    log.Add(new CopyMark("undone") { File = i }); // somebody moved or changed it since
                }

                Require(job, log);
                left -= files[i].Size;
                Shrink(room, left);
                try
                {
                    MakeFolder(job, log, Path.GetDirectoryName(Path.Combine(job.TargetRoot, files[i].Path))!);
                    copier.Copy(i, cancellationToken);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    job.RequireDrives(); // the usual reason: then the unfinished copy is kept for later
                    if (ex.HResult is DiskFull or HandleDiskFull)
                    {
                        throw new CopyStoppedException($"{job.TargetVolume.DisplayName} is full. Make room and continue.");
                    }

                    log.Add(new CopyMark("failed") { File = i, Text = ex.Message.TrimEnd('.') });
                    DeletePart(job.Part(i));
                }

                done = before + files[i].Size;
            }
        }

        foreach (var folder in job.Store != null ? Array.Empty<string>() : job.Manifest.Folders.Reverse().Append(string.Empty))
        {
            if (!Directory.Exists(job.Target(folder)))
            {
                continue; // a single file
            }

            var lost = Quietly(() => FileCopier.KeepFolder(job.Source(folder), job.Target(folder), cancellationToken)) ?? new[] { "times, attributes or extra data streams" };
            if (lost.Count > 0)
            {
                log.Add(new CopyMark("lost") { Path = folder, Lost = lost }, onDisk: false);
            }
        }

        Tell(string.Empty, always: true);
        RequireLinks(job, log);
        var undo = new Dictionary<string, string> { ["files"] = log.Done.Count.ToString(CultureInfo.InvariantCulture) };
        if (log.Failed.Count == 0)
        {
            return new RepairStepResult(true) { Undo = undo };
        }

        var first = log.Failed.OrderBy(f => f.Key).Take(3).Select(f => $"{files[f.Key].Path}: {f.Value}");
        return new RepairStepResult(false, $"{CopyManifests.Count(log.Failed.Count, "file")} of {files.Count:N0} could not be copied, so this is not a complete copy. {string.Join("; ", first)}{(log.Failed.Count > 3 ? "; and more" : string.Empty)}.") { Undo = undo };
    }

    private RepairStepResult Verify(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        var job = Job(plan, step);
        using var log = OpenLog(job);
        RequireValid(log);
        var files = job.Manifest.Files;
        var missing = Enumerable.Range(0, files.Count).Where(i => !log.Done.TryGetValue(i, out var mark) || !job.IsCopy(i, mark, strict: false)).ToList();
        if (missing.Count > 0)
        {
            foreach (var i in missing)
            {
                log.Add(new CopyMark("undone") { File = i });
            }

            return RepairStepResult.Refused($"{CopyManifests.Count(missing.Count, "file")} of the copy {(missing.Count == 1 ? "is" : "are")} missing or changed ({files[missing[0]].Path}). This is not a complete copy.");
        }

        RequireLinks(job, log);
        var started = DateTime.UtcNow;
        var (same, changed) = (new List<int>(), new List<int>());
        for (var i = 0; i < files.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (job.IsOriginal(files[i]) ? same : changed).Add(i);
        }

        if (changed.Count > 0)
        {
            job.RequireDrives(); // an original that is away has not changed
        }

        var (count, bytes) = Restore(job, Sample(files, same), changed, cancellationToken);
        log.Add(new CopyMark("restored")
        {
            Text = count == 0 ? "No file was restored as a test: there is no original left to compare it with."
                : $"{CopyManifests.Count(count, "file")} ({CopyManifests.Size(bytes)}) restored to this PC as a test and compared with the originals.",
        });
        foreach (var i in changed)
        {
            log.Add(new CopyMark("changed") { File = i }, onDisk: false);
        }

        if (plan.ProjectId != null)
        {
            Quietly(() =>
            {
                _evidence.Record(new EvidenceReceipt("rcp-" + Guid.NewGuid().ToString("N"), plan.ProjectId, CopyManifests.RestoreCheck, count == 0 ? EvidenceOutcome.Partial : EvidenceOutcome.Passed,
                    new[] { new EvidenceInput(CopyInputs.Name, step.Data[CopyManifests.ManifestDigest]) }, started, DateTime.UtcNow)
                {
                    Summary = "Every file was read back from the destination" + (count == 0 ? "; none could be restored as a test." : " and a sample was restored."),
                    Numbers = new Dictionary<string, double> { ["files"] = files.Count, ["bytes"] = job.Manifest.Bytes, ["restoredFiles"] = count, ["restoredBytes"] = bytes, ["leftOut"] = job.Manifest.LeftOut.Count + job.Manifest.Links.Count, ["changedSince"] = changed.Count },
                    LocalRefs = new[] { job.Id }, // the list of files, by which the receipt is judged later
                });
                return true;
            });
        }

        return RepairStepResult.Done;
    }

    /// <summary>The largest, the smallest, the first, the last and a few between, of the files in <paramref name="among"/>.</summary>
    private static IReadOnlyList<int> Sample(IReadOnlyList<CopyFile> files, IReadOnlyList<int> among)
    {
        if (among.Count == 0)
        {
            return among;
        }

        var bySize = among.OrderBy(i => files[i].Size).ToList();
        return new[] { bySize[^1], bySize[0], among[0], among[^1] }.Concat(Enumerable.Range(1, 4).Select(n => among[(int)((long)among.Count * n / 5)])).Distinct().ToList();
    }

    /// <summary>
    /// Brings files back from the copy into a new folder on this PC and compares them with the originals: the way back
    /// works, not only the way there. Of a file over 64 MB the start, middle and end are brought back.
    /// </summary>
    /// <param name="changed">Gets the ones whose original changed by the time it is opened: they prove nothing.</param>
    private (int Files, long Bytes) Restore(CopyJob job, IReadOnlyList<int> sample, List<int> changed, CancellationToken cancellationToken)
    {
        const int piece = 8 << 20, whole = 64 << 20;
        var folder = Path.Combine(_folder, "restore-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        var (count, bytes) = (0, 0L);
        try
        {
            var (a, b) = (new byte[piece], new byte[piece]);
            foreach (var index in sample)
            {
                var file = job.Manifest.Files[index];
                using var original = File.OpenHandle(job.Source(file.Path)); // from here on nobody can write to it
                if (!FileCopier.IsAsPlanned(original, file))
                {
                    changed.Add(index);
                    continue;
                }

                var pieces = file.Size <= whole ? Enumerable.Range(0, (int)((file.Size + piece - 1) / piece)).Select(n => (long)n * piece) : new[] { 0, (file.Size / 2) - (piece / 2), file.Size - piece };
                var back = Path.Combine(folder, index.ToString(CultureInfo.InvariantCulture));
                using (var copy = File.OpenHandle(job.Target(file.Path)))
                using (var restored = File.OpenHandle(back, FileMode.CreateNew, FileAccess.Write))
                {
                    long at = 0;
                    foreach (var from in pieces)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var n = RandomAccess.Read(copy, a, from);
                        RandomAccess.Write(restored, a.AsSpan(0, n), at);
                        at += n;
                    }

                    RandomAccess.FlushToDisk(restored);
                }

                using (var restored = File.OpenHandle(back))
                {
                    long at = 0;
                    foreach (var from in pieces)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var (n, m) = (RandomAccess.Read(original, a, from), RandomAccess.Read(restored, b.AsSpan(0, (int)Math.Min(piece, file.Size - from)), at));
                        if (n != m || !a.AsSpan(0, n).SequenceEqual(b.AsSpan(0, m)))
                        {
                            throw new CopyStoppedException($"{file.Path} did not come back from the copy as the original is. Do not rely on this copy.");
                        }

                        at += m;
                        bytes += m;
                    }
                }

                File.Delete(back);
                count++;
            }
        }
        finally
        {
            Quietly(() =>
            {
                Directory.Delete(folder, recursive: true);
                return true;
            });
        }

        return (count, bytes);
    }

    private async Task<RepairStepResult> TakeBackAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        try
        {
            var job = Job(plan, step);
            using var log = OpenLog(job);
            if (log.IsEmpty)
            {
                return RepairStepResult.Refused($"Its own record of what it copied is not there or was changed by another program, so nothing in {job.TargetRoot} was taken back. Look at it yourself.");
            }

            var kept = new List<string>();
            var remove = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in Left(job, log))
            {
                DeletePart(job.Part(i));
            }

            foreach (var (i, mark) in log.Done.OrderBy(d => d.Key).ToList())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var file = job.Manifest.Files[i];
                var path = Path.Combine(job.TargetRoot, file.Path).TrimEnd('\\');
                if (mark.Kind == "there")
                {
                    continue; // it was there before the copy
                }

                if (!File.Exists(ExactPath.For(path)))
                {
                    log.Add(new CopyMark("undone") { File = i }, onDisk: false);
                }
                else if (!job.IsCopy(i, mark, strict: true))
                {
                    kept.Add($"{path} was changed after it was copied");
                }
                else if (!job.IsOriginal(file))
                {
                    kept.Add($"{path} may be the only copy: its original is gone or changed");
                }
                else
                {
                    remove[path] = i;
                }
            }

            // The file it was at when Winhance ended can have its name already without a note of it. Its folder was not there
            // before the copy, so what is exactly its original is that copy.
            var at = job.Store != null ? -1 : Left(job, log).Where(i => !log.Failed.ContainsKey(i)).DefaultIfEmpty(-1).First();
            if (at >= 0 && File.Exists(job.Target(job.Manifest.Files[at].Path)))
            {
                var file = job.Manifest.Files[at];
                var path = Path.Combine(job.TargetRoot, file.Path).TrimEnd('\\');
                if (job.IsOriginal(file) && FileCopier.HashOf(job.Target(file.Path), cancellationToken).Hash == FileCopier.HashOf(job.Source(file.Path), cancellationToken).Hash)
                {
                    remove[path] = at;
                }
                else
                {
                    kept.Add($"{path} is there and is not as its original");
                }
            }

            // A folder that holds nothing else goes as one item, so it can be put back as one.
            var whole = job.Store == null && kept.Count == 0 && remove.Count > 1 && !SafeDirectoryCopy.ContainsLinks(new DirectoryInfo(job.TargetRoot)) && ExactPath.Files(job.TargetRoot).All(f => remove.ContainsKey(ExactPath.Normal(f.FullName)));
            var result = remove.Count == 0 ? null : await _transfers.RecycleAsync(whole ? new[] { job.TargetRoot } : remove.Keys.ToList(), cancellationToken).ConfigureAwait(false);
            foreach (var (path, i) in remove)
            {
                if (File.Exists(ExactPath.For(path)))
                {
                    kept.Add($"{path} could not be sent to the Recycle Bin");
                }
                else
                {
                    log.Add(new CopyMark("undone") { File = i }, onDisk: false);
                }
            }

            foreach (var folder in log.Folders.AsEnumerable().Reverse())
            {
                var made = Path.Combine(job.TargetVolume.Root!, folder);
                Quietly(() =>
                {
                    if (Directory.Exists(made) && !Directory.EnumerateFileSystemEntries(made).Any())
                    {
                        Directory.Delete(made);
                    }

                    return true;
                });
            }

            _log?.Log(LogLevel.Info, $"Repairs: {remove.Count} copies taken back, {kept.Count} kept, {result?.Errors.Count ?? 0} errors");
            return kept.Count == 0 ? RepairStepResult.Done : RepairStepResult.Refused($"{CopyManifests.Count(kept.Count, "copy", "copies")} stay: {string.Join("; ", kept.Take(5))}{(kept.Count > 5 ? "; and more" : string.Empty)}.");
        }
        catch (CopyStoppedException stopped)
        {
            return RepairStepResult.Refused(stopped.Message);
        }
    }

    /// <summary>Makes a folder and the ones above it that are missing, and notes the ones it made.</summary>
    private static void MakeFolder(CopyJob job, CopyLog log, string folder)
    {
        var missing = new Stack<string>();
        for (var at = folder; at != null && !Directory.Exists(ExactPath.For(at)); at = Path.GetDirectoryName(at))
        {
            missing.Push(at);
        }

        foreach (var at in missing)
        {
            log.Add(new CopyMark("folder") { Path = at[Math.Min(at.Length, job.TargetVolume.Root!.TrimEnd('\\').Length + 1)..] }, onDisk: missing.Count > 1);
            Directory.CreateDirectory(ExactPath.For(at));
        }
    }

    /// <summary>Takes the space of everything that is left at once, so that the drive cannot fill up halfway.</summary>
    private static SafeFileHandle? Reserve(CopyJob job, string folder, long bytes)
    {
        if (bytes <= 0 || job.TargetVolume.FileSystem.StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var room = File.OpenHandle(Path.Combine(folder, $"{CopyManifests.Unfinished}{job.Id[4..12]}.room"), FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
        try
        {
            RandomAccess.SetLength(room, bytes);
            return room;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            room.Dispose();
            throw new CopyStoppedException($"{CopyManifests.Size(bytes)} could not be reserved on {job.TargetVolume.DisplayName}: {ex.Message}");
        }
    }

    private static void Shrink(SafeFileHandle? room, long left)
    {
        try
        {
            if (room != null)
            {
                RandomAccess.SetLength(room, Math.Max(0, left));
            }
        }
        catch (IOException)
        {
            // The drive went away; the next file says so.
        }
    }

    private static void Require(CopyJob job, CopyLog log)
    {
        job.RequireDrives();
        if (job.LinkProblem(all: false) != null)
        {
            RequireLinks(job, log);
        }

        if (job.RuntimeProblem() is { } runs)
        {
            throw new CopyStoppedException(runs);
        }
    }

    private static void RequireValid(CopyLog log)
    {
        if (log.Invalid != null)
        {
            throw new CopyStoppedException(log.Invalid);
        }
    }

    /// <summary>A link that moved ends the plan for good, also when it is put back later.</summary>
    private static void RequireLinks(CopyJob job, CopyLog log)
    {
        if (job.LinkProblem(all: true) is { } moved)
        {
            log.Add(new CopyMark("invalid") { Text = moved });
            throw new CopyStoppedException(moved);
        }
    }

    private static void DeletePart(string part) => Quietly(() =>
    {
        if (File.Exists(part))
        {
            File.SetAttributes(part, FileAttributes.Normal);
            File.Delete(part);
        }

        return true;
    });

    private static T? Quietly<T>(Func<T> work)
    {
        try
        {
            return work();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return default;
        }
    }

    private sealed record Listed(string Key, CopyManifest Manifest);
}
