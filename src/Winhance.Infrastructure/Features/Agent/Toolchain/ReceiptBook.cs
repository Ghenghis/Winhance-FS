using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>A result some tool wrote, and what it depended on.</summary>
/// <param name="CheckId">E.g. <c>gate:collision</c>.</param>
/// <param name="Result">A fingerprint of the result itself.</param>
/// <param name="StartedUtc">Files changed after this are not covered by the result.</param>
/// <param name="Files">The files it depended on, relative to the project.</param>
/// <param name="Others">What else it depended on, as it is now (editor version, machine...).</param>
internal sealed record CheckRun(string CheckId, EvidenceOutcome Outcome, string Result, DateTime StartedUtc, DateTime EndedUtc, IReadOnlyCollection<string> Files, IReadOnlyList<EvidenceInput> Others, string Summary)
{
    public IReadOnlyDictionary<string, double> Numbers { get; init; } = new Dictionary<string, double>();

    public IReadOnlyList<string> LocalRefs { get; init; } = Array.Empty<string>();
}

/// <param name="Changed">What changed since the result; empty while it still holds.</param>
/// <param name="Inputs">What the result was made from, by its receipt.</param>
internal sealed record CheckStanding(IReadOnlyList<string> Changed, string? ReceiptId, IReadOnlyList<EvidenceInput> Inputs)
{
    public bool Holds => Changed.Count == 0;
}

/// <summary>
/// Ties results to the files they were made from. A result seen for the first time is tied to the files as they are,
/// unless one of them changed after the run; from then on only their contents count, not their dates, and a file it did
/// not depend on then is a change too. The app writes the receipts, once the whole check is done; the MCP server only
/// reads them.
/// </summary>
internal sealed class ReceiptBook(IEvidenceStore store, string projectId, string root, bool remember)
{
    /// <summary>The rules results are judged by, an input of every receipt of this book.</summary>
    public static readonly EvidenceInput Policy = new("policy", EvidenceChecks.Policy);

    /// <summary>File systems and tools round times differently.</summary>
    private static readonly TimeSpan Slack = TimeSpan.FromSeconds(2);

    private readonly IReadOnlyList<EvidenceReceipt> _receipts = store.Of(projectId);
    private readonly List<EvidenceReceipt> _new = new();
    private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);

    public EvidenceReceipt? Last(string checkId) => _receipts.FirstOrDefault(r => r.CheckId == checkId);

    /// <summary>The checks of a kind whose last result is a failure.</summary>
    public IEnumerable<string> Failed(string kind) =>
        _receipts.DistinctBy(r => r.CheckId).Where(r => r.Outcome == EvidenceOutcome.Failed && r.CheckId.StartsWith(kind, StringComparison.Ordinal)).Select(r => r.CheckId);

    public CheckStanding Stand(CheckRun run)
    {
        var result = new EvidenceInput("result", run.Result);
        if (_receipts.FirstOrDefault(r => r.CheckId == run.CheckId && r.Inputs.Contains(result)) is { } known)
        {
            var others = run.Others.Append(Policy).ToDictionary(i => i.Name, i => i.Fingerprint, StringComparer.Ordinal);
            var changed = known.Inputs.Where(i => i.Name.StartsWith("file:", StringComparison.Ordinal)
                    ? Hash(i.Name[5..]) != i.Fingerprint
                    : i.Name is not ("result" or "graph" or "graph:all") && others.GetValueOrDefault(i.Name) != i.Fingerprint) // files that joined are named below
                .Select(i => i.Name)
                .Concat(run.Files.Select(f => "file:" + f).Except(known.Inputs.Select(i => i.Name), StringComparer.OrdinalIgnoreCase)).ToList();
            return new CheckStanding(changed, known.Id, known.Inputs);
        }

        var later = run.Files.Where(f => ChangedUtc(f) > run.StartedUtc + Slack).Select(f => "file:" + f).ToList();
        if (later.Count > 0)
        {
            return new CheckStanding(later, null, Array.Empty<EvidenceInput>());
        }

        var inputs = run.Files.Select(f => new EvidenceInput("file:" + f, Hash(f))).Concat(run.Others).Append(Policy).Prepend(result).ToList();
        var receipt = new EvidenceReceipt(
            "rcp-" + AgentFiles.Hash(string.Join('|', projectId, run.CheckId, run.Result, run.EndedUtc.Ticks, string.Join(',', inputs.Select(i => i.Name + "=" + i.Fingerprint)))),
            projectId, run.CheckId, run.Outcome, inputs, run.StartedUtc, run.EndedUtc)
        {
            Summary = run.Summary,
            Numbers = run.Numbers,
            LocalRefs = run.LocalRefs,
        };
        if (remember)
        {
            _new.Add(receipt);
        }

        return new CheckStanding(Array.Empty<string>(), remember ? receipt.Id : null, inputs);
    }

    /// <summary>Writes the new receipts down. Not called when the project went away meanwhile.</summary>
    public void Commit()
    {
        try
        {
            _new.ForEach(store.Record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The results still count; they are only not remembered and will be looked at afresh.
        }
    }

    private string Hash(string file)
    {
        if (!_hashes.TryGetValue(file, out var hash))
        {
            _hashes[file] = hash = ProjectFiles.Fingerprint(PathOf(file)) ?? "gone";
        }

        return hash;
    }

    private DateTime ChangedUtc(string file)
    {
        var info = new FileInfo(PathOf(file));
        return info.Exists ? info.LastWriteTimeUtc : DateTime.MaxValue - Slack;
    }

    private string PathOf(string file) => Path.IsPathFullyQualified(file) ? file : Path.Combine(root, file.Replace('/', '\\'));
}
