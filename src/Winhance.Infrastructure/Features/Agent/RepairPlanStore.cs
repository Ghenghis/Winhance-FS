using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Plans as one JSON file each with a digest over the whole plan (see <see cref="IRepairPlans"/>).</summary>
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

        var plan = new RepairPlan("plan-" + Guid.NewGuid().ToString("N"), operation, title, steps, _clock(), _clock() + Lifetime);
        plan = with?.Invoke(plan) ?? plan;
        AgentFiles.Write(FileOf(plan.Id), new Saved(plan, Digest(plan)));
        return plan;
    }

    public RepairPlan? Load(string planId) =>
        AgentFiles.IsId(planId, "plan-") && AgentFiles.Read<Saved>(FileOf(planId)) is { Plan: { Steps.Count: > 0 } plan } saved
        && plan.Id == planId && saved.Digest == Digest(plan) && _clock() < plan.ExpiresUtc
            ? plan
            : null;

    internal static string Digest(RepairPlan plan) => AgentFiles.Hash(JsonSerializer.Serialize(plan, AgentFiles.Json));

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");

    private sealed record Saved(RepairPlan Plan, string Digest);
}
