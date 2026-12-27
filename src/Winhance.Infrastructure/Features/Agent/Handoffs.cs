using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Makes a project's handoff (see <see cref="IHandoffs"/>, WF-40) from what is known already: receipts, HermesProof's
/// open tasks and the project's state. It leaves out the drive's letter and path, and the finished document goes through the <see cref="Redactor"/>.
/// </summary>
public sealed class Handoffs(IVolumeIdentityService volumes, IEvidenceStore evidence, IEvidenceChecks checks, IHermesBridge hermes, string? folder = null, Func<DateTime>? clock = null) : IHandoffs
{
    public const int SchemaVersion = 1;

    private const int MaxReceipts = 60;
    private const int MaxInputs = 500;
    private const int MaxTasks = 100;

    private readonly string _folder = folder ?? AgentFiles.Folder("handoffs");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>Gets what made it, as "Winhance-FS 2.3.2".</summary>
    internal static string MadeBy { get; } = "Winhance-FS " + (typeof(Handoffs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown");

    /// <inheritdoc/>
    public async Task<HandoffManifest?> BuildAsync(string projectId, CancellationToken cancellationToken = default)
    {
        if (volumes.Locate(projectId) is not { } at)
        {
            return null;
        }

        var gaps = new List<HandoffGap>();
        if (at.State != ProjectState.Ready)
        {
            gaps.Add(new HandoffGap("project", at.Project.Name, at.Problem ?? "It is not there now."));
        }

        var (branch, commit) = at.Path == null ? (null, null) : ProjectMarkers.Head(at.Path);
        if (at.Path != null)
        {
            gaps.Add(commit == null
                ? new HandoffGap("project", "commit", "No commit is known, so the other PC cannot tell whether it has the same files.")
                : new HandoffGap("project", "local changes", "Whether everything is committed and pushed was not checked."));
        }

        var receipts = new List<HandoffEvidence>();
        foreach (var receipt in evidence.Of(projectId).DistinctBy(r => r.CheckId).Take(MaxReceipts))
        {
            // Looked at only when it is quick; a handoff must not start reading gigabytes.
            var decision = at.State == ProjectState.Ready && !checks.Cost(projectId, receipt.CheckId).IsLarge ? await LookAsync(receipt.CheckId).ConfigureAwait(false) : null;
            receipts.Add(new HandoffEvidence(EvidenceStore.Reference(receipt), decision?.Decision ?? "unknown", receipt.Summary, receipt.Numbers, receipt.Inputs.Take(MaxInputs).ToList())
            {
                InputsOmitted = Math.Max(0, receipt.Inputs.Count - MaxInputs),
            });
            if (decision?.Decision != "reuse")
            {
                gaps.Add(new HandoffGap("check", receipt.CheckId, decision == null ? "Whether its result still holds was not looked at." : string.Join(" ", decision.Reasons)));
            }
        }

        var state = hermes.Read(projectId);
        var open = state.Tasks.Where(t => t.IsOpen).Take(MaxTasks).ToList();
        gaps.AddRange(open.Select(t => new HandoffGap("task", t.Id, t.Owner.Length > 0 ? $"Open, with {OutsideText.Name(t.Owner)}." : "Open, with nobody.")));
        gaps.AddRange(open.SelectMany(t => t.DependsOn
            .Where(d => state.Tasks.FirstOrDefault(o => o.Id == d)?.IsOpen != false)
            .Select(d => new HandoffGap("dependency", d, $"{OutsideText.Name(t.Id)} waits for it."))));
        if (state.Present && state.Problem != null)
        {
            gaps.Add(new HandoffGap("task", "HermesProof", state.Problem));
        }

        var found = new SortedSet<string>(StringComparer.Ordinal) { "absolutePaths", "localFileReferences" }; // left out by design
        var manifest = new HandoffManifest(
            SchemaVersion,
            string.Empty,
            _clock(),
            MadeBy,
            new HandoffProject(projectId, at.Project.Name, at.Project.Engine, at.Project.Marker, branch, commit),
            open,
            receipts,
            gaps,
            Array.Empty<string>());
        manifest = Redactor.Apply(manifest, found) with { Redactions = found.ToList() };
        return manifest with { Id = IdOf(manifest) };

        async Task<EvidenceDecision> LookAsync(string checkId)
        {
            try
            {
                return await checks.LookAsync(projectId, checkId, cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ex)
            {
                return new EvidenceDecision("invalidate", null, new[] { "source" }, Array.Empty<string>()) { Reasons = new[] { ex.Message } };
            }
        }
    }

    /// <inheritdoc/>
    public string ReviewState(HandoffManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return File.Exists(ExportedFile(manifest.Id)) ? "exported" : "pending";
    }

    /// <summary>Remembers that the user exported exactly this.</summary>
    internal void MarkExported(HandoffManifest manifest) => AgentFiles.Write(ExportedFile(manifest.Id), new { manifest.Id, exportedUtc = _clock() });

    private string ExportedFile(string id) => Path.Combine(_folder, "exported", id + ".json");

    /// <summary>The id of a handoff: it names what it says, whenever it was made.</summary>
    internal static string IdOf(HandoffManifest manifest) =>
        "hnd-" + SignedDocument.Digest(JsonSerializer.SerializeToNode(manifest with { CreatedUtc = DateTime.UnixEpoch, Id = string.Empty }, AgentFiles.Json)!)[..20];
}

/// <summary>A document with a digest over everything in it, whatever the order of its names, so that a change shows.
/// The digest proves that the file is whole, not who wrote it.</summary>
internal static class SignedDocument
{
    private static readonly JsonSerializerOptions Readable = new(AgentFiles.Json) { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Write<T>(string kind, T content)
    {
        var node = JsonSerializer.SerializeToNode(content, AgentFiles.Json)!;
        return new JsonObject { ["kind"] = kind, ["sha256"] = Digest(node), ["content"] = node }.ToJsonString(Readable);
    }

    /// <summary>The content of a document of this kind; null when it is something else.</summary>
    public static (JsonObject Content, bool Intact)? Read(string kind, string text)
    {
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 32 }) is JsonObject o
                && o["kind"] is JsonValue k && k.TryGetValue<string>(out var said) && said == kind && o["content"] is JsonObject content
                    ? (content, o["sha256"] is JsonValue d && d.TryGetValue<string>(out var digest) && digest == Digest(content))
                    : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null; // not JSON, or the same name twice
        }
    }

    public static string Digest(JsonNode node) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(Sorted(node)))).ToLowerInvariant();

    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray a => new JsonArray(a.Select(Sorted).ToArray()),
        _ => node?.DeepClone(),
    };
}
