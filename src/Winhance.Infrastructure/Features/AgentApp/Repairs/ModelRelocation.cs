using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>What can follow a copy of models.</summary>
/// <param name="Checked">When they passed the load check; null when they have not.</param>
/// <param name="ProposalId">The proposal that offers the originals to the Recycle Bin.</param>
public sealed record ModelCopyState(string? Checked, string? ProposalId);

/// <summary>
/// The second half of moving models (agent contract WF-37): whether the copies would load, and after that a proposal to
/// send the originals to the Recycle Bin, which the user decides on like any other. Nothing here removes anything.
/// </summary>
public sealed class ModelRelocation(CopyVerifiedOperation copies, IModelRuntimes runtimes, IChangeProposalQueue proposals, Func<DateTime>? clock = null)
{
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>The state of a finished copy of models; null for any other run.</summary>
    public ModelCopyState? Of(RepairRun run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!IsModels(run))
        {
            return null;
        }

        try
        {
            var logs = run.Plan!.Steps.Select(s => CopyLog.Read(copies.LogFile(copies.Job(run.Plan, s)))).ToList();
            return new ModelCopyState(logs.TrueForAll(l => l.Loads != null) ? logs[^1].Loads : null, StillStands(logs[0].Retired));
        }
        catch (CopyStoppedException)
        {
            return new ModelCopyState(null, null); // a drive is away; checking says which
        }
    }

    /// <summary>
    /// Reads the copied models as their app would find them: every part a manifest names is there with the content it
    /// promises. The app is not started.
    /// </summary>
    public Task<(bool Ok, string Text)> CheckAsync(RepairRun run, IProgress<RepairProgress>? progress = null, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        if (!IsModels(run))
        {
            return (false, "Only a finished copy of models can be checked.");
        }

        var plan = run.Plan!;
        try
        {
            var jobs = plan.Steps.Select(s => copies.Job(plan, s)).ToList();
            var (total, done) = (jobs.Sum(j => j.Manifest.Bytes), 0L);
            foreach (var (job, step) in jobs.Zip(plan.Steps))
            {
                using var log = CopyLog.Open(copies.LogFile(job));
                var hashes = log.Done.ToDictionary(d => job.Manifest.Files[d.Key].Path, d => d.Value.Hash ?? string.Empty, StringComparer.OrdinalIgnoreCase);
                var model = step.Data[CopyManifests.Model];
                if (ModelStores.LoadProblem(job.TargetRoot, model, hashes, n => progress?.Report(new RepairProgress(plan.Id, Math.Min(done += n, total), total, model)), cancellationToken) is { } problem)
                {
                    return (false, problem);
                }

                log.Add(new CopyMark("loads") { Text = _clock().ToString("O", CultureInfo.InvariantCulture) });
            }

            return (true, $"{CopyManifests.Count(plan.Steps.Count, "model")} checked: every part is there with the content it should have. The app itself was not started; try the models in it before you remove the originals.");
        }
        catch (Exception ex) when (ex is CopyStoppedException or IOException or UnauthorizedAccessException)
        {
            return (false, ex.Message);
        }
    }, cancellationToken);

    /// <summary>
    /// Proposes the originals of checked models for the Recycle Bin. Parts another model still uses, originals that changed
    /// since, and what a storage plan never offers either (databases, scripts, adapters) are not proposed.
    /// </summary>
    public Task<(string? ProposalId, string Text)> ProposeOriginalsAsync(RepairRun run) => Task.Run(() =>
    {
        if (!IsModels(run))
        {
            return (null, "Only a finished copy of models has originals to propose.");
        }

        var plan = run.Plan!;
        try
        {
            var jobs = plan.Steps.Select(s => copies.Job(plan, s)).ToList();
            var logs = jobs.Select(j => CopyLog.Read(copies.LogFile(j))).ToList();
            if (logs.Exists(l => l.Loads == null))
            {
                return (null, "Check the copied models first.");
            }

            if (StillStands(logs[0].Retired) is { } before)
            {
                return (before, "The originals were proposed already.");
            }

            var (root, store) = (jobs[0].SourceRoot, jobs[0].Store!);
            if (runtimes.Running(store) is { Count: > 0 } running)
            {
                return (null, $"{string.Join(", ", running)} is running. Close it first.");
            }

            foreach (var (job, log) in jobs.Zip(logs))
            {
                if (job.LinkProblem(all: true) is { } moved)
                {
                    return (null, moved);
                }

                if (Enumerable.Range(0, job.Manifest.Files.Count).Any(i => !log.Done.TryGetValue(i, out var mark) || !job.IsCopy(i, mark, strict: false)))
                {
                    return (null, "The copies changed since they were checked. Check them again.");
                }

                if (job.Manifest.Files.FirstOrDefault(f => !job.IsOriginal(f)) is { } changed)
                {
                    return (null, $"The original {changed.Path} changed since it was copied, so the originals stay.");
                }
            }

            var names = plan.Steps.Select(s => s.Data[CopyManifests.Model]).ToHashSet(StringComparer.Ordinal);
            var now = ModelStores.Read(root);
            if (now is not { Problem: null })
            {
                return (null, now == null ? $"{root} cannot be read." : $"{now.Problem}, so it is not known which parts other models use. The originals stay.");
            }

            var used = now.Models.Where(m => !names.Contains(m.Name)).SelectMany(m => m.Files).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unused = jobs.SelectMany(j => j.Manifest.Files).Select(f => f.Path).Where(f => !used.Contains(f)).ToList();
            var shared = jobs.Sum(j => j.Manifest.Files.Count) - unused.Count;
            var files = unused.Where(f => StorageRules.ProtectedKind(Path.GetFileName(f)) == null).ToList();
            var own = unused.Count - files.Count;
            var items = store == ModelStores.Ollama ? files : names.SelectMany(n => WholeOrFiles(root, n.Replace('/', '\\'), files)).ToList();
            var result = proposals.Submit(ProposedChangeKind.Recycle, items.Select(f => new ProposedItem(Path.Combine(root, f))).ToList(),
                $"{CopyManifests.Count(names.Count, "model")} copied to {jobs[0].TargetRoot} and checked. Make sure your app uses that folder before you approve this.", "Winhance-FS Repairs");
            if (result.Proposal == null)
            {
                return (null, "The originals cannot go to the Recycle Bin: " + (result.Refused.FirstOrDefault()?.Reason ?? "nothing is left of them") + ".");
            }

            using (var log = CopyLog.Open(copies.LogFile(jobs[0])))
            {
                log.Add(new CopyMark("retired") { Text = result.Proposal.Id });
            }

            return (result.Proposal.Id, $"{CopyManifests.Count(result.Accepted.Count, "item")} proposed for the Recycle Bin; nothing is removed until you approve that proposal."
                                        + (shared > 0 ? $" {CopyManifests.Count(shared, "part")} stay because other models use them." : string.Empty)
                                        + (own > 0 ? $" {CopyManifests.Count(own, "file")} stay because they may be your own work (scripts, databases, adapters)." : string.Empty)
                                        + (result.Refused.Count > 0 ? $" {CopyManifests.Count(result.Refused.Count, "item")} could not be proposed." : string.Empty)
                                        + " The space is free only when the Recycle Bin is emptied.");
        }
        catch (Exception ex) when (ex is CopyStoppedException or IOException or UnauthorizedAccessException)
        {
            return ((string?)null, ex.Message);
        }
    });

    /// <summary>A proposal of the originals that waits or was approved; one that was rejected or undone can be made again.</summary>
    private string? StillStands(string? proposal) => proposal != null && proposals.Load(proposal)?.State is ProposalState.Pending or ProposalState.Done ? proposal : null;

    private static bool IsModels(RepairRun run) => run is { State: RepairRunState.Done, Plan: { Operation: RepairOperations.CopyVerified } plan } && plan.Steps.All(s => s.Data.ContainsKey(CopyManifests.Store) && s.Data.ContainsKey(CopyManifests.Model));

    /// <summary>A model's folder when all that is in it was copied, else its copied files.</summary>
    private static IEnumerable<string> WholeOrFiles(string root, string model, IReadOnlyList<string> files)
    {
        var mine = files.Where(f => VolumeRef.IsBelow(f, model)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return !SafeDirectoryCopy.ContainsLinks(new DirectoryInfo(Path.Combine(root, model))) && ExactPath.Files(Path.Combine(root, model)).All(f => mine.Contains(Path.GetRelativePath(root, ExactPath.Normal(f.FullName)))) ? new[] { model } : mine;
    }
}
