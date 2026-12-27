using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>A name pattern as .gitignore and .gitattributes write it.</summary>
internal sealed class GitPattern
{
    private static readonly SearchValues<char> Wild = SearchValues.Create(@"*?[\");

    private readonly Regex? _regex;
    private readonly string? _plain;
    private readonly bool _wholePath;

    /// <param name="pattern">Without a leading "!" or a trailing "/".</param>
    public GitPattern(string pattern)
    {
        _wholePath = pattern.Contains('/');
        if (!IsWild(pattern))
        {
            _plain = pattern.TrimStart('/');
            return;
        }

        try
        {
            _regex = new Regex(@"\A" + Translate(pattern.TrimStart('/')) + @"\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            _regex = null; // a pattern Git would not match either, or one no file name is long enough for
        }
    }

    /// <summary>Whether a pattern stands for more than one name. Those take time to prepare, so there is a limit to them.</summary>
    public static bool IsWild(ReadOnlySpan<char> pattern) => pattern.ContainsAny(Wild);

    /// <param name="path">Relative to the folder of the file the pattern is in, with forward slashes.</param>
    public bool Matches(string path)
    {
        var name = _wholePath ? path : path[(path.LastIndexOf('/') + 1)..];
        return _plain?.Equals(name, StringComparison.OrdinalIgnoreCase) ?? _regex?.IsMatch(name) == true;
    }

    private static string Translate(string glob)
    {
        var text = new StringBuilder();
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c == '*')
            {
                var stars = 1;
                while (i + 1 < glob.Length && glob[i + 1] == '*')
                {
                    stars++;
                    i++;
                }

                var atStart = i - stars < 0 || glob[i - stars] == '/';
                if (stars == 2 && atStart && i + 1 < glob.Length && glob[i + 1] == '/')
                {
                    text.Append("(?:[^/]+/)*");
                    i++;
                }
                else
                {
                    text.Append(stars == 2 && atStart && i + 1 == glob.Length ? ".+" : "[^/]*");
                }
            }
            else if (c == '?')
            {
                text.Append("[^/]");
            }
            else if (c == '[' && glob.IndexOf(']', Math.Min(i + 2, glob.Length)) is > 0 and var end)
            {
                var set = glob[(i + 1)..end];
                var not = set[0] is '!' or '^';
                text.Append(not ? "[^/" : "[").Append((not ? set[1..] : set).Replace(@"\", @"\\").Replace("[", @"\[")).Append(']');
                i = end;
            }
            else
            {
                text.Append(Regex.Escape((c == '\\' && i + 1 < glob.Length ? glob[++i] : c).ToString()));
            }
        }

        return text.ToString();
    }
}

/// <summary>The rules of one folder's .gitignore on top of those above it.</summary>
internal sealed class GitIgnoreRules
{
    private readonly GitIgnoreRules? _above;
    private readonly string _folder;
    private readonly List<(GitPattern Pattern, bool Not, bool OnlyFolders)> _rules = new();

    /// <param name="folder">Relative to the checkout, with forward slashes and a final one; empty for the checkout itself.</param>
    public GitIgnoreRules(GitIgnoreRules? above, string folder, string text)
    {
        _above = above;
        _folder = folder;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            while (line.EndsWith(' ') && !line.EndsWith(@"\ ", StringComparison.Ordinal))
            {
                line = line[..^1];
            }

            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            var not = line[0] == '!';
            line = not ? line[1..] : line;
            var onlyFolders = line.EndsWith('/');
            line = line.TrimEnd('/');
            if (line.Length > 0)
            {
                _rules.Add((new GitPattern(line), not, onlyFolders));
            }
        }
    }

    /// <summary>Whether Git ignores an item whose folder is not ignored. The last rule that fits decides, the nearest
    /// file first.</summary>
    public bool Ignores(string path, bool isFolder)
    {
        for (var rules = this; rules != null; rules = rules._above)
        {
            var inside = path[rules._folder.Length..];
            for (var i = rules._rules.Count - 1; i >= 0; i--)
            {
                var (pattern, not, onlyFolders) = rules._rules[i];
                if ((isFolder || !onlyFolders) && pattern.Matches(inside))
                {
                    return !not;
                }
            }
        }

        return false;
    }
}

/// <summary>The filters .gitattributes names: Git LFS, or another program that changes files on their way into Git.</summary>
internal sealed class GitAttributeRules
{
    private readonly GitAttributeRules? _above;
    private readonly string _folder;
    private readonly List<(GitPattern Pattern, string? Filter, bool Encoded)> _rules = new();

    public GitAttributeRules(GitAttributeRules? above, string folder, string text)
    {
        _above = above;
        _folder = folder;
        foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var filter = parts.Skip(1).LastOrDefault(p => p.StartsWith("filter=", StringComparison.Ordinal) || p is "-filter" or "!filter");
            var encoded = parts.Skip(1).Any(p => p.StartsWith("working-tree-encoding=", StringComparison.Ordinal) || p == "ident");
            if (filter != null || encoded)
            {
                _rules.Add((new GitPattern(parts[0].Trim('"')), filter?.StartsWith("filter=", StringComparison.Ordinal) == true ? filter["filter=".Length..] : filter == null ? null : string.Empty, encoded));
            }
        }
    }

    /// <summary>The filter's name; empty when there is none.</summary>
    public string FilterOf(string path)
    {
        for (var rules = this; rules != null; rules = rules._above)
        {
            for (var i = rules._rules.Count - 1; i >= 0; i--)
            {
                var (pattern, filter, encoded) = rules._rules[i];
                if ((filter != null || encoded) && pattern.Matches(path[rules._folder.Length..]))
                {
                    return filter ?? "encoding";
                }
            }
        }

        return string.Empty;
    }

    /// <summary>The rules of a folder: those above it, and its own file when it has one.</summary>
    public static GitAttributeRules? Below(GitAttributeRules? above, string folder, string? text) => text == null ? above : new GitAttributeRules(above, folder, text);
}
