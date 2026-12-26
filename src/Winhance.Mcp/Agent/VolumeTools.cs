using System.ComponentModel;
using ModelContextProtocol.Server;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Mcp;

/// <summary>
/// Drives, pinned projects and USB links (agent contract WF-01 to WF-04, WF-08), with drive health, ports and speeds
/// (WF-09, WF-25, WF-26). Everything is read-only; the replies share one envelope. Hardware serials and Windows' own
/// volume names are never returned.
/// </summary>
[McpServerToolType]
public sealed class VolumeTools(
    IVolumeIdentityService volumes,
    IUsbLinkService usb,
    IDriveCatalogService catalogs,
    IEvidenceStore evidence,
    IVolumeHealth? health = null,
    IPortGuide? ports = null,
    ISpeedTest? speeds = null,
    IPathAliases? names = null,
    IAccessDiagnosis? access = null) : IAgentTools
{
    [McpServerTool(Name = "volume_list", Title = "Drives by identity, connected and offline", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the user's drives by what they are, not by their letter: connected drives, and drives seen before that are " +
                 "not connected now, with when and where they were last seen and the projects the user pinned on them. match says how " +
                 "certain the identity is: unique, weak (no usable identity), ambiguous (a clone or copy) or unconfirmed (known only " +
                 "from an old catalog). Only a unique drive can hold a project you may work on. generation goes up each time a drive " +
                 "is attached or changes letter: paths read under an older number are out of date. health tells for each connected " +
                 "drive whether it may be read: healthy, watch, stop (leave it alone, it has errors) or unknown. pathAliases are the " +
                 "user's short names for folders; they stay right when the letter changes.")]
    public async Task<string> VolumeList(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("connected, offline or all.")] string scope,
        [Description("nextCursor of the previous page.")] string? cursor = null,
        [Description("Most drives per page, 1-100 (default 50).")] int limit = 50,
        [Description("deltaToken of an earlier reply: when nothing changed since, no drives are listed.")] string? since = null,
        CancellationToken cancellationToken = default)
    {
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_request_id", Reply.RequestIdHelp);
        }

        if (scope is not ("connected" or "offline" or "all"))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_scope", "scope is connected, offline or all.");
        }

        var now = volumes.Current();
        var warnings = (access?.LockedDrives() ?? Array.Empty<string>()).Select(r => $"The drive at {r} is locked by BitLocker, so which one it is cannot be told. The user unlocks it in Windows; never ask for its password or key.").ToList();
        IReadOnlyList<DriveCatalog> known = Array.Empty<DriveCatalog>();
        if (catalogs.IsAvailable)
        {
            try
            {
                known = await catalogs.RefreshListAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException)
            {
                warnings.Add("The offline drive catalogs could not be read.");
            }
        }

        var bySerial = known.GroupBy(c => c.Serial, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var aliases = names?.All() ?? Array.Empty<PathAlias>();
        var rows = now.Volumes.Select(v =>
        {
            // A catalog is matched by serial alone, so it is only claimed for a drive no other known drive shares it with.
            var catalog = v.Serial != null && v.Match == VolumeMatch.Unique && now.Volumes.Count(o => string.Equals(o.Serial, v.Serial, StringComparison.OrdinalIgnoreCase)) == 1
                ? bySerial.GetValueOrDefault(v.Serial) : null;
            return new Row(v.Id, v.Generation, v.IsOnline, Reply.Snake(v.Match), v.DisplayName, v.Root, v.LastRoot, v.LastSeenUtc, v.FileSystem, v.TotalBytes, v.Problem, catalog,
                now.Projects.Where(p => p.VolumeId == v.Id).Select(p => new { projectId = p.Id, name = p.Name, engine = p.Engine }).ToArray<object>())
            {
                Health = v.IsOnline ? health?.Of(v.Id) : null,
                Aliases = aliases.Where(a => a.VolumeId == v.Id).ToList(),
            };
        }).ToList();
        rows.AddRange(known
            .Where(c => !now.Volumes.Any(v => string.Equals(v.Serial, c.Serial, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new Row("cat-" + VolumeIdentityService.Hash(c.Serial.ToUpperInvariant()), 0, false, Reply.Snake(VolumeMatch.Unconfirmed), c.Label.Length > 0 ? c.Label : "Drive", null, c.Root, c.LastSeenUtc, c.FileSystem, c.TotalBytes,
                "Known only from an older catalog.", c, Array.Empty<object>())));
        rows = rows.Where(r => scope == "all" || r.Online == (scope == "connected")).ToList();

        var token = VolumeIdentityService.Hash(scope + string.Join('|', rows.Select(r => $"{r.Id},{r.Generation},{r.Online},{r.Match},{r.Name},{r.Catalog?.BuiltUtc.Ticks},{r.Projects.Length},{r.Health?.State},{r.Health?.RetryEvents},{r.Health?.ErrorEvents},{string.Join(';', r.Aliases.Select(a => a.Name + a.RelativePath))}")));
        if (!Reply.ReadCursor(cursor, token, out var offset))
        {
            return Reply.Fail(requestId, volumes.Current(), "stale_cursor", "The drives changed since that page. Start again without a cursor.");
        }

        var unchanged = since == token;
        var size = Math.Clamp(limit, 1, 100);
        var page = unchanged ? new List<Row>() : rows.Skip(offset).Take(size).ToList();
        if (health == null)
        {
            warnings.Add("Drive health is not watched by this version, so ioState is unknown.");
        }

        return Reply.Of(
            requestId,
            now,
            new
            {
                total = rows.Count,
                volumes = page.Select(r => new
                {
                    volumeId = r.Id,
                    generation = r.Generation,
                    status = r.Online ? "online" : "offline",
                    match = r.Match,
                    aliases = new[] { r.Name },
                    rootRef = r.Id + ":",
                    root = r.Root,
                    lastRoot = r.Online ? null : r.LastRoot,
                    lastSeen = Reply.Iso(r.LastSeen),
                    fileSystem = r.FileSystem,
                    size = r.TotalBytes > 0 ? Out.Size(r.TotalBytes) : null,
                    catalogFiles = r.Catalog?.Files,
                    catalogAgeSeconds = Age(r.Catalog),
                    problem = r.Problem,
                    projects = r.Projects.Length > 0 ? r.Projects : null,
                    pathAliases = r.Aliases.Count > 0 ? r.Aliases.Select(a => new { name = "@" + a.Name, rootRef = $"{a.VolumeId}:{a.RelativePath.Replace('\\', '/')}" }) : null,
                }),
                conflicts = rows.Where(r => r.Match == "ambiguous").Select(r => r.Id),
                catalogAgeSeconds = known.Select(Age).DefaultIfEmpty(null).Max(),
                health = page.Where(r => r.Online).Select(r => new
                {
                    volumeId = r.Id,
                    ioState = Reply.Snake(r.Health?.State ?? VolumeIoState.Unknown),
                    retryEvents = r.Health?.RetryEvents,
                    errorEvents = r.Health?.ErrorEvents,
                    reason = r.Health?.State == VolumeIoState.Healthy ? null : r.Health?.Reason,
                }),
                capabilities = AgentToolCatalog.On,
                disabled = AgentToolCatalog.Off.Count > 0 ? AgentToolCatalog.Off : null,
            },
            source: known.Count > 0 ? "mixed" : "live",
            warnings: warnings,
            nextCursor: !unchanged && offset + page.Count < rows.Count ? Reply.WriteCursor(token, offset + page.Count) : null,
            reasonCode: unchanged ? "unchanged" : null,
            deltaToken: token);
    }

    [McpServerTool(Name = "project_brief", Title = "Where a pinned project stands", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds a project the user pinned in Winhance-FS, on whatever letter its drive has now, and says whether it can be " +
                 "worked on: its path, branch, commit, what stops it and the next step. A path is only given when the drive and the " +
                 "project are certain; never use a remembered path when there is none. Get project ids from volume_list. Small and " +
                 "fast: no folder is scanned.")]
    public string Brief(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The projectId from volume_list.")] string projectId,
        [Description("summary, or delta to be told what changed since the token in since.")] string detail,
        [Description("deltaToken of an earlier brief of this project.")] string? since = null)
    {
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_request_id", Reply.RequestIdHelp);
        }

        if (detail is not ("summary" or "delta"))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_detail", "detail is summary or delta.");
        }

        var now = volumes.Current();
        if (ProjectBrief.Read(volumes, projectId, since, access == null ? null : access.LockedDrives) is not { } brief)
        {
            return Reply.Fail(requestId, volumes.Current(), "unknown_project", "No pinned project has that id. volume_list shows them; the user pins projects in Winhance-FS > Drive library.");
        }

        var at = brief.Location;
        return Reply.Of(
            requestId,
            now,
            new
            {
                status = Reply.Snake(at.State),
                name = at.Project.Name,
                engine = at.Project.Engine,
                rootRef = $"{at.Project.VolumeId}:{at.Project.RelativePath.Replace('\\', '/')}",
                path = at.Path,
                branch = brief.Branch,
                commit = brief.Commit?[..Math.Min(brief.Commit.Length, 12)],
                changed = brief.Changed,
                blockers = at.Problem == null ? Array.Empty<string>() : new[] { at.Problem },
                nextAction = brief.NextAction,
                evidenceRefs = evidence.Of(projectId).Where(r => r.Outcome == EvidenceOutcome.Passed).Take(5).Select(r => r.Id),
            },
            status: at.State switch
            {
                ProjectState.Ready => "ok",
                ProjectState.Offline => "offline",
                ProjectState.Ambiguous => "ambiguous",
                _ => "blocked",
            },
            source: at.State == ProjectState.Offline ? "cache" : "live",
            volumeId: at.Project.VolumeId,
            reasonCode: at.State == ProjectState.Ready ? null : Reply.Snake(at.State),
            deltaToken: brief.Token);
    }

    [McpServerTool(Name = "usb_diagnose", Title = "Why an external drive is slow", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Explains a connected drive's USB link: the hubs between it and the PC, the speed class it runs at, the class its " +
                 "enclosure can do, which of the two is the limit and one thing to try. Passive: nothing is written, reset or " +
                 "speed-tested. super_speed_plus does not tell 10 from 20 Gbps. port has the user's own name for the socket when they " +
                 "gave one; where an unnamed socket is on the case is not known. measured is the user's last speed test since the drive " +
                 "was connected, in MB/s read; it is not the link's signalling rate.")]
    public string Usb(
        [Description(Reply.RequestIdHelp)] string requestId,
        [Description("The volumeId from volume_list.")] string volumeId)
    {
        if (!Reply.IsId(requestId))
        {
            return Reply.Fail(requestId, volumes.Current(), "invalid_request_id", Reply.RequestIdHelp);
        }

        var now = volumes.Current();
        var volume = now.Volumes.FirstOrDefault(v => v.Id == volumeId);
        if (volume == null)
        {
            return Reply.Fail(requestId, volumes.Current(), "unknown_volume", "No drive has that id. Get ids from volume_list.");
        }

        if (!volume.IsOnline)
        {
            return Reply.Fail(requestId, volumes.Current(), "offline", $"{volume.DisplayName} is not connected.", "offline");
        }

        if (usb.Diagnose(volumeId) is not { } link)
        {
            return Reply.Fail(requestId, volumes.Current(), "disk_unknown", "Windows does not say which disk this drive is on.", "unsupported");
        }

        var state = health?.Of(volumeId);
        var seen = ports?.Read().Ports;
        var port = seen?.FirstOrDefault(p => p.VolumeIds.Contains(volumeId));
        var faster = port == null ? null : seen!.Where(p => p is { OnThePc: true, Name.Length: > 0, Drives.Count: 0 } && p.Fastest > link.Negotiated).Take(3).Select(p => p.Name).ToList();
        var measured = speeds?.Last(volumeId);
        return Reply.Of(
            requestId,
            now,
            new
            {
                controller = link.Controller,
                hubChain = link.Hubs.Select(h => new { id = h.Id, name = h.Name, port = h.Port, onThePc = h.IsRoot }),
                negotiatedClass = Reply.Snake(link.Negotiated),
                advertisedClass = Reply.Snake(link.Advertised),
                bottleneck = link.Bottleneck,
                sharedWith = link.SharedWith.Count > 0 ? link.SharedWith : null,
                recommendation = link.Recommendation,
                health = state == null ? null : new { ioState = Reply.Snake(state.State), retryEvents = state.RetryEvents, errorEvents = state.ErrorEvents, reason = state.Reason },
                port = port == null ? null : new { name = port.Name.Length > 0 ? port.Name : null, number = port.Number, onThePc = port.OnThePc, fastestSeen = Reply.Snake(port.Fastest), othersOnController = port.Load },
                fasterSockets = faster is { Count: > 0 } ? faster : null,
                measured = measured == null ? null : new { readMBps = measured.ReadMBps, takenAt = Reply.Iso(measured.TakenUtc), notes = measured.Notes },
            },
            status: link.Bottleneck == "not_usb" ? "unsupported" : "ok",
            volumeId: volumeId,
            warnings: link.Bottleneck == "unknown" ? new[] { "Windows did not report every part of this link." } : null,
            reasonCode: link.Bottleneck == "not_usb" ? "not_usb" : null);
    }

    private sealed record Row(string Id, int Generation, bool Online, string Match, string Name, string? Root, string LastRoot, DateTime LastSeen, string FileSystem, long TotalBytes, string? Problem, DriveCatalog? Catalog, object[] Projects)
    {
        public VolumeHealth? Health { get; init; }

        public IReadOnlyList<PathAlias> Aliases { get; init; } = Array.Empty<PathAlias>();
    }

    private static long? Age(DriveCatalog? catalog) => catalog == null ? null : Math.Max(0, (long)(DateTime.UtcNow - catalog.BuiltUtc).TotalSeconds);
}
