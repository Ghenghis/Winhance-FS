using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Mcp;

/// <summary>Marks a tool class of the agent contract. It is found and registered by itself, and
/// <see cref="AgentSwitch"/> can turn each of its tools off.</summary>
internal interface IAgentTools;

/// <summary>The one reply envelope of the agent contract (schema version 1).</summary>
internal static partial class Reply
{
    public const string RequestIdHelp = "Your own id for this request, returned with the reply (letters, digits, '.', '_' and '-', up to 96).";

    /// <summary>A successful or partly successful answer. Null values are left out.</summary>
    /// <param name="status">ok, queued, blocked, stale, offline, ambiguous, cancelled, unsupported, partial or failed.</param>
    /// <param name="source">live, catalog, cache or mixed.</param>
    public static string Of(
        string requestId,
        VolumeSnapshot now,
        object data,
        string status = "ok",
        string source = "live",
        string? volumeId = null,
        IEnumerable<string>? warnings = null,
        string? reasonCode = null,
        string? nextCursor = null,
        string? deltaToken = null) => Out.Json(new
        {
            schemaVersion = 1,
            requestId,
            status,
            snapshot = new { generation = now.Generation, source, volumeId, verifiedAt = Iso(now.VerifiedUtc) },
            warnings = Safe((warnings ?? Array.Empty<string>()).Select(w => w.Length > 180 ? w[..177] + "..." : w).Take(12)),
            data = Safe(data),
            nextCursor,
            reasonCode,
            deltaToken,
        });

    /// <summary>Whatever a tool read (a test's name, a note, an error), no password or key leaves in its reply.</summary>
    private static JsonNode? Safe(object value) => Redactor.WithoutSecrets(Out.Node(value));

    /// <summary>A typed error: a reason code a program can act on and one sentence for people.</summary>
    public static string Fail(string requestId, VolumeSnapshot now, string reasonCode, string message, string status = "failed") =>
        Of(IsId(requestId) ? requestId : "invalid", now, new { message }, status, reasonCode: reasonCode);

    /// <summary>A job was started or joined.</summary>
    public static string Queued(string requestId, VolumeSnapshot now, AgentJobTicket ticket, string? volumeId = null) =>
        Of(requestId, now, new { jobId = ticket.JobId, subscriptionId = ticket.SubscriptionId, joined = ticket.Joined }, "queued", volumeId: volumeId);

    /// <summary>A page of at most so many rows, or of fewer when these are too long for one reply.</summary>
    /// <param name="page">Makes a page of a number of rows.</param>
    public static T Fit<T>(int rows, Func<int, T> page)
    {
        while (true)
        {
            var made = page(rows);
            if (rows <= 1 || Out.Json(made!).Length <= ResultPager.MaxChars)
            {
                return made;
            }

            rows /= 2;
        }
    }

    /// <summary>A finished job's result as an object.</summary>
    public static JsonNode? Result(AgentJobStatus job) => job.ResultJson == null ? null : JsonNode.Parse(job.ResultJson);

    /// <summary>Whether a request id, or another opaque id a caller gives, has the contract's form.</summary>
    public static bool IsId(string? id) => id != null && IdPattern().IsMatch(id);

    public static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>SuperSpeedPlus as super_speed_plus.</summary>
    public static string Snake(Enum value) => CapitalPattern().Replace(value.ToString(), "_$0").ToLowerInvariant();

    /// <summary>A cursor only valid for the list it was made for (<paramref name="snapshot"/> names it).</summary>
    public static string WriteCursor(string snapshot, int offset) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{snapshot}:{offset}"));

    /// <summary>False when the cursor is malformed or belongs to another list; an empty one starts at 0.</summary>
    public static bool ReadCursor(string? cursor, string snapshot, out int offset)
    {
        offset = 0;
        if (string.IsNullOrEmpty(cursor))
        {
            return true;
        }

        var bytes = new byte[768];
        if (cursor.Length > 768 || !Convert.TryFromBase64String(cursor, bytes, out var length))
        {
            return false;
        }

        var text = System.Text.Encoding.UTF8.GetString(bytes, 0, length);
        var at = text.LastIndexOf(':');
        return at > 0 && text[..at] == snapshot && int.TryParse(text[(at + 1)..], out offset) && offset >= 0;
    }

    [GeneratedRegex(@"^[A-Za-z0-9._-]{1,128}\z")]
    private static partial Regex IdPattern();

    [GeneratedRegex("(?<!^)[A-Z]")]
    private static partial Regex CapitalPattern();
}
