using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.Agent;

public enum EvidenceOutcome
{
    Passed,
    Failed,

    /// <summary>It ran, but not all of it, or its result could not be told.</summary>
    Partial,
}

/// <summary>What a check depended on: changing any input makes its result out of date.</summary>
/// <param name="Name">E.g. <c>file:Assets/Player.cs</c>, <c>tool:unity</c>, <c>policy</c>, <c>gpu</c>.</param>
/// <param name="Fingerprint">A content hash or version; never a time.</param>
public sealed record EvidenceInput(string Name, string Fingerprint);

/// <summary>The proof that a check ran, once.</summary>
/// <param name="CheckId">Which check, e.g. <c>physics-tests</c> or <c>gate:collision</c>.</param>
public sealed record EvidenceReceipt(
    string Id,
    string ProjectId,
    string CheckId,
    EvidenceOutcome Outcome,
    IReadOnlyList<EvidenceInput> Inputs,
    DateTime StartedUtc,
    DateTime EndedUtc)
{
    /// <summary>Gets a short summary with no paths, names or secrets.</summary>
    public string Summary { get; init; } = string.Empty;

    /// <summary>Gets plain numbers: passed, failed, frames, bytes read...</summary>
    public IReadOnlyDictionary<string, double> Numbers { get; init; } = new Dictionary<string, double>();

    /// <summary>Gets references to local files with the full evidence (never sent to assistants as contents).</summary>
    public IReadOnlyList<string> LocalRefs { get; init; } = Array.Empty<string>();
}

/// <param name="Decision">"reuse", "rerun_affected", "join" or "invalidate" (kit scenarios CASE-10 to CASE-14).</param>
public sealed record EvidenceDecision(string Decision, EvidenceReceipt? Receipt, IReadOnlyList<string> InvalidatedBy, IReadOnlyList<string> InputsMissing)
{
    /// <summary>Gets why, in sentences.</summary>
    public IReadOnlyList<string> Reasons { get; init; } = Array.Empty<string>();

    /// <summary>Gets the job to wait for when the decision is "join".</summary>
    public string? JobId { get; init; }
}

/// <summary>Remembers which checks passed on what, so that only what changed is checked again.</summary>
public interface IEvidenceStore
{
    void Record(EvidenceReceipt receipt);

    /// <summary>The project's receipts, newest first.</summary>
    IReadOnlyList<EvidenceReceipt> Of(string projectId);

    /// <summary>Whether the last result of a check still holds for the inputs as they are now. A failed or partial result
    /// is never reused.</summary>
    EvidenceDecision Look(string projectId, string checkId, IReadOnlyList<EvidenceInput> now);
}
