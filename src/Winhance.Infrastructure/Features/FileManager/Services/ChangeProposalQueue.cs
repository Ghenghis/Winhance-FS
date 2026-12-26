using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// The assistant proposal queue (plan D8, see <see cref="IChangeProposalQueue"/>): one JSON file per proposal in
/// <c>%LOCALAPPDATA%\Winhance\proposals</c> (<c>WINHANCE_FS_PROPOSALS</c> sets another folder). Files are written
/// whole (a temporary file, then renamed), so a reader never sees half a proposal. Shared by the app and the MCP
/// server; neither changes the proposed items here.
/// </summary>
public sealed partial class ChangeProposalQueue : IChangeProposalQueue
{
    /// <summary>How long a proposal can be approved unless told otherwise.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromHours(24);

    /// <summary>Longest reason kept.</summary>
    public const int MaxReasonLength = 500;

    /// <summary>Decided proposals older than this are removed from the queue by <see cref="Prune"/>.</summary>
    public static readonly TimeSpan KeepDecided = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly Func<DateTime> _utcNow;
    private readonly IVolumeGuard? _guard;
    private readonly object _gate = new();

    /// <param name="folder">The queue folder; <see cref="DefaultFolder"/> when null.</param>
    /// <param name="utcNow">The time now (tests).</param>
    /// <param name="lifetime">How long a proposal can be approved; 24 hours when null.</param>
    /// <param name="guard">Refuses items on a drive that is not the one they are meant for; no such check when null.</param>
    public ChangeProposalQueue(string? folder = null, Func<DateTime>? utcNow = null, TimeSpan? lifetime = null, IVolumeGuard? guard = null)
    {
        _guard = guard;
        Folder = Path.GetFullPath(folder ?? DefaultFolder());
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        Lifetime = lifetime ?? DefaultLifetime;
    }

    /// <inheritdoc/>
    public string Folder { get; }

    /// <inheritdoc/>
    public TimeSpan Lifetime { get; }

    /// <summary>
    /// <c>WINHANCE_FS_PROPOSALS</c>, else <c>proposals</c> in the app's data folder: <c>%LOCALAPPDATA%\Winhance\proposals</c>,
    /// or beside the program in portable mode (plan D14; a portable copy watched the PC's own queue before).
    /// </summary>
    public static string DefaultFolder() =>
        Environment.GetEnvironmentVariable("WINHANCE_FS_PROPOSALS") is { Length: > 0 } custom
            ? Environment.ExpandEnvironmentVariables(custom)
            : Winhance.Core.Features.Common.Helpers.AppDataPaths.InRoot("proposals");

    /// <summary>Whether <paramref name="id"/> has the form of a proposal id (so it can never name another file).</summary>
    public static bool IsId(string? id) => id != null && IdPattern().IsMatch(id);

    /// <inheritdoc/>
    public ProposalSubmitResult Submit(ProposedChangeKind kind, IReadOnlyList<ProposedItem> items, string reason, string? client = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var (accepted, refused) = ChangeProposalRules.CheckRequest(kind, items, Folder);
        if (_guard != null)
        {
            var checkedItems = accepted.Select(c => (Item: c, Problem: ProposalVolumes.Problem(_guard, c.Path, c.Target))).ToList();
            accepted = checkedItems.Where(c => c.Problem == null).Select(c => c.Item).ToList();
            refused = refused.Concat(checkedItems.Where(c => c.Problem != null).Select(c => new RefusedChange(c.Item.Path, c.Item.To, c.Problem!))).ToList();
        }

        var changes = accepted
            .Select((c, i) => new ProposedChange(i + 1, kind, c.Path, c.To, c.Target, c.IsFolder)
            {
                RealPath = ChangeProposalRules.Behind(c.Path),
                RealTarget = c.Target == null ? null : ChangeProposalRules.Behind(c.Target),
            })
            .ToList();
        if (changes.Count == 0)
        {
            return new ProposalSubmitResult(null, changes, refused);
        }

        var now = _utcNow();
        var text = (reason ?? string.Empty).Trim();
        var proposal = new ChangeProposal(
            NewId(now),
            kind,
            text.Length > MaxReasonLength ? text[..MaxReasonLength] : text,
            string.IsNullOrWhiteSpace(client) ? null : client.Trim()[..Math.Min(client.Trim().Length, 100)],
            now,
            now + Lifetime,
            changes,
            refused)
        {
            Volumes = _guard == null ? null : ProposalVolumes.Of(_guard, changes),
        };
        Save(proposal);
        return new ProposalSubmitResult(proposal, changes, refused);
    }

    /// <inheritdoc/>
    public IReadOnlyList<ChangeProposal> List()
    {
        if (!Directory.Exists(Folder))
        {
            return Array.Empty<ChangeProposal>();
        }

        var list = new List<ChangeProposal>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*.json"))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (IsId(id) && Read(file) is { } proposal)
            {
                list.Add(proposal);
            }
        }

        return list.OrderByDescending(p => p.CreatedUtc).ThenByDescending(p => p.Id, StringComparer.Ordinal).ToList();
    }

    /// <inheritdoc/>
    public ChangeProposal? Load(string id) => IsId(id) ? Read(FileOf(id)) : null;

    /// <inheritdoc/>
    public void Save(ChangeProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        if (!IsId(proposal.Id))
        {
            throw new ArgumentException("Not a proposal id.", nameof(proposal));
        }

        lock (_gate)
        {
            Directory.CreateDirectory(Folder);
            var file = FileOf(proposal.Id);
            var tmp = file + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(proposal, Json));
            File.Move(tmp, file, overwrite: true);
        }
    }

    /// <summary>
    /// Marks pending proposals past their time as expired (and writes them back). Returns the ones it marked.
    /// </summary>
    public IReadOnlyList<ChangeProposal> ExpireOld()
    {
        var now = _utcNow();
        var expired = new List<ChangeProposal>();
        foreach (var proposal in List().Where(p => p.IsExpiredAt(now)))
        {
            var marked = proposal with
            {
                State = ProposalState.Expired,
                DecidedUtc = now,
                Summary = "Expired before it was approved; nothing was changed.",
                Changes = proposal.Changes.Select(c => c with { Outcome = ProposedChangeOutcome.NotTicked }).ToList(),
            };
            try
            {
                Save(marked);
                expired.Add(marked);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Tried again on the next look; it can no longer be approved either way.
            }
        }

        return expired;
    }

    /// <summary>Removes decided proposals older than <see cref="KeepDecided"/> (and stray temporary files).</summary>
    public int Prune()
    {
        if (!Directory.Exists(Folder))
        {
            return 0;
        }

        var now = _utcNow();
        var removed = 0;
        foreach (var proposal in List().Where(p => p.State != ProposalState.Pending && (p.DecidedUtc ?? p.CreatedUtc) < now - KeepDecided))
        {
            try
            {
                File.Delete(FileOf(proposal.Id));
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        foreach (var tmp in Directory.EnumerateFiles(Folder, "*.tmp"))
        {
            try
            {
                if (File.GetLastWriteTimeUtc(tmp) < now - TimeSpan.FromHours(1))
                {
                    File.Delete(tmp);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return removed;
    }

    private string FileOf(string id) => Path.Combine(Folder, id + ".json");

    private static ChangeProposal? Read(string file)
    {
        try
        {
            var proposal = JsonSerializer.Deserialize<ChangeProposal>(File.ReadAllText(file), Json);
            proposal = proposal == null ? null : proposal with { Refused = proposal.Refused ?? Array.Empty<RefusedChange>() };
            return proposal != null && WholeValue.Is(proposal) && IsId(proposal.Id)
                && string.Equals(proposal.Id, Path.GetFileNameWithoutExtension(file), StringComparison.OrdinalIgnoreCase)
                ? proposal
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static string NewId(DateTime now) => $"{now:yyyyMMdd-HHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";

    [GeneratedRegex("^[0-9]{8}-[0-9]{6}-[0-9a-f]{6}$")]
    private static partial Regex IdPattern();
}
