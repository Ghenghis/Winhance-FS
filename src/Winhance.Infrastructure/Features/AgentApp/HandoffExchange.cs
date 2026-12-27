using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>Registers what only the app does with handoffs.</summary>
public sealed class HandoffExchangeModule : IAgentModule
{
    public void Register(IServiceCollection services, bool inApp)
    {
        if (inApp)
        {
            services.AddSingleton<IHandoffExchange>(sp => new HandoffExchange(
                sp.GetRequiredService<Handoffs>(), sp.GetRequiredService<IReleaseBundles>(), sp.GetRequiredService<IHermesBridge>(), sp.GetRequiredService<IVolumeIdentityService>(), sp.GetRequiredService<IEvidenceChecks>()));
        }
    }
}

/// <summary>
/// Handoffs as files in a folder the user chooses (see <see cref="IHandoffExchange"/>, WF-40). A received file is data
/// from someone else: it is limited in size, checked against its digest and read into fixed fields; whatever else is in
/// it is named and left alone. Its project is only tied to one of this PC when the user says which.
/// </summary>
public sealed class HandoffExchange(Handoffs handoffs, IReleaseBundles releases, IHermesBridge hermes, IVolumeIdentityService volumes, IEvidenceChecks checks, string? folder = null, string? exchangeFolder = null) : IHandoffExchange
{
    private const string Kind = "winhance-fs.handoff";
    private const string ReleaseKind = "winhance-fs.release";
    private const int MaxFile = 2 * 1024 * 1024;
    private const int MaxFiles = 50;

    private readonly string _folder = Path.Combine(folder ?? AgentFiles.Folder("handoffs"), "received");
    private readonly string _exchange = exchangeFolder ?? AgentFiles.Folder("exchange");

    /// <inheritdoc/>
    public async Task<string> ExportAsync(string projectId, string folder, CancellationToken cancellationToken = default)
    {
        var manifest = await handoffs.BuildAsync(projectId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("No pinned project has that id.");
        var file = WriteNew(folder, $"winhance-handoff-{Safe(manifest.Project.Name)}-{manifest.Id[4..12]}", SignedDocument.Write(Kind, manifest));
        handoffs.MarkExported(manifest);
        return file;
    }

    /// <inheritdoc/>
    public async Task<string> ExportReleaseAsync(string projectId, string folder, CancellationToken cancellationToken = default)
    {
        var bundle = await releases.BuildAsync(projectId, cancellationToken).ConfigureAwait(false) ?? throw new InvalidOperationException("No pinned project has that id.");
        return WriteNew(folder, $"winhance-release-{Safe(bundle.Project)}-{Safe(bundle.Version)}-{(bundle.Ready ? "ready" : "not-ready")}", SignedDocument.Write(ReleaseKind, bundle));
    }

    /// <inheritdoc/>
    public string WriteExchange(string projectId)
    {
        var exchange = hermes.Exchange(projectId) ?? throw new InvalidOperationException("No pinned project has that id.");
        var file = Path.Combine(_exchange, projectId + ".json");
        AgentFiles.Write(file, Redactor.WithoutSecrets(JsonSerializer.SerializeToNode(exchange, AgentFiles.Json))!);
        return file;
    }

    /// <inheritdoc/>
    public (IReadOnlyList<ReceivedHandoff> Read, IReadOnlyList<string> Problems) Import(string folder)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        var (read, problems) = (new List<ReceivedHandoff>(), new List<string>());
        var known = Received().ToDictionary(r => r.Manifest.Id, StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(folder, "winhance-handoff-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Take(MaxFiles))
        {
            var name = OutsideText.Name(Path.GetFileName(file));
            try
            {
                if (new FileInfo(file).Length > MaxFile)
                {
                    problems.Add($"{name} is too large to be a handoff.");
                    continue;
                }

                if (SignedDocument.Read(Kind, File.ReadAllText(file)) is not var (content, intact) || Manifest(content) is not { } manifest)
                {
                    problems.Add($"{name} is not a handoff.");
                    continue;
                }

                if (manifest.SchemaVersion > Handoffs.SchemaVersion)
                {
                    problems.Add($"{name} was made by a newer Winhance-FS. Update this one to read it.");
                    continue;
                }

                if (!intact || manifest.Id != Handoffs.IdOf(manifest))
                {
                    problems.Add($"{name} was changed or damaged after it was made. Ask for it again.");
                    continue;
                }

                var ignored = Unknown(content, JsonSerializer.SerializeToNode(manifest, AgentFiles.Json), string.Empty).Distinct().Take(20).ToList();
                var received = new ReceivedHandoff(name, manifest, true, ignored, Array.Empty<KnownProject>())
                {
                    ReceivedUtc = DateTime.UtcNow,
                    BoundProjectId = known.GetValueOrDefault(manifest.Id)?.BoundProjectId,
                };
                AgentFiles.Write(FileOf(manifest.Id), received);
                read.Add(WithMatches(received));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                problems.Add($"{name}: {ex.Message}");
            }
        }

        return (read, problems);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ReceivedHandoff> Received() => !Directory.Exists(_folder)
        ? Array.Empty<ReceivedHandoff>()
        : Directory.EnumerateFiles(_folder, "hnd-*.json").Select(AgentFiles.Read<ReceivedHandoff>).OfType<ReceivedHandoff>()
            .Where(r => IsWhole(r.Manifest)).OrderByDescending(r => r.ReceivedUtc).Select(WithMatches).ToList();

    /// <inheritdoc/>
    public bool Bind(string handoffId, string? projectId)
    {
        if (Load(handoffId) is not { } received || (projectId != null && volumes.Locate(projectId) == null))
        {
            return false;
        }

        AgentFiles.Write(FileOf(handoffId), received with { BoundProjectId = projectId });
        return true;
    }

    /// <inheritdoc/>
    public bool Forget(string handoffId)
    {
        if (Load(handoffId) == null)
        {
            return false;
        }

        File.Delete(FileOf(handoffId));
        return true;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<HandoffMatch>> CompareAsync(string handoffId, CancellationToken cancellationToken = default)
    {
        if (Load(handoffId) is not { BoundProjectId: { } projectId } received || volumes.Locate(projectId) is not { } at)
        {
            return Array.Empty<HandoffMatch>();
        }

        var matches = new List<HandoffMatch>();
        foreach (var e in received.Manifest.Evidence)
        {
            if (at.State != ProjectState.Ready)
            {
                matches.Add(new HandoffMatch(e.Reference.CheckId, "unknown", at.Problem ?? "The project is not there now."));
                continue;
            }

            var here = (await checks.ReadAsync(at, e.Inputs, ReadPriority.Background, null, cancellationToken).ConfigureAwait(false)).ToDictionary(i => i.Name, i => i.Fingerprint, StringComparer.Ordinal);

            // A name something was taken out of names no file here, so only equal contents say anything about it.
            static bool IsVague(EvidenceInput i) => Redactor.IsRedacted(i.Name) || Redactor.IsRedacted(i.Fingerprint);
            bool Fits(EvidenceInput i) => here.TryGetValue(i.Name, out var f) && f == i.Fingerprint && !(IsVague(i) && f == EvidenceChecks.Missing);
            var different = e.Inputs.Where(i => here.ContainsKey(i.Name) && !Fits(i) && !IsVague(i)).Select(i => i.Name).ToList();
            var unknown = e.Inputs.Where(i => !Fits(i) && (IsVague(i) || !here.ContainsKey(i.Name))).Select(i => i.Name).ToList();
            matches.Add(different.Count > 0 ? new HandoffMatch(e.Reference.CheckId, "different", $"Different here: {EvidenceStore.Names(different)}.")
                : unknown.Count > 0 || e.InputsOmitted > 0 || e.Inputs.Count == 0 ? new HandoffMatch(e.Reference.CheckId, "unknown", unknown.Count > 0 ? $"Cannot be told here: {EvidenceStore.Names(unknown)}." : "The handoff does not name everything it depended on.")
                : new HandoffMatch(e.Reference.CheckId, "same", $"It {(e.Reference.Outcome == EvidenceOutcome.Passed ? "passed" : "did not pass")} there on the same contents as here."));
        }

        return matches;
    }

    /// <summary>Names in what was read that its fields do not have.</summary>
    private static IEnumerable<string> Unknown(JsonNode? raw, JsonNode? typed, string at) => (raw, typed) switch
    {
        (JsonObject r, JsonObject t) => r.SelectMany(p =>
            t.FirstOrDefault(k => k.Key.Equals(p.Key, StringComparison.OrdinalIgnoreCase)) is { Key: not null } known ? Unknown(p.Value, known.Value, at + p.Key + ".")
            : p.Value == null ? Array.Empty<string>() : new[] { Short(at + p.Key) }),
        (JsonArray r, JsonArray t) => r.Zip(t).SelectMany(p => Unknown(p.First, p.Second, at)),
        _ => Array.Empty<string>(),
    };

    private static string Short(string name) => OutsideText.Line(name.Length <= 60 ? name : name[..60]);

    private static HandoffManifest? Manifest(JsonObject content)
    {
        try
        {
            return content.Deserialize<HandoffManifest>(AgentFiles.Json) is { } m && IsWhole(m) ? m : null;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Whether a file from elsewhere has every part this program goes through.</summary>
    private static bool IsWhole(HandoffManifest? m) =>
        m is { Project: { Name: not null, Marker: not null }, Work: not null, Evidence: not null, Unresolved: not null, Redactions: not null, MadeBy: not null } && AgentFiles.IsId(m.Id, "hnd-")
        && m.Evidence.All(e => e is { Reference: { CheckId: not null, ReceiptId: not null }, Inputs: not null, Numbers: not null } && e.Inputs.All(i => i is { Name: not null, Fingerprint: not null }))
        && m.Work.All(w => w is { Id: not null, DependsOn: not null }) && m.Unresolved.All(u => u is { What: not null, Why: not null });

    private ReceivedHandoff WithMatches(ReceivedHandoff received) =>
        received with { Matches = volumes.Current().Projects.Where(p => p.Marker == received.Manifest.Project.Marker).ToList() };

    private ReceivedHandoff? Load(string id) => AgentFiles.IsId(id, "hnd-") && AgentFiles.Read<ReceivedHandoff>(FileOf(id)) is { } r && IsWhole(r.Manifest) ? r : null;

    private string FileOf(string id) => Path.Combine(_folder, id + ".json");

    /// <summary>Writes a file that is not there yet; an earlier one is never replaced.</summary>
    private static string WriteNew(string folder, string name, string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        for (var i = 1; ; i++)
        {
            var file = Path.Combine(folder, name + (i == 1 ? string.Empty : $"-{i}") + ".json");
            if (File.Exists(file) && i < 1000)
            {
                continue;
            }

            using var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None));
            writer.Write(text);
            return file;
        }
    }

    private static string Safe(string text)
    {
        var name = new string(text.Take(40).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' ? c : '-').ToArray()).Trim('-', '.');
        return name.Length > 0 ? name : "project";
    }
}
