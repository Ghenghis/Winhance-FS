using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Storage;

namespace Winhance.Infrastructure.Features.Agent.Repairs;

/// <summary>
/// Proposed plans as one JSON file each (see <see cref="IRepairQueue"/>), one proposal per plan, and one small file per
/// request id. The files say what to review; nothing in them can approve anything.
/// </summary>
public sealed partial class RepairQueue(IRepairPlans plans, IVolumeIdentityService volumes, string? folder = null, Func<DateTime>? clock = null, Func<string, bool>? isOff = null) : IRepairQueue
{
    /// <summary>Most plans waiting at once: a client in a loop does not bury the ones the user should see.</summary>
    public const int MaxWaiting = 50;

    private readonly string _folder = folder ?? AgentFiles.Folder("repairs");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);
    private readonly Func<string, bool> _isOff = isOff ?? AgentSwitch.IsOff;

    /// <summary>Gets the folder watched for new proposals.</summary>
    public string Folder => _folder;

    /// <inheritdoc/>
    public DateTime? SettledUtc => AgentFiles.SettledUtc(_folder);

    public RepairProposeResult Propose(string requestId, string planId, string operation, string? principal)
    {
        if (requestId == null || !RequestPattern().IsMatch(requestId))
        {
            return Refuse("invalid_request_id", "The request id has a form that is not accepted.");
        }

        var who = ClientName.Clean(principal);
        var requestFile = Path.Combine(_folder, "req-" + AgentFiles.Hash((who ?? string.Empty) + "\n" + requestId) + ".json");
        var asked = AgentFiles.Read<Request>(requestFile);
        if (asked != null && (asked.PlanId != planId || asked.Operation != operation))
        {
            return Refuse("request_id_reused", "This request id was used with other arguments. Use a new one.");
        }

        if (asked != null && Load(IdOf(planId)) is { } again)
        {
            return new RepairProposeResult(again, null, null);
        }

        var known = principal == null ? RepairOperations.Names : RepairOperations.ForAssistants;
        if (!known.Contains(operation, StringComparer.Ordinal))
        {
            return Refuse("unknown_operation", "There is no such operation. It is one of: " + string.Join(", ", known) + ".");
        }

        if (_isOff(operation))
        {
            return Refuse("operation_off", $"{operation} is turned off on this PC.");
        }

        if (AgentFiles.IsId(planId, StoragePlanStore.Prefix))
        {
            return Refuse("not_a_repair_plan", "That is a storage plan: it changes nothing by itself. Give the paths of its candidates to propose_recycle, or call storage_plan with copyTo and give the planId of its copy here.");
        }

        if (plans.Load(planId) is not { } plan)
        {
            return Refuse("plan_unavailable", "There is no such plan any more: it expired, was changed, or never existed. Run the inspection again for a new plan.");
        }

        if (plan.Operation != operation)
        {
            return Refuse("operation_mismatch", $"That plan is for {plan.Operation}, not for {operation}.");
        }

        if (plan.Principal != null && ClientName.Clean(plan.Principal) != who)
        {
            return Refuse("other_principal", "That plan was made for another client.");
        }

        if (VolumeProblem(volumes.Current(), plan.Volumes.Keys, plan.Volumes) is { } moved)
        {
            return Refuse("volume_changed", moved + " Run the inspection again for a new plan.");
        }

        var digest = RepairPlanStore.Digest(plan);
        if (Load(IdOf(planId)) is { } before)
        {
            if (before.State != RepairProposalState.Waiting || before.PlanDigest != digest)
            {
                return Refuse("plan_used", "That plan was decided on already. Run the inspection again for a new plan.");
            }

            Create(requestFile, new Request(planId, operation, _clock()));
            return new RepairProposeResult(before, null, null);
        }

        if (List().Count(p => p.State == RepairProposalState.Waiting) >= MaxWaiting)
        {
            return Refuse("queue_full", $"{MaxWaiting} plans wait for the user already.");
        }

        // The request id first: two calls at once with different plans cannot both have it.
        if (!Create(requestFile, new Request(planId, operation, _clock())) && AgentFiles.Read<Request>(requestFile) is { } other && (other.PlanId != planId || other.Operation != operation))
        {
            return Refuse("request_id_reused", "This request id was used with other arguments. Use a new one.");
        }

        var proposal = new RepairProposal(IdOf(planId), planId, operation, plan.Title, digest, _clock(), plan.ExpiresUtc) { Principal = who };
        Create(FileOf(proposal.Id), proposal);
        return new RepairProposeResult(Load(proposal.Id) ?? proposal, null, null);
    }

    public IReadOnlyList<RepairProposal> List() => !Directory.Exists(_folder)
        ? Array.Empty<RepairProposal>()
        : Directory.EnumerateFiles(_folder, "prop-*.json").Select(f => Load(Path.GetFileNameWithoutExtension(f))).OfType<RepairProposal>()
            .OrderByDescending(p => p.CreatedUtc).ThenBy(p => p.Id, StringComparer.Ordinal).ToList();

    public void Record(string proposalId, RepairProposalState state, string summary)
    {
        if (Load(proposalId) is { } proposal)
        {
            AgentFiles.Write(FileOf(proposalId), proposal with { State = state, Summary = summary, DecidedUtc = _clock() });
        }
    }

    /// <summary>Why the volumes of a plan are not the ones it was made for; null when they are.</summary>
    /// <param name="generations">The attachment each must still have; one that is missing may have any.</param>
    public static string? VolumeProblem(VolumeSnapshot now, IEnumerable<string> ids, IReadOnlyDictionary<string, int> generations)
    {
        foreach (var id in ids)
        {
            var volume = now.Volumes.FirstOrDefault(v => v.Id == id);
            if (volume is not { IsOnline: true })
            {
                return volume == null ? "A drive of this plan is not known on this PC." : $"{volume.DisplayName} is not connected.";
            }

            if (volume.Match != VolumeMatch.Unique)
            {
                return $"{volume.DisplayName}: {volume.Problem}";
            }

            if (generations.TryGetValue(id, out var generation) && generation != volume.Generation)
            {
                return $"{volume.DisplayName} was disconnected or got another letter since this plan was made.";
            }
        }

        return null;
    }

    private RepairProposal? Load(string id) =>
        AgentFiles.IsId(id, "prop-") && AgentFiles.Read<RepairProposal>(FileOf(id)) is { PlanId: not null, Operation: not null, PlanDigest: not null } p && p.Id == id && IdOf(p.PlanId) == id
            ? p.State == RepairProposalState.Waiting && _clock() >= p.ExpiresUtc
                ? p with { State = RepairProposalState.Expired, Summary = "Expired before it was approved; nothing was changed." }
                : p
            : null;

    private static string IdOf(string planId) => "prop-" + AgentFiles.Hash(planId ?? string.Empty);

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");

    /// <summary>Writes a file that must not exist yet; false when it does.</summary>
    private static bool Create<T>(string file, T value)
    {
        var whole = file + "." + Guid.NewGuid().ToString("N")[..8] + ".new";
        AgentFiles.Write(whole, value);
        try
        {
            File.Move(whole, file, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(file))
        {
            return false;
        }
        finally
        {
            File.Delete(whole);
        }
    }

    private static RepairProposeResult Refuse(string code, string problem) => new(null, code, problem);

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,96}\z")]
    private static partial Regex RequestPattern();

    private sealed record Request(string PlanId, string Operation, DateTime CreatedUtc);
}
