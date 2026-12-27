using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>What the user wrote for each project's next release. Also tells the input <c>release</c>: the version it is
/// about, so that a rollback drill for one version does not count for the next.</summary>
public sealed class ReleaseDrafts(string? folder = null) : IEvidenceInputSource
{
    private readonly string _folder = folder ?? AgentFiles.Folder("release");

    public ReleaseDraft Of(string projectId) =>
        AgentFiles.IsId(projectId, "prj-") ? AgentFiles.Read<ReleaseDraft>(FileOf(projectId)) ?? new ReleaseDraft(projectId) : new ReleaseDraft(projectId);

    public void Save(ReleaseDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (!AgentFiles.IsId(draft.ProjectId, "prj-"))
        {
            throw new ArgumentException("Not a pinned project.", nameof(draft));
        }

        AgentFiles.Write(FileOf(draft.ProjectId), draft);
    }

    /// <inheritdoc/>
    public bool Reads(string name) => name == "release";

    /// <inheritdoc/>
    public string? Read(ProjectLocation at, string name)
    {
        ArgumentNullException.ThrowIfNull(at);
        return Of(at.Project.Id).Version is { Length: > 0 } version ? version : null;
    }

    private string FileOf(string projectId) => Path.Combine(_folder, projectId + ".json");
}

/// <summary>
/// Puts a release's evidence together (see <see cref="IReleaseBundles"/>, WF-50). It is called ready only when nothing
/// is missing: a signed-off scope for this commit, passes that still hold for every check the features name, no failed check
/// at all, stated limitations, migration and rollback, and a rollback that was tried.
/// </summary>
public sealed partial class ReleaseBundles(ReleaseDrafts drafts, IVolumeIdentityService volumes, IEvidenceStore evidence, IEvidenceChecks checks, Func<DateTime>? clock = null) : IReleaseBundles
{
    public const int SchemaVersion = 1;

    private const int MaxTests = 200;

    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <inheritdoc/>
    public ReleaseDraft Draft(string projectId) => drafts.Of(projectId);

    /// <inheritdoc/>
    public ReleaseDraft Save(ReleaseDraft draft, bool signOff)
    {
        ArgumentNullException.ThrowIfNull(draft);
        var commit = Commit(draft.ProjectId).Commit;
        draft = draft with { SignedScope = signOff && commit != null ? Scope(draft, commit) : null, SignedUtc = signOff && commit != null ? _clock() : null };
        drafts.Save(draft);
        return draft;
    }

    /// <inheritdoc/>
    public bool RecordDrill(string projectId, bool passed, string notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        var version = drafts.Of(projectId).Version;
        if (Commit(projectId).Commit is not { } commit || version.Length == 0)
        {
            return false;
        }

        var now = _clock();
        evidence.Record(new EvidenceReceipt(
            "rcp-" + Guid.NewGuid().ToString("N"),
            projectId,
            IReleaseBundles.DrillCheck,
            passed ? EvidenceOutcome.Passed : EvidenceOutcome.Failed,
            new[] { new EvidenceInput("commit", commit), new EvidenceInput("release", version) },
            now,
            now)
        {
            Summary = Redactor.Text(notes.Trim(), new HashSet<string>()),
        });
        return true;
    }

    /// <inheritdoc/>
    public async Task<ReleaseBundle?> BuildAsync(string projectId, CancellationToken cancellationToken = default)
    {
        if (volumes.Locate(projectId) is not { } at)
        {
            return null;
        }

        var draft = drafts.Of(projectId);
        var (branch, commit) = Commit(projectId);
        var features = Features(draft.Features);
        var blockers = new List<ReleaseBlocker>();
        Need(at.State == ProjectState.Ready, "project_not_ready", at.Problem ?? "The project is not there now.");
        Need(commit != null, "commit_unknown", "The commit that is released is not known.");
        Need(Version().IsMatch(draft.Version), "version_missing", "Give the version that is released, such as 2.4.0.");
        Need(features.Count > 0, "scope_missing", "Name the features of this release.");
        Need(draft.SignedScope != null, "scope_not_signed_off", "The scope is not signed off.");
        Need(draft.SignedScope == null || commit == null || draft.SignedScope == Scope(draft, commit), "scope_changed", "The scope or the commit changed after it was signed off.");
        Need(draft.Limitations.Trim().Length > 0, "limitations_missing", "Say what is not covered or known to be wrong, or that there is nothing.");
        Need(draft.Migration.Trim().Length > 0, "migration_missing", "Say what happens to the user's data and settings, or that nothing changes.");
        Need(draft.Rollback.Trim().Length > 0, "rollback_missing", "Say how to go back to the version before.");

        var receipts = evidence.Of(projectId).DistinctBy(r => r.CheckId).Take(MaxTests).ToList();
        var tests = new List<ReleaseTest>();
        foreach (var receipt in receipts)
        {
            string decision;
            try
            {
                decision = (await checks.LookAsync(projectId, receipt.CheckId, cancellationToken: cancellationToken).ConfigureAwait(false)).Decision;
            }
            catch (IOException)
            {
                decision = "invalidate"; // the drive went, or is left alone: what cannot be looked at does not hold
            }

            tests.Add(new ReleaseTest(receipt.CheckId, receipt.Id, receipt.Outcome, decision, receipt.EndedUtc, receipt.Numbers, EvidenceStore.Digest(receipt)));
        }

        var drill = tests.FirstOrDefault(t => t.CheckId == IReleaseBundles.DrillCheck);
        tests.RemoveAll(t => t.CheckId == IReleaseBundles.DrillCheck);
        Need(drill != null, "rollback_drill_missing", "Going back to the version before was never tried for this project.");
        Need(drill == null || drill.Outcome == EvidenceOutcome.Passed, "rollback_drill_failed", "Going back to the version before failed when it was tried.");
        Need(drill is not { Outcome: EvidenceOutcome.Passed } || drill.Decision == "reuse", "rollback_drill_out_of_date", "Going back was tried for another commit or version.");
        var named = features.SelectMany(f => f.Checks).ToHashSet(StringComparer.Ordinal);
        Need(named.Count > 0, "tests_missing", "No feature names the check that proves it.");
        foreach (var test in tests.Where(t => t.Decision != "reuse" && (named.Contains(t.CheckId) || t.Outcome == EvidenceOutcome.Failed)))
        {
            blockers.Add(test.Outcome == EvidenceOutcome.Passed
                ? new ReleaseBlocker("test_out_of_date", $"{test.CheckId} passed, but not on what is released.")
                : new ReleaseBlocker("test_not_passed", $"{test.CheckId} did not pass."));
        }

        foreach (var check in named.Where(c => tests.All(t => t.CheckId != c)))
        {
            blockers.Add(new ReleaseBlocker("test_missing", $"{check} has no result."));
        }

        var found = new SortedSet<string>(StringComparer.Ordinal);
        var bundle = new ReleaseBundle(
            SchemaVersion,
            string.Empty,
            _clock(),
            at.Project.Name,
            draft.Version.Trim(),
            branch,
            commit,
            blockers.Count == 0,
            blockers,
            features,
            features.Where(f => f.Checks.Count == 0).Select(f => f.Id).ToList(),
            receipts.SelectMany(r => r.Inputs).Where(i => i.Name.StartsWith("tool:", StringComparison.Ordinal) || i.Name == "windows")
                .Select(i => $"{i.Name.Replace("tool:", string.Empty, StringComparison.Ordinal)} {i.Fingerprint}").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            tests,
            draft.Limitations.Trim(),
            draft.Migration.Trim(),
            draft.Rollback.Trim(),
            commit != null && draft.SignedScope == Scope(draft, commit) ? draft.SignedUtc : null,
            drill,
            Array.Empty<string>());
        bundle = Redactor.Apply(bundle, found) with { Redactions = found.ToList() };
        return bundle with { Id = "rel-" + SignedDocument.Digest(JsonSerializer.SerializeToNode(bundle with { CreatedUtc = DateTime.UnixEpoch }, AgentFiles.Json)!)[..20] };

        void Need(bool ok, string code, string problem)
        {
            if (!ok)
            {
                blockers.Add(new ReleaseBlocker(code, problem));
            }
        }
    }

    /// <summary>One feature a line: <c>WF-05</c> or <c>WF-05: physics-tests, gate:collision</c>.</summary>
    internal static IReadOnlyList<ReleaseFeature> Features(string text) => text
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => line.Split(':', 2))
        .Where(p => p[0].Trim().Length > 0)
        .Select(p => new ReleaseFeature(p[0].Trim(), p.Length < 2 ? Array.Empty<string>() : p[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
        .DistinctBy(f => f.Id, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static string Scope(ReleaseDraft d, string commit) =>
        AgentFiles.Hash(string.Join('\u001f', d.Version.Trim(), string.Join('\n', Features(d.Features).Select(f => f.Id + ":" + string.Join(',', f.Checks))), d.Limitations.Trim(), d.Migration.Trim(), d.Rollback.Trim(), commit));

    private (string? Branch, string? Commit) Commit(string projectId) =>
        volumes.Locate(projectId)?.Path is { } path ? ProjectMarkers.Head(path) : (null, null);

    [GeneratedRegex(@"^\s*v?\d+(\.\d+){1,3}([-+][0-9A-Za-z.+-]+)?\s*\z")]
    private static partial Regex Version();
}
