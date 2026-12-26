using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Storage;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>
/// From a plan to the proposal queue, and what came of it (see <see cref="IStorageCleanup"/>). It never moves or deletes
/// anything: the user approves the proposal in its own review, which sends the items to the Recycle Bin.
/// </summary>
public sealed class StorageCleanup(IChangeProposalQueue queue, IDuplicateFinderService duplicates, IForensicsService forensics, IVolumeIdentityService volumes, IStorageMeter meter, StoragePlanStore store, Func<DateTime>? clock = null) : IStorageCleanup
{
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <inheritdoc/>
    public async Task<StorageProposal> ProposeAsync(StoragePlan plan, IReadOnlyCollection<int> numbers, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(numbers);
        var picked = plan.Candidates.Where(c => numbers.Contains(c.Number)).ToList();
        if (Outdated(plan) is { } outdated)
        {
            return new StorageProposal(null, picked.Select(c => new RefusedChange(c.Name, null, outdated)).ToList());
        }

        var refused = new List<RefusedChange>();
        var good = new List<StorageCandidate>();
        foreach (var candidate in picked)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var problem = candidate.Blocked ?? await ProblemAsync(candidate, cancellationToken).ConfigureAwait(false);
            if (problem == null)
            {
                good.Add(candidate);
            }
            else
            {
                refused.Add(new RefusedChange(candidate.Items.Count > 0 ? candidate.Items[0].Path : candidate.Name, null, problem));
            }
        }

        if (good.Count == 0)
        {
            return new StorageProposal(null, refused);
        }

        var free = good.SelectMany(c => c.Items).Select(i => Path.GetPathRoot(i.Path)!).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(r => (Root: r, Free: meter.FreeBytes(r))).Where(r => r.Free != null).ToDictionary(r => r.Root, r => r.Free!.Value);
        var result = queue.Submit(ProposedChangeKind.Recycle, good.SelectMany(c => c.Items).Select(i => new ProposedItem(i.Path)).ToList(), "Free space: picked in the storage plan", "Storage plan");
        refused.AddRange(result.Refused);
        if (result.Proposal is not { } proposal)
        {
            return new StorageProposal(null, refused);
        }

        // Only what the queue took counts as selected.
        var receipt = new StorageReceipt(plan.Id, proposal.Id, BytesOf(plan, proposal.Changes), free, _clock());
        store.Save(receipt);
        return new StorageProposal(receipt, refused);
    }

    /// <inheritdoc/>
    public async Task<StorageReceipt?> MeasureAsync(string planId, CancellationToken cancellationToken = default)
    {
        if (store.Receipt(planId) is not { } receipt || store.Load(planId) is not { } plan)
        {
            return null;
        }

        var proposal = queue.Load(receipt.ProposalId);
        if (proposal is { State: ProposalState.Pending } && !proposal.IsExpiredAt(_clock()))
        {
            return receipt;
        }

        var done = proposal?.Changes.Where(c => c.Outcome == ProposedChangeOutcome.Done).ToList() ?? new List<ProposedChange>();
        if (done.Count == 0)
        {
            receipt = receipt with { State = StorageReceiptState.NothingDone, RecycledBytes = 0, MeasuredBytes = null, MeasuredUtc = null };
        }
        else if (plan.Places.Any(p => volumes.VolumeIdOf(p.Path) != p.VolumeId))
        {
            // With another drive at its letter, or none, neither its free space nor its Recycle Bin can be seen: what was
            // measured before stays.
            receipt = receipt with { State = receipt.State == StorageReceiptState.Gone ? receipt.State : StorageReceiptState.InRecycleBin, RecycledBytes = BytesOf(plan, done) };
        }
        else
        {
            var bin = await forensics.ListRecycleBinAsync(cancellationToken).ConfigureAwait(false);
            var paths = done.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var inBin = bin.Any(i => paths.Contains(i.OriginalPath) && i.Deleted.ToUniversalTime() >= receipt.ProposedUtc.AddMinutes(-1));
            var now = receipt.FreeBefore.Keys.Select(r => (Root: r, Free: meter.FreeBytes(r))).ToList();
            receipt = receipt with
            {
                State = inBin ? StorageReceiptState.InRecycleBin : StorageReceiptState.Gone,
                RecycledBytes = BytesOf(plan, done),
                MeasuredBytes = now.Count > 0 && now.All(r => r.Free != null) ? now.Sum(r => r.Free!.Value - receipt.FreeBefore[r.Root]) : null,
                MeasuredUtc = _clock(),
            };
        }

        store.Save(receipt);
        return receipt;
    }

    /// <summary>What the candidates take whose items are all among the changes.</summary>
    private static long BytesOf(StoragePlan plan, IReadOnlyList<ProposedChange> changes)
    {
        var paths = changes.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return plan.Candidates.Where(c => c.Items.Count > 0 && c.Items.All(i => paths.Contains(i.Path))).Sum(c => c.Bytes);
    }

    private string? Outdated(StoragePlan plan)
    {
        if (_clock() - plan.MadeUtc > StoragePlanStore.Lifetime)
        {
            return "the plan is older than a day; make it again";
        }

        var now = volumes.Current();
        return plan.Places.All(p => p.VolumeId != null && now.Volumes.Any(v => v.Id == p.VolumeId && v.IsOnline && v.Generation == p.Generation))
            ? null
            : "its drive was disconnected, changed or cannot be identified since the plan was made; make it again";
    }

    /// <summary>Why a candidate is not what the plan says any more; null when it still is.</summary>
    private async Task<string?> ProblemAsync(StorageCandidate candidate, CancellationToken cancellationToken)
    {
        foreach (var item in candidate.Items)
        {
            if (item.IsFolder ? !IsSameFolder(item, cancellationToken) : !StoragePlanner.IsUnchanged(meter, item))
            {
                return "it changed or went away since the plan was made";
            }

            if (candidate.Kind == StorageCandidateKind.PartialDownload && meter.IsBeingWritten(item.Path))
            {
                return "the download may be running again";
            }
        }

        if (!candidate.IsVerified)
        {
            return null;
        }

        var copy = candidate.Items[0].Path;
        try
        {
            var kept = meter.Measure(candidate.KeptCopy!, File.GetAttributes(candidate.KeptCopy!), 0);
            var own = meter.Measure(copy, File.GetAttributes(copy), 0);
            if (own.Links > 1 || (own.Id != null && own.Id == kept.Id))
            {
                return "it has another name (a hard link) now, so removing it frees nothing";
            }

            var same = await duplicates.AreFilesIdenticalAsync(copy, candidate.KeptCopy!, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested(); // a comparison that was stopped says "different"
            return same ? null : "it is no longer the same as the copy that is kept";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"the copy that is kept cannot be read: {ex.Message}";
        }
    }

    /// <summary>Whether a folder still holds as many files with as much in them as when it was planned.</summary>
    private static bool IsSameFolder(StorageCandidateItem item, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(item.Path))
        {
            return false;
        }

        long files = 0, length = 0;
        foreach (var file in ExactPath.Files(item.Path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!ExactPath.IsLink(file))
            {
                (files, length) = (files + 1, length + file.Length);
            }
        }

        return files == item.Files && length == item.Length;
    }
}

/// <summary>Registers what only the app does with storage plans.</summary>
public sealed class StorageAppModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (inApp)
        {
            services.AddSingleton<IStorageCleanup>(sp => new StorageCleanup(
                sp.GetRequiredService<IChangeProposalQueue>(),
                sp.GetRequiredService<IDuplicateFinderService>(),
                sp.GetRequiredService<IForensicsService>(),
                sp.GetRequiredService<IVolumeIdentityService>(),
                sp.GetRequiredService<IStorageMeter>(),
                sp.GetRequiredService<StoragePlanStore>()));
        }
    }
}
