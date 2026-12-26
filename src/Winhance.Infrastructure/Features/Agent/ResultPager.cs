using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>One page of a result.</summary>
/// <param name="Data">The result with its lists cut to this page; null when the cursor was refused.</param>
/// <param name="NextCursor">Gets the next page; null on the last one.</param>
/// <param name="DeltaToken">Names the whole result: given back as <c>since</c>, nothing is listed while it is the same.</param>
/// <param name="Problem">"invalid_cursor" (not one of ours), "foreign_cursor" (of another request), "stale_cursor" (that
/// result is not kept any more), "unchanged", or null.</param>
public sealed record ResultPage(JsonObject? Data, string? NextCursor, string? DeltaToken, string? Problem)
{
    public bool IsRefused => Data == null;
}

/// <summary>
/// Bounded pages for any tool (WF-07). A tool hands over its whole <c>data</c>; every list in it, or in an object
/// directly in it, is cut to the page. The rest is kept in a file for an hour, so the next page is of the same moment
/// even when the disk has changed or another process answers. A cut page says so under <c>page</c>: the totals, where it
/// starts, how many it holds and whether the limit or the size of the reply cut it.
/// </summary>
public sealed class ResultPager(string? folder = null, Func<DateTime>? clock = null)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 100;

    /// <summary>The largest page in characters; fewer rows are given when they are longer.</summary>
    public const int MaxChars = 48 * 1024;

    public static readonly TimeSpan Keep = TimeSpan.FromHours(1);

    private readonly string _folder = folder ?? AgentFiles.Folder("pages");
    private readonly Func<DateTime> _clock = clock ?? (() => DateTime.UtcNow);

    /// <summary>The first page.</summary>
    /// <param name="scope">The tool and everything it was asked, so that its cursors fit no other request.</param>
    /// <param name="since">The <see cref="ResultPage.DeltaToken"/> of an earlier answer to the same request.</param>
    public ResultPage First(string scope, object data, int limit = DefaultLimit, string? since = null)
    {
        var all = JsonSerializer.SerializeToNode(data, AgentFiles.Results) as JsonObject ?? throw new ArgumentException("A result is an object.", nameof(data));
        var id = AgentFiles.Hash(scope + "\n" + all.ToJsonString());
        if (since == id)
        {
            foreach (var (_, list) in Lists(all))
            {
                list.Clear();
            }

            return new ResultPage(all, null, id, "unchanged");
        }

        var page = Cut(all, id, 0, limit);
        if (page.NextCursor != null)
        {
            Save(id, new Kept(AgentFiles.Hash(scope), _clock(), all));
        }

        return page;
    }

    /// <summary>The page a cursor names.</summary>
    public ResultPage Next(string scope, string cursor, int limit = DefaultLimit)
    {
        if (Parse(cursor) is not { } at)
        {
            return new ResultPage(null, null, null, "invalid_cursor");
        }

        var kept = AgentFiles.Read<Kept>(FileOf(at.Id));
        return kept?.Data == null || _clock() - kept.SavedUtc > Keep ? new ResultPage(null, null, null, "stale_cursor")
            : kept.Scope != AgentFiles.Hash(scope) ? new ResultPage(null, null, null, "foreign_cursor")
            : Cut(kept.Data, at.Id, at.Offset, limit);
    }

    /// <summary>What a refused cursor means, for people.</summary>
    public static string Explain(string? problem) => problem switch
    {
        "foreign_cursor" => "That cursor belongs to another request. Give the same arguments as for the first page, or start without a cursor.",
        "stale_cursor" => "That list is not kept any more. Start again without a cursor.",
        _ => "That is not a cursor. Use nextCursor exactly as it was given, or leave it out.",
    };

    private static ResultPage Cut(JsonObject all, string id, int offset, int limit)
    {
        var size = Math.Clamp(limit, 1, MaxLimit);
        var bySize = false;
        while (true)
        {
            var data = (JsonObject)all.DeepClone();
            var totals = new JsonObject();
            var (more, shown) = (false, 0);
            foreach (var (name, list) in Lists(data))
            {
                var total = list.Count;
                var rows = list.Skip(offset).Take(size).Select(r => r?.DeepClone()).ToArray();
                list.Clear();
                foreach (var row in rows)
                {
                    list.Add(row);
                }

                totals[name] = total;
                more |= offset + size < total;
                shown = Math.Max(shown, rows.Length);
            }

            if (more || offset > 0)
            {
                data["page"] = new JsonObject { ["totals"] = totals, ["from"] = offset, ["shown"] = shown, ["truncatedBy"] = !more ? "nothing" : bySize ? "size" : "limit" };
            }

            if (size > 1 && data.ToJsonString().Length > MaxChars)
            {
                (size, bySize) = (size / 2, true);
                continue;
            }

            return new ResultPage(data, more ? Convert.ToBase64String(Encoding.ASCII.GetBytes($"p1:{id}:{offset + size}")) : null, id, null);
        }
    }

    /// <summary>The lists of a result and of the objects directly in it, by name ("files", "manifest.evidence").</summary>
    private static List<(string Name, JsonArray List)> Lists(JsonObject data) => data
        .SelectMany(p => p.Value switch
        {
            JsonArray list => new[] { (p.Key, list) },
            JsonObject inner => inner.Where(i => i.Value is JsonArray).Select(i => ($"{p.Key}.{i.Key}", (JsonArray)i.Value!)),
            _ => Array.Empty<(string, JsonArray)>(),
        })
        .ToList();

    private static (string Id, int Offset)? Parse(string? cursor)
    {
        var bytes = new byte[256];
        if (cursor is not { Length: > 0 and <= 256 } || !Convert.TryFromBase64String(cursor, bytes, out var length))
        {
            return null;
        }

        var parts = Encoding.ASCII.GetString(bytes, 0, length).Split(':');
        return parts is ["p1", { Length: 20 } id, var at] && AgentFiles.IsId("pg-" + id, "pg-") && int.TryParse(at, out var offset) && offset > 0 ? (id, offset) : null;
    }

    private void Save(string id, Kept kept)
    {
        ExclusiveFile.Retry(() => AgentFiles.Write(FileOf(id), kept));
        foreach (var old in Directory.EnumerateFiles(_folder, "pg-*.json").Where(f => _clock() - File.GetLastWriteTimeUtc(f) > Keep).ToList())
        {
            File.Delete(old);
        }
    }

    private string FileOf(string id) => Path.Combine(_folder, "pg-" + id + ".json");

    private sealed record Kept(string Scope, DateTime SavedUtc, JsonObject Data);
}
