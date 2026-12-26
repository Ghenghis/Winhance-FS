using System.ComponentModel;
using System.Text;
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
    SearchIndexHolder index,
    IVolumeHealth? health = null,
    IPortGuide? ports = null,
    ISpeedTest? speeds = null,
    IPathAliases? names = null,
    IAccessDiagnosis? access = null) : IAgentTools
{
    /// <summary>The most a project brief takes, whatever its names are (agent contract WF-04).</summary>
    private const int MaxBriefBytes = 2048;

    [McpServerTool(Name = "volume_list", Title = "Drives by identity, connected and offline", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the user's drives by what they are, not by their letter: connected drives, and drives seen before that are " +
                 "not connected now, with when and where they were last seen and the projects the user pinned on them. match says how " +
                 "certain the identity is: unique, weak (no usable identity), ambiguous (a clone or copy) or unconfirmed (known only " +
                 "from an old catalog). Only a unique drive can hold a project you may work on. generation goes up each time a drive " +
                 "is attached or changes letter: paths read under an older number are out of date. role is windows, internal or external. " +
                 "health tells for each connected drive whether it may be read: healthy, watch, stop (leave it alone, it has errors) or " +
                 "unknown. pathAliases are the user's short names for folders; they stay right when the letter changes, and " +
                 "access_diagnose, project_inventory and storage_plan take them in place of a rootRef (@games/Harbor). The first page also " +
                 "tells what this server may do (permissions), what is turned off (disabled) and which services are missing.")]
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
                Role = v.Role,
                Device = v.Model,
                LastFour = v.LastFour,
                Health = v.IsOnline ? health?.Of(v.Id) : null,
                Aliases = aliases.Where(a => a.VolumeId == v.Id).ToList(),
            };
        }).ToList();
        rows.AddRange(known
            .Where(c => !now.Volumes.Any(v => string.Equals(v.Serial, c.Serial, StringComparison.OrdinalIgnoreCase)))
            .Select(c => new Row("cat-" + VolumeIdentityService.Hash(c.Serial.ToUpperInvariant()), 0, false, Reply.Snake(VolumeMatch.Unconfirmed), c.Label.Length > 0 ? c.Label : "Drive", null, c.Root, c.LastSeenUtc, c.FileSystem, c.TotalBytes,
                "Known only from an older catalog.", c, Array.Empty<object>()) { LastFour = c.Serial.Length >= 4 ? c.Serial[^4..] : null }));
        rows = rows.Where(r => scope == "all" || r.Online == (scope == "connected")).ToList();

        var token = VolumeIdentityService.Hash(scope + string.Join('|', rows.Select(r => $"{r.Id},{r.Generation},{r.Online},{r.Match},{r.Name},{r.Catalog?.BuiltUtc.Ticks},{r.Projects.Length},{r.Health?.State},{r.Health?.RetryEvents},{r.Health?.ErrorEvents},{string.Join(';', r.Aliases.Select(a => a.Name + a.RelativePath))}")));
        if (!Reply.ReadCursor(cursor, token, out var offset))
        {
            return Reply.Fail(requestId, volumes.Current(), "stale_cursor", "The drives changed since that page. Start again without a cursor.");
        }

        var unchanged = since == token;
        var size = Math.Clamp(limit, 1, 100);
        var page = unchanged ? new List<Row>() : rows.Skip(offset).Take(size).ToList();
        var first = offset == 0 && !unchanged;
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
                    role = Reply.Snake(r.Role),
                    device = r.Device.Length > 0 ? r.Device : null,
                    lastFour = r.LastFour,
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
                permissions = !first ? null : new
                {
                    administrator = Environment.IsPrivilegedProcess,
                    changesFiles = false,
                    proposes = AgentToolCatalog.Proposals,
                    approval = "Only the user approves, in the Winhance-FS app.",
                },
                missing = first && Missing() is { } service ? new[] { service } : null,
            },
            source: known.Count > 0 ? "mixed" : "live",
            warnings: warnings,
            nextCursor: !unchanged && offset + page.Count < rows.Count ? Reply.WriteCursor(token, offset + page.Count) : null,
            reasonCode: unchanged ? "unchanged" : null,
            deltaToken: token);
    }

    /// <summary>What the search tools lack, so that a client does not take their silence for "nothing there".</summary>
    private object? Missing() =>
        !index.Engine.IsAvailable ? new { service = "search_engine", means = "nexus_core.dll is not beside the server: the search tools and the drive catalogs give nothing." }
        : !File.Exists(index.Engine.IndexFilePath) ? new { service = "search_index", means = "No drive is indexed yet: search_files finds only files of catalogued drives, and folder_sizes and largest_files have nothing. The user builds it in Winhance-FS > File Manager > Search." }
        : null;

    [McpServerTool(Name = "project_brief", Title = "Where a pinned project stands", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds a project the user pinned in Winhance-FS, on whatever letter its drive has now, and says whether it can be " +
                 "worked on: its path, branch, commit, what stops it and the next step. A path is only given when the drive and the " +
                 "project are certain and the drive may be used; never use a remembered path when there is none. checks is the last " +
                 "result of its newest checks (evidence_lookup says whether one still holds). With since, changed names what differs: the " +
                 "drive, location, branch, commit, staged files, dependency files, recorded checks and drive health; edits that are not " +
                 "staged are not looked at. Get project ids from volume_list. Small and fast: no folder is scanned.")]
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
        if (ProjectBrief.Read(volumes, projectId, since, health, evidence, access == null ? null : access.LockedDrives) is not { } brief)
        {
            return Reply.Fail(requestId, volumes.Current(), "unknown_project", "No pinned project has that id. volume_list shows them; the user pins projects in Winhance-FS > Drive library.");
        }

        // Long names leave room for less: first the checks go, then the path, which is the drive's root and rootRef together.
        foreach (var checks in new[] { 5, 0 })
        {
            if (Answer(checks, withPath: true) is var text && Encoding.UTF8.GetByteCount(text) <= MaxBriefBytes)
            {
                return text;
            }
        }

        return Answer(0, withPath: false);

        string Answer(int checks, bool withPath)
        {
            var at = brief.Location;
            var recent = brief.Checks.Take(checks).ToList();
            var warnings = new List<string>();
            if (!brief.IsCompared && (since != null || detail == "delta"))
            {
                warnings.Add("since is not the deltaToken of an earlier brief, so what changed is not known.");
            }

            if (!withPath && at.Path != null)
            {
                warnings.Add("The path is too long for a brief: it is root of volume_list and the folder in rootRef.");
            }

            return Reply.Of(
                requestId,
                now,
                new
                {
                    status = brief.Paused == null ? Reply.Snake(at.State) : "paused",
                    name = Short(at.Project.Name, 60),
                    engine = at.Project.Engine,
                    rootRef = $"{at.Project.VolumeId}:{at.Project.RelativePath.Replace('\\', '/')}",
                    path = withPath && brief.Paused == null ? at.Path : null,
                    branch = brief.Branch == null ? null : Short(brief.Branch, 100),
                    commit = brief.Commit?[..Math.Min(brief.Commit.Length, 12)],
                    changed = brief.Changed,
                    blockers = (at.Problem ?? brief.Paused) is { } problem ? new[] { Short(problem, 300) } : Array.Empty<string>(),
                    nextAction = brief.NextAction,
                    evidenceRefs = recent.Where(r => r.Outcome == EvidenceOutcome.Passed).Select(r => r.Id),
                    checks = recent.Count == 0 ? null : recent.Select(r => new { check = Short(r.CheckId, 60), outcome = Reply.Snake(r.Outcome), at = Reply.Iso(r.EndedUtc) }),
                },
                status: at.State switch
                {
                    ProjectState.Ready => brief.Paused == null ? "ok" : "blocked",
                    ProjectState.Offline => "offline",
                    ProjectState.Ambiguous => "ambiguous",
                    _ => "blocked",
                },
                source: at.State == ProjectState.Offline ? "cache" : "live",
                volumeId: at.Project.VolumeId,
                warnings: warnings,
                reasonCode: brief.Paused != null ? "pause_io" : at.State == ProjectState.Ready ? null : Reply.Snake(at.State),
                deltaToken: brief.Token);
        }

        static string Short(string text, int most) => text.Length <= most ? text : text[..(most - 3)] + "...";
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
            return volumeId?.StartsWith("cat-", StringComparison.Ordinal) == true
                ? Reply.Fail(requestId, volumes.Current(), "offline", "That drive is known only from its catalog and is not connected.", "offline")
                : Reply.Fail(requestId, volumes.Current(), "unknown_volume", "No drive has that id. Get ids from volume_list.");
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
        public VolumeRole Role { get; init; } = VolumeRole.External; // only such drives are catalogued

        public string Device { get; init; } = string.Empty;

        public string? LastFour { get; init; }

        public VolumeHealth? Health { get; init; }

        public IReadOnlyList<PathAlias> Aliases { get; init; } = Array.Empty<PathAlias>();
    }

    private static long? Age(DriveCatalog? catalog) => catalog == null ? null : Math.Max(0, (long)(DateTime.UtcNow - catalog.BuiltUtc).TotalSeconds);
}
