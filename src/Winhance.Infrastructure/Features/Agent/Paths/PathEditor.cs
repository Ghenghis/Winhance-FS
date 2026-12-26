using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>One typed change of one field.</summary>
/// <param name="Id">Names the field for people and tools; the same in every audit.</param>
/// <param name="At">Its address, and after the change (a renamed row changes the addresses inside it).</param>
/// <param name="Before">A hash of the whole value it must have, and of the one it gets. Values themselves are not kept: they
/// can hold more than a path.</param>
/// <param name="Spans">The pieces that are replaced.</param>
internal sealed record PathEdit(string Id, string At, string AtAfter, string Before, string After, IReadOnlyList<PathSpan> Spans)
{
    public bool Equals(PathEdit? other) => other != null && (Id, At, AtAfter, Before, After) == (other.Id, other.At, other.AtAfter, other.Before, other.After) && Spans.SequenceEqual(other.Spans);

    public override int GetHashCode() => HashCode.Combine(Id, After);
}

/// <summary>A field that names an old folder: with the edit that fixes it, or why there is none.</summary>
internal sealed record PathFinding(string Id, string At, PathMove Move, string Written, PathEdit? Edit, string? WhyNoFix);

/// <summary>
/// Finds old folders in a text and makes the changed text. A change is only offered when reading the result again shows
/// exactly the wanted values and nothing else changed, and when taking it back gives the same text, character by character.
/// </summary>
internal static class PathEditor
{
    private const string RowKey = "~key";

    /// <summary>An address for people.</summary>
    public static string Show(string address) => address.Replace(RowKey, " (name)", StringComparison.Ordinal).Replace("~json", string.Empty, StringComparison.Ordinal);

    /// <summary>The fields that name an old folder, each with its edit or why there is none.</summary>
    /// <param name="otherRows">The keys of the other rows of the same table.</param>
    public static IReadOnlyList<PathFinding> Find(PathPlace place, PathText text, IReadOnlyList<(PathMove Move, PathMatcher Matcher)> moves, IReadOnlyCollection<string>? otherRows = null)
    {
        var fields = PathFields.Read(place.Format, text.Text);
        var twice = fields.GroupBy(f => f.Address, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        var spans = new SortedDictionary<int, IReadOnlyList<PathSpan>>();
        var found = new SortedDictionary<int, (PathMove Move, string Written, string? Why)>();
        for (var i = 0; i < fields.Count; i++)
        {
            foreach (var (move, matcher) in moves)
            {
                var exact = matcher.Find(fields[i].Value);
                if (exact.Count == 0 && matcher.Mention(fields[i].Value) is not { })
                {
                    continue;
                }

                var why = move.WhyNoFix
                    ?? (exact.Count == 0 ? "It is part of a longer text or of another folder's name. Look at it and change it yourself."
                        : twice.Contains(fields[i].Address) ? "The file has this setting twice."
                        : place.Format == PathFormat.Text && exact.Count > 1 ? $"It is there {exact.Count} times. Change it yourself."
                        : null);
                found[i] = (move, exact.Count > 0 ? exact[0].Old : matcher.Mention(fields[i].Value)!, why);
                if (why == null)
                {
                    spans[i] = exact;
                }

                break;
            }
        }

        if (place.Source == "unity_hub")
        {
            AddParents(fields, found, spans);
        }

        DropTaken(fields, found, spans, otherRows);
        var changed = Change(place.Format, text.Text, fields, spans);
        if (spans.Count > 0 && changed == null)
        {
            foreach (var i in spans.Keys)
            {
                found[i] = found[i] with { Why = "It is written in an unusual way. Change it yourself." };
            }
        }

        return found.Select(f =>
        {
            var field = fields[f.Key];
            var id = "ref-" + AgentFiles.Hash(string.Join('|', place.File.ToUpperInvariant(), text.Row, field.Address));
            var edit = f.Value.Why == null
                ? new PathEdit(id, field.Address, changed!.Value.Fields[f.Key].Address, AgentFiles.Hash(field.Value), AgentFiles.Hash(changed.Value.Fields[f.Key].Value), spans[f.Key])
                : null;
            return new PathFinding(id, field.Address, f.Value.Move, f.Value.Written, edit, f.Value.Why);
        }).ToList();
    }

    /// <summary>The text with these edits made (<paramref name="back"/>: taken back); null when a field is not as they expect.</summary>
    public static string? Apply(PathFormat format, string text, IReadOnlyList<PathEdit> edits, bool back = false)
    {
        var fields = PathFields.Read(format, text);
        var spans = new SortedDictionary<int, IReadOnlyList<PathSpan>>();
        foreach (var edit in edits)
        {
            if (At(fields, back ? edit.AtAfter : edit.At, back ? edit.After : edit.Before) is not { } index)
            {
                return null;
            }

            spans[index] = back ? PathMatcher.Inverse(edit.Spans) : edit.Spans;
        }

        var changed = Change(format, text, fields, spans);
        return changed is { } c && edits.All(e => At(c.Fields, back ? e.At : e.AtAfter, back ? e.Before : e.After) != null) ? c.Text : null;
    }

    /// <summary>Whether every edited field already has its new value (<paramref name="back"/>: its old one).</summary>
    public static bool IsDone(PathFormat format, string text, IReadOnlyList<PathEdit> edits, bool back = false)
    {
        var fields = PathFields.Read(format, text);
        return edits.All(e => At(fields, back ? e.At : e.AtAfter, back ? e.Before : e.After) != null);
    }

    private static int? At(IReadOnlyList<PathField> fields, string address, string hash)
    {
        var at = Enumerable.Range(0, fields.Count).Where(i => fields[i].Address == address).Take(2).ToList();
        return at.Count == 1 && AgentFiles.Hash(fields[at[0]].Value) == hash ? at[0] : null;
    }

    /// <summary>Unity Hub keeps the parent folder in a row too; it moves with the row's project.</summary>
    private static void AddParents(IReadOnlyList<PathField> fields, SortedDictionary<int, (PathMove Move, string Written, string? Why)> found, SortedDictionary<int, IReadOnlyList<PathSpan>> spans)
    {
        foreach (var row in spans.Keys.Where(i => fields[i].Group != null && fields[i].Value.Length == spans[i][0].Old.Length).ToList())
        {
            var parent = Inside(fields[row]) + "/containingFolderPath";
            for (var i = 0; i < fields.Count; i++)
            {
                if (fields[i].Address == parent && !spans.ContainsKey(i)
                    && PathMatcher.ForParent(found[row].Move).Find(fields[i].Value) is [var only] && PathMoves.Trim(fields[i].Value).Length == only.Old.Length)
                {
                    spans[i] = new[] { only };
                    found[i] = (found[row].Move, only.Old, null);
                }
            }
        }
    }

    /// <summary>A row cannot take a name another row already has; then nothing inside it is changed either.</summary>
    private static void DropTaken(IReadOnlyList<PathField> fields, SortedDictionary<int, (PathMove Move, string Written, string? Why)> found, SortedDictionary<int, IReadOnlyList<PathSpan>> spans, IReadOnlyCollection<string>? otherRows)
    {
        foreach (var row in spans.Keys.Where(i => fields[i].Group != null).ToList())
        {
            var name = PathMatcher.Replace(fields[row].Value, spans[row]);
            var others = fields.Where((f, i) => i != row && f.Group == fields[row].Group).Select(f => f.Value).Concat(fields[row].Group == "rows" ? otherRows ?? Array.Empty<string>() : Array.Empty<string>());
            if (!others.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var inside = Inside(fields[row]);
            foreach (var i in spans.Keys.Where(i => i == row || fields[i].Address.StartsWith(inside + "/", StringComparison.Ordinal) || fields[i].Address.StartsWith(inside + " ", StringComparison.Ordinal)).ToList())
            {
                spans.Remove(i);
                found[i] = found[i] with { Why = "The new place is already in the list. Remove the old entry in the app." };
            }
        }
    }

    /// <summary>What the addresses inside a row start with.</summary>
    private static string Inside(PathField row) =>
        row.Address.EndsWith(RowKey, StringComparison.Ordinal) ? row.Address[..^RowKey.Length] : row.Group == "rows" ? string.Empty : row.Address;

    private static (string Text, IReadOnlyList<PathField> Fields)? Change(PathFormat format, string text, IReadOnlyList<PathField> fields, SortedDictionary<int, IReadOnlyList<PathSpan>> spans)
    {
        if (Write(text, fields, spans) is not { } changed)
        {
            return null;
        }

        IReadOnlyList<PathField> after;
        try
        {
            after = PathFields.Read(format, changed);
        }
        catch (FormatException)
        {
            return null;
        }

        var asWanted = after.Count == fields.Count
            && Enumerable.Range(0, fields.Count).All(i => after[i].Value == (spans.TryGetValue(i, out var s) ? PathMatcher.Replace(fields[i].Value, s) : fields[i].Value));
        var back = new SortedDictionary<int, IReadOnlyList<PathSpan>>(spans.ToDictionary(s => s.Key, s => PathMatcher.Inverse(s.Value)));
        return asWanted && Write(changed, after, back) == text ? (changed, after) : null;
    }

    private static string? Write(string text, IReadOnlyList<PathField> fields, SortedDictionary<int, IReadOnlyList<PathSpan>> spans)
    {
        var pieces = new List<(int Start, int End, string Text)>();
        foreach (var (index, all) in spans)
        {
            var field = fields[index];
            if (PathMatcher.Replace(field.Value, all) == null)
            {
                return null;
            }

            foreach (var span in all)
            {
                // Only the letters that differ are written, so the rest keeps the way it was escaped.
                var (old, next) = (span.Old, span.New);
                var start = 0;
                while (start < old.Length && start < next.Length && old[start] == next[start])
                {
                    start++;
                }

                var end = 0;
                while (end < old.Length - start && end < next.Length - start && old[^(end + 1)] == next[^(end + 1)])
                {
                    end++;
                }

                pieces.Add(field.InText(span.Start + start, span.Start + old.Length - end, next[start..^end]));
            }
        }

        var result = new StringBuilder(text.Length + 64);
        var at = 0;
        foreach (var piece in pieces.OrderBy(p => p.Start))
        {
            if (piece.Start < at)
            {
                return null;
            }

            result.Append(text, at, piece.Start - at).Append(piece.Text);
            at = piece.End;
        }

        return result.Append(text, at, text.Length - at).ToString();
    }
}
