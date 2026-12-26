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
/// is covered too. A path or a secret is taken out to the end of its line, or to the quote that closes it: rather too much
/// than half a folder name or the first word of a passphrase.
/// </summary>
public static partial class Redactor
{
    private static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "admin", "administrator", "user", "users", "owner", "guest", "default", "public", "test", "runneradmin", "computer", "desktop", "laptop",
    };

    private static readonly string[] Marks = { "[secret]", "[path]", "[e-mail]", "[user]", "[pc]" };

    private static readonly IReadOnlyList<(string Kind, Regex Name, string Word)> Own = new[] { ("userName", Environment.UserName, "[user]"), ("computerName", Environment.MachineName, "[pc]") }
        .Where(n => n.Item2.Length >= 3 && !CommonNames.Contains(n.Item2))
        .Select(n => (n.Item1, new Regex($@"(?<!\w){Regex.Escape(n.Item2)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), n.Item3)).ToList();

    /// <summary>The value without what must stay here; the kinds of what was taken out are added to <paramref name="found"/>.</summary>
    public static T Apply<T>(T value, ISet<string> found)
        where T : class
    {
        var node = JsonSerializer.SerializeToNode(value, AgentFiles.Json);
        return Tree(node, found, new Dictionary<string, string>(StringComparer.Ordinal)).Deserialize<T>(AgentFiles.Json)!;
    }

    /// <summary>Whether something was taken out of this text, so that it no longer says what it did.</summary>
    public static bool IsRedacted(string text) => Marks.Any(m => text.Contains(m, StringComparison.Ordinal));

    public static string Text(string text, ISet<string> found)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Replace(text, KeyBlock(), "[secret]", "secrets");
        text = Replace(text, UrlLogin(), "://[secret]@", "secrets");
        text = Replace(text, UrlSignature(), "$1[secret]", "secrets");
        text = Replace(text, NamedSecret(), "$1$2$3[secret]", "secrets");
        text = Replace(text, SpokenSecret(), "$1[secret]", "secrets");
        text = Replace(text, KnownToken(), "[secret]", "secrets");
        text = Replace(text, RecoveryKey(), "[secret]", "secrets");
        text = Replace(text, HostPath(), "[path]", "absolutePaths");
        text = Replace(text, Mail(), "[e-mail]", "emailAddresses");
        foreach (var (kind, name, word) in Own)
        {
            text = Replace(text, name, word, kind);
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

    /// <param name="done">Texts looked at before: the results of many checks name the same files.</param>
    private static JsonNode? Tree(JsonNode? node, ISet<string> found, Dictionary<string, string> done)
    {
        switch (node)
        {
            case JsonObject o:
                var clean = new JsonObject();
                foreach (var (name, value) in o)
                {
                    clean[Once(name)] = Tree(value, found, done);
                }

                return clean;
            case JsonArray a:
                return new JsonArray(a.Select(v => Tree(v, found, done)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var text):
                return JsonValue.Create(Once(text));
            default:
                return node?.DeepClone();
        }

        string Once(string text) => done.TryGetValue(text, out var before) ? before : done[text] = Text(text, found);
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----.*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)", RegexOptions.Singleline)]
    private static partial Regex KeyBlock();

    [GeneratedRegex(@"://[^/\s@]+@")]
    private static partial Regex UrlLogin();

    [GeneratedRegex(@"([?&;](?:sig|[a-z-]*signature)=)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlSignature();

    /// <summary>What a secret is called, wherever it stands in a name (accessToken, DB_PASSWORD, SharedAccessKey). A number
    /// of tokens is not one.</summary>
    private const string SecretWord =
        @"(?:pass(?:word|wd|phrase|code)s?|(?-i:_PASS)|pwd|secrets?|credentials?|authorization|bearer|token(?!s""?\s*[:=]\s*\d{1,12}(?!\w))s?"
        + @"|(?:api|access|account|auth|private|shared|secret|client|consumer|service|encryption|signing|storage|subscription|session|master|recovery|license|product|serial|ssh)[ _-]?keys?)";

    /// <summary>What may still follow in the name: SECRET_KEY_BASE, passwordHash.</summary>
    private const string SecretTail = @"(?:[ _-]?(?:key|value|base|hash|string|text))*";

    /// <summary>name = value, "name": "value" and &lt;name&gt;value, also inside a text that is itself quoted.</summary>
    [GeneratedRegex("(" + SecretWord + SecretTail + @"\\*[""'`]?\s*(?:[:=]>?|>)\s*)(?:("")(?:\\.|""""|[^""\\\r\n])*|(')(?:\\.|''|[^'\\\r\n])*|[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecret();

    /// <summary>--password value, "password is hunter2", and a long word right after any of the names.</summary>
    [GeneratedRegex("((?:(?<![\\w-])(?:--?|/)[a-z0-9_-]{0,40}?(?:" + SecretWord + SecretTail + @"|pass)\s+(?=[^\s-])|pass(?:word|wd|phrase)\s+(?:is\s+|was\s+)?(?=[^\s\d]*\d)(?=\S{6})|" + SecretWord + @"\s+(?=\S{16})))(?:""[^""\r\n]*""?|'[^'\r\n]*'?|[^\s"",;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpokenSecret();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|glpat-[A-Za-z0-9_-]{16,}|sk-[A-Za-z0-9_-]{16,}|(?:[srp]k_(?:live|test)_|whsec_)[A-Za-z0-9]{8,}|xox[abeprs]-[A-Za-z0-9-]{10,}|A[KS]IA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{30,}|ya29\.[A-Za-z0-9_-]{16,}|hf_[A-Za-z0-9]{16,}|npm_[A-Za-z0-9]{30,}|pypi-[A-Za-z0-9_-]{16,}|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)?)")]
    private static partial Regex KnownToken();

    [GeneratedRegex(@"(?<!\d)(?:\d{6}-){7}\d{6}(?!\d)")]
    private static partial Regex RecoveryKey();

    /// <summary>C:\x, \\server\share, //server/share, /home/x, /c/Users/x, ~/x, %TEMP%\x and $HOME/x, also right after a short
    /// option (-I/home/x). Web addresses and places inside the project are none of these.</summary>
    [GeneratedRegex(@"(?:file:/+|(?:smb|nfs|afp|s?ftp|ssh)://|(?:(?<![A-Za-z0-9])|(?<=(?<!\w)[-/][A-Za-z]{1,2}))[A-Za-z]:[\\/]|\\\\[^\\\s]|\\\?\?\\|%[A-Za-z_]+%[\\/]|\$(?:env:)?[{(]?(?:HOME|USERPROFILE|(?:LOCAL)?APPDATA|TE?MP|PWD)[})]?[\\/]|(?<![\w.:/~-])~[\\/]|(?<![\w.:/])//[\w.-]+/(?=[^\s/])|(?:(?<![\w./])|(?<=(?<!\w)-[A-Za-z]{1,2}))/(?:(?:home|Users|Volumes|cygdrive|mnt|media|root|etc|var|opt|usr|run|private|tmp|srv)/|[A-Za-z]/(?=[^\s/])))[^""<>|\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex HostPath();

    /// <summary>name@example.com or name@192.168.1.5, but no version (node@20.11.1) and no file of a game: icon@2x.png,
    /// Hero@Run.fbx.</summary>
    [GeneratedRegex(@"[\w.%+-]+@(?:(?!v?\d+\.\d)[\w-]+(?:\.[\w-]+)*\.(?!(?:" + FileEndings + @")(?![\w-]))(?:xn--[A-Za-z0-9-]+|[A-Za-z]{2,})|(?:\d{1,3}\.){3}\d{1,3}(?![\w.-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Mail();

    /// <summary>Endings that are not also those of an internet address.</summary>
    private const string FileEndings = "meta|asset|prefab|anim|controller|mat|unity|uasset|umap|tscn|tres|import|fbx|obj|blend|dae|glb|gltf|png|jpe?g|tga|psd|tiff?|exr|hdr|gif|bmp|webp|svg|wav|ogg|shader|hlsl|cs|js|ts|json|txt|xml|ya?ml|dll|exe|tgz|gz|csv|pdf|html?";
}
