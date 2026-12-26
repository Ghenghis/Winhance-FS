using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>Receipts as one JSON file each, in a folder per project (see <see cref="IEvidenceStore"/>).</summary>
public sealed class EvidenceStore(string? folder = null) : IEvidenceStore
{
    private readonly string _folder = folder ?? AgentFiles.Folder("evidence");

    public void Record(EvidenceReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        if (!AgentFiles.IsId(receipt.Id, "rcp-") || !AgentFiles.IsId(receipt.ProjectId, "prj-"))
        {
            throw new ArgumentException("Not a receipt of a pinned project.", nameof(receipt));
        }

        AgentFiles.Write(Path.Combine(_folder, receipt.ProjectId, receipt.Id + ".json"), receipt);
    }

    public IReadOnlyList<EvidenceReceipt> Of(string projectId)
    {
        var folder = Path.Combine(_folder, projectId);
        return !AgentFiles.IsId(projectId, "prj-") || !Directory.Exists(folder)
            ? Array.Empty<EvidenceReceipt>()
            : Directory.EnumerateFiles(folder, "rcp-*.json").Select(AgentFiles.Read<EvidenceReceipt>).OfType<EvidenceReceipt>()
                .OrderByDescending(r => r.EndedUtc).ToList();
    }

    public EvidenceDecision Look(string projectId, string checkId, IReadOnlyList<EvidenceInput> now)
    {
        var last = Of(projectId).FirstOrDefault(r => r.CheckId == checkId);
        if (last == null)
        {
            return new EvidenceDecision("rerun_affected", null, Array.Empty<string>(), Array.Empty<string>());
        }

        var current = now.GroupBy(i => i.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last().Fingerprint, StringComparer.Ordinal);
        var missing = last.Inputs.Where(i => !current.ContainsKey(i.Name)).Select(i => i.Name).ToList();
        var changed = last.Inputs.Where(i => current.TryGetValue(i.Name, out var f) && f != i.Fingerprint).Select(i => i.Name).ToList();
        var holds = last.Outcome == EvidenceOutcome.Passed && last.Inputs.Count > 0 && missing.Count == 0 && changed.Count == 0;
        return new EvidenceDecision(holds ? "reuse" : "rerun_affected", last, changed, missing);
    }
}
