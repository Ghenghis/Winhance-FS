using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>A piece of a value and what replaces it.</summary>
internal sealed record PathSpan(int Start, string Old, string New);

/// <summary>
/// Recognises one old folder however an app wrote it: with <c>\</c>, <c>\\</c> or <c>/</c>, in any case, or as a
/// <c>file:///d%3A/...</c> address. A folder with a longer name is another folder.
/// </summary>
internal sealed class PathMatcher
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private readonly PathMove _move;
    private readonly Regex _exact;
    private readonly Regex _loose;

    public PathMatcher(PathMove move)
    {
        _move = move;
        var path = Pattern(move.Old);

        // Exact: the whole value, or a whole path in quotes, a list or after "=". Loose: also inside a sentence or command
        // (there a space may end it, but "Game 2" is another folder than "Game").
        _exact = new Regex("(?:(?<=^|[\"'=;,(\\[|`])|(?<=file:/{0,3}))" + path + "(?=\\z|[\"';,)\\]|`?#\\\\/]|%5C|%2F)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
        _loose = new Regex("(?<=\\s|=)" + path + "(?=\\s)|(?<![A-Za-z0-9])" + path + "(?=\\z|[^\\p{L}\\p{N}\\s_.~+%-]|%5C|%2F)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    }

    /// <summary>Every exact mention in a value and its replacement; empty when there is none or the new place is not certain.</summary>
    public IReadOnlyList<PathSpan> Find(string value) => _move.New is not { } target
        ? Array.Empty<PathSpan>()
        : _exact.Matches(value).Select(m => new PathSpan(m.Index, m.Value, Write(m, target, value))).ToList();

    /// <summary>The old folder as a value names it, exactly or in passing; null when it does not.</summary>
    public string? Mention(string value) => _loose.Match(value) is { Success: true } m ? m.Value : null;

    /// <summary>A copy for another pair of folders (the parent, for a field that holds just that).</summary>
    public static PathMatcher ForParent(PathMove move) =>
        new(move with { Old = Parent(move.Old), New = move.New == null ? null : Parent(move.New) });

    /// <summary>The spans that take the replacement back.</summary>
    public static IReadOnlyList<PathSpan> Inverse(IReadOnlyList<PathSpan> spans)
    {
        var moved = 0;
        var back = new List<PathSpan>(spans.Count);
        foreach (var span in spans)
        {
            back.Add(new PathSpan(span.Start + moved, span.New, span.Old));
            moved += span.New.Length - span.Old.Length;
        }

        return back;
    }

    /// <summary>The value with its spans replaced; null when a span is not there.</summary>
    public static string? Replace(string value, IReadOnlyList<PathSpan> spans)
    {
        var result = new StringBuilder(value.Length + 16);
        var at = 0;
        foreach (var span in spans)
        {
            if (span.Start < at || span.Start > value.Length - span.Old.Length || !value.AsSpan(span.Start, span.Old.Length).SequenceEqual(span.Old))
            {
                return null;
            }

            result.Append(value, at, span.Start - at).Append(span.New);
            at = span.Start + span.Old.Length;
        }

        return result.Append(value, at, value.Length - at).ToString();
    }

    private static string Parent(string path) => path.LastIndexOf('\\') is var at and > 0 ? path[..at] : path;

    private static string Pattern(string path)
    {
        var pattern = new StringBuilder();
        var separators = 0;
        foreach (var rune in path.EnumerateRunes())
        {
            pattern.Append(rune.Value switch
            {
                ':' => "(?<colon>:|%3A)",
                '\\' => separators++ == 0 ? "(?<sep>\\\\{1,2}|/|%5C|%2F)" : "(?:\\\\{1,2}|/|%5C|%2F)",
                _ when Rune.IsLetterOrDigit(rune) && rune.IsAscii => rune.ToString(),
                _ => $"(?:{Regex.Escape(rune.ToString())}|{Uri.EscapeDataString(rune.ToString())})",
            });
        }

        return pattern.ToString();
    }

    /// <summary>The new folder written the way the old one was.</summary>
    private string Write(Match match, string target, string value)
    {
        // Only the letter changed: everything else stays as it is, down to its case.
        if (string.Equals(_move.Old[1..], target[1..], StringComparison.OrdinalIgnoreCase))
        {
            return (char.IsLower(match.Value[0]) ? char.ToLowerInvariant(target[0]) : char.ToUpperInvariant(target[0])) + match.Value[1..];
        }

        var address = match.Value.Contains('%', StringComparison.Ordinal) || value.AsSpan(0, match.Index).EndsWith("file:///", StringComparison.OrdinalIgnoreCase);
        var separator = match.Groups["sep"] is { Success: true } sep ? sep.Value : address ? "/" : "\\";
        var written = new StringBuilder(target.Length + 8);
        foreach (var rune in target.EnumerateRunes())
        {
            written.Append(rune.Value switch
            {
                ':' => match.Groups["colon"].Value,
                '\\' => separator,
                _ when address => Uri.EscapeDataString(rune.ToString()),
                _ => rune.ToString(),
            });
        }

        return written.ToString();
    }
}
