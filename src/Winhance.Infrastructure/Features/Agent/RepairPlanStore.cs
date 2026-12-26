using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Plans as one JSON file each with a digest over the whole plan (see <see cref="IRepairPlans"/>). The digest
/// tells a damaged or edited file; what makes a plan run is only the user's approval of that digest.</summary>
public sealed class RepairPlanStore(string? folder = null, Func<DateTime>? clock = null) : IRepairPlans
{
    /// <summary>How long a plan can be proposed and approved.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    private readonly string _folder = folder ?? AgentFiles.Folder("plans");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    public RepairPlan Save(string operation, string title, IReadOnlyList<RepairStep> steps, Func<RepairPlan, RepairPlan>? with = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(operation);
        ArgumentNullException.ThrowIfNull(steps);
        if (steps.Count == 0)
        {
            throw new ArgumentException("A plan needs a step.", nameof(steps));
        }

        var now = _clock();
        var plan = new RepairPlan("plan-" + Guid.NewGuid().ToString("N"), operation, title, steps, now, now + Lifetime);
        if (with?.Invoke(plan) is { } changed)
        {
            // A plan may end sooner, never later, and keeps its id and operation.
            plan = changed with { Id = plan.Id, Operation = operation, CreatedUtc = now, ExpiresUtc = changed.ExpiresUtc < plan.ExpiresUtc ? changed.ExpiresUtc : plan.ExpiresUtc };
        }

        AgentFiles.Write(FileOf(plan.Id), new Saved(plan, Digest(plan)));
        return plan;
    }

    public RepairPlan? Load(string planId)
    {
        if (!AgentFiles.IsId(planId, "plan-") || AgentFiles.Read<Saved>(FileOf(planId)) is not { Plan: { Steps.Count: > 0 } plan } saved)
        {
            return null;
        }

        var now = _clock();
        return plan.Id == planId && saved.Digest == Digest(plan) && plan.Steps.All(s => s is { Data: not null }) && plan.Volumes != null && plan.Notes != null
               && now < plan.ExpiresUtc && plan.ExpiresUtc - plan.CreatedUtc <= Lifetime
            ? plan
            : null;
    }

    /// <summary>What a plan is, as one hash: any change of any part of it gives another.</summary>
    public static string Digest(RepairPlan plan) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(plan, AgentFiles.Json)))).ToLowerInvariant();

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");

    private sealed record Saved(RepairPlan Plan, string Digest);
}
