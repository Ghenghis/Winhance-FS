using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Takes out of a document what must not leave this PC (WF-40, WF-50): secrets, paths of this PC, the names of the user
/// and the PC, and e-mail addresses. It goes through every text and name of the finished document, so a field added later
/// is covered too. A path is taken out to the end of its line: rather too much than half a folder name.
/// </summary>
public static partial class Redactor
{
    private static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin", "administrator", "user", "users", "owner", "guest", "default", "public", "test", "runneradmin", "computer", "desktop", "laptop",
    };

    private static readonly IReadOnlyList<(string Kind, string Name, string Word)> Own = new[] { ("userName", Environment.UserName, "[user]"), ("computerName", Environment.MachineName, "[pc]") }
        .Where(n => n.Item2.Length >= 3 && !CommonNames.Contains(n.Item2)).ToList();

    /// <summary>The value without what must stay here; the kinds of what was taken out are added to <paramref name="found"/>.</summary>
    public static T Apply<T>(T value, ISet<string> found)
        where T : class
    {
        var node = JsonSerializer.SerializeToNode(value, AgentFiles.Json);
        return Tree(node, found).Deserialize<T>(AgentFiles.Json)!;
    }

    public static string Text(string text, ISet<string> found)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Replace(text, KeyBlock(), "[secret]", "secrets");
        text = Replace(text, UrlLogin(), "://[secret]@", "secrets");
        text = Replace(text, NamedSecret(), "$1$2[secret]", "secrets");
        text = Replace(text, KnownToken(), "[secret]", "secrets");
        text = Replace(text, RecoveryKey(), "[secret]", "secrets");
        text = Replace(text, HostPath(), "[path]", "absolutePaths");
        text = Replace(text, Mail(), "[e-mail]", "emailAddresses");
        foreach (var (kind, name, word) in Own)
        {
            text = Replace(text, new Regex($@"(?<!\w){Regex.Escape(name)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), word, kind);
        }

        return text;

        string Replace(string from, Regex pattern, string with, string kind)
        {
            var to = pattern.Replace(from, with);
            if (to != from)
            {
                found.Add(kind);
            }

            return to;
        }
    }

    private static JsonNode? Tree(JsonNode? node, ISet<string> found)
    {
        switch (node)
        {
            case JsonObject o:
                var clean = new JsonObject();
                foreach (var (name, value) in o)
                {
                    clean[Text(name, found)] = Tree(value, found);
                }

                return clean;
            case JsonArray a:
                return new JsonArray(a.Select(v => Tree(v, found)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var text):
                return JsonValue.Create(Text(text, found));
            default:
                return node?.DeepClone();
        }
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)", RegexOptions.Singleline)]
    private static partial Regex KeyBlock();

    [GeneratedRegex(@"://[^/\s@]+@")]
    private static partial Regex UrlLogin();

    [GeneratedRegex(@"\b((?:[a-z0-9]+[_-])*(?:password|passwd|pwd|passphrase|secret|token|api[ _-]?key|access[ _-]?key|private[ _-]?key|client[ _-]?secret|authorization|bearer))(""?\s*[:=]\s*(?:bearer\s+|basic\s+)?|\s+(?=\S{16,}))""?[^\s"",;]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecret();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|glpat-[A-Za-z0-9_-]{16,}|sk-[A-Za-z0-9_-]{16,}|xox[abeprs]-[A-Za-z0-9-]{10,}|A[KS]IA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{30,}|hf_[A-Za-z0-9]{16,}|npm_[A-Za-z0-9]{30,}|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)?)")]
    private static partial Regex KnownToken();

    [GeneratedRegex(@"(?<!\d)(?:\d{6}-){7}\d{6}(?!\d)")]
    private static partial Regex RecoveryKey();

    [GeneratedRegex(@"(?:file:/{2,3}|(?<![A-Za-z0-9])[A-Za-z]:[\\/]|\\\\[^\\\s]|\\\?\?\\|%[A-Za-z_]+%[\\/]|(?<![\w.:/~-])~[\\/]|(?<![\w.:/-])/(?:home|Users|mnt|media|root|etc|var|opt|tmp|srv)/)[^""<>|\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex HostPath();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+(?:\.[A-Za-z0-9-]+)+")]
    private static partial Regex Mail();
}
