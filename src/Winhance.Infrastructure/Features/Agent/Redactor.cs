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

    /// <summary>Longer than any path, name or sentence of a reply.</summary>
    private const int MaxText = 4000;

    private static readonly string[] Marks = { "[secret]", "[path]", "[e-mail]", "[user]", "[pc]" };

    private static readonly IReadOnlyList<(string Kind, Regex Name, string Word)> Own = new[] { ("userName", Environment.UserName, "[user]"), ("computerName", Environment.MachineName, "[pc]") }
        .Where(n => n.Item2.Length >= 3 && !CommonNames.Contains(n.Item2))
        .Select(n => (n.Item1, new Regex($@"(?<!\w){Regex.Escape(n.Item2)}(?!\w)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant), n.Item3)).ToList();

    /// <summary>The value without what must stay here; the kinds of what was taken out are added to <paramref name="found"/>.</summary>
    public static T Apply<T>(T value, ISet<string> found)
        where T : class
    {
        var node = JsonSerializer.SerializeToNode(value, AgentFiles.Json);
        return Tree(node, text => Text(text, found), new Dictionary<string, string>(StringComparer.Ordinal)).Deserialize<T>(AgentFiles.Json)!;
    }

    /// <summary>Whether something was taken out of this text, so that it no longer says what it did.</summary>
    public static bool IsRedacted(string text) => Marks.Any(m => text.Contains(m, StringComparison.Ordinal));

    public static string Text(string text, ISet<string> found)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = Replace(Secrets(text, found, isPlace: false), HostPath(), "[path]", "absolutePaths", found);
        text = Replace(text, Mail(), "[e-mail]", "emailAddresses", found);
        text = Replace(text, AccountId(), "[user]", "userName", found);
        foreach (var (kind, name, word) in Own)
        {
            text = Replace(text, name, word, kind, found);
        }

        return text;
    }

    /// <summary>A document of a reply that names files of this PC: only secrets are taken out, and a text is cut where no
    /// name or sentence is that long. A path stays whole, whatever its folders are called.</summary>
    public static JsonNode? WithoutSecrets(JsonNode? node) =>
        Tree(node, text => Secrets(Short(text), new HashSet<string>(), isPlace: text.AsSpan().IndexOfAny('\\', '/') >= 0), new Dictionary<string, string>(StringComparer.Ordinal));

    private static string Short(string text) => text.Length <= MaxText ? text : text[..MaxText] + "...";

    /// <param name="isPlace">Words are not taken for a password only because they follow one ("Password Manager-2024\src").</param>
    private static string Secrets(string text, ISet<string> found, bool isPlace)
    {
        // A character nobody sees in the middle of a password's name does not save the password.
        var seen = OutsideText.Unhidden(text);
        if (seen.Length != text.Length && Secrets(seen, found, isPlace) is var clean && clean != seen)
        {
            return clean;
        }

        text = Replace(text, KeyBlock(), "[secret]", "secrets", found);
        text = Replace(text, UrlLogin(), "://[secret]@", "secrets", found);
        text = Replace(text, UrlSecret(), "$1[secret]", "secrets", found);
        text = Replace(text, NamedSecret(), "$1$2$3[secret]", "secrets", found);
        text = Replace(text, OptionSecret(), "$1[secret]", "secrets", found);
        text = isPlace ? text : Replace(text, SpokenSecret(), "$1[secret]", "secrets", found);
        text = Replace(text, KnownToken(), "[secret]", "secrets", found);
        return Replace(text, WindowsKey(), "[secret]", "secrets", found);
    }

    private static string Replace(string from, Regex pattern, string with, string kind, ISet<string> found)
    {
        var to = pattern.Replace(from, with);
        if (to != from)
        {
            found.Add(kind);
        }

        return to;
    }

    /// <param name="done">Texts looked at before: the results of many checks name the same files.</param>
    private static JsonNode? Tree(JsonNode? node, Func<string, string> clean, Dictionary<string, string> done)
    {
        switch (node)
        {
            case JsonObject o:
                var copy = new JsonObject();
                foreach (var (name, value) in o)
                {
                    copy[Once(name)] = Tree(value, clean, done);
                }

                return copy;
            case JsonArray a:
                return new JsonArray(a.Select(v => Tree(v, clean, done)).ToArray());
            case JsonValue v when v.TryGetValue<string>(out var text):
                return JsonValue.Create(Once(text));
            default:
                return node?.DeepClone();
        }

        string Once(string text) => done.TryGetValue(text, out var before) ? before : done[text] = clean(text);
    }

    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY(?: BLOCK)?-----.*?(?:-----END [A-Z ]*PRIVATE KEY(?: BLOCK)?-----|\z)|(?<=Private-Lines: ?\d+\s).*", RegexOptions.Singleline)]
    private static partial Regex KeyBlock();

    /// <summary>name:password@ and token@ in an address. A password may hold a slash; what follows a port is no password.</summary>
    [GeneratedRegex(@"://(?:[^/\s@]+|[^/\s@:""'<>]{0,100}:(?!\d{1,5}/)[^\s@""'<>]{0,200})@")]
    private static partial Regex UrlLogin();

    /// <summary>What stands for a password in the query of an address, and the addresses that are one themselves.</summary>
    [GeneratedRegex(@"([?&;](?:sig|[a-z-]*signature|key|auth|code|pass|pwd)=|hooks\.slack\.com/(?:services|workflows|triggers)/|discord(?:app)?\.com/api/webhooks/\d+/)[^&\s""']+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UrlSecret();

    /// <summary>What a secret is called, wherever it stands in a name (accessToken, DB_PASSWORD, SharedAccessKey). A number
    /// of tokens is not one.</summary>
    private const string SecretWord =
        @"(?:pass(?:word|wd|phrase|code|wort|w0rd)s?|(?-i:_PASS)|(?<![a-z])(?:db|pg|my|sql|smtp|mail|ftp|ssh|root|admin|user|login|wifi|proxy|key|store)?pass(?=\W{1,6}(?!\d{1,6}(?!\w))[^\s])|(?<![a-z\d])pw(?=\W)"
        + @"|pwd|kennwort|contrase\u00F1a|mot de passe|senha|has\u0142o|\u043F\u0430\u0440\u043E\u043B\u044C|\u5BC6\u7801|\u30D1\u30B9\u30EF\u30FC\u30C9"
        + @"|secrets?|credentials?|authorization|bearer|(?<!\w)(?:set-)?cookie|token(?!s""?\s*[:=]\s*\d{1,12}(?!\w))s?|(?<![a-z])(?:pin|otp)(?=\W{1,3}\d{4,12}(?!\w))|serial[ _-]?(?:number|no)"
        + @"|(?:api|access|account|auth|private|shared|secret|client|consumer|service|encryption|signing|storage|subscription|session|master|recovery|license|product|serial|ssh)[ _-]?keys?)";

    /// <summary>What may still follow in the name: SECRET_KEY_BASE, passwordHash.</summary>
    private const string SecretTail = @"(?:[ _-]?(?:key|value|base|hash|string|text))*";

    /// <summary>name = value, "name": "value" and &lt;name&gt;value, also inside a text that is itself quoted.</summary>
    [GeneratedRegex("(" + SecretWord + SecretTail + @"\\*[""'`]?\s*(?:[:=\uFF1A\uFF1D]>?|>)\s*)(?:("")(?:\\.|""""|[^""\\\r\n])*|(')(?:\\.|''|[^'\\\r\n])*|[^\r\n]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NamedSecret();

    /// <summary>--password value (also as "--password", "value" in a list), -u name:value, and the programs that take a password without its name.</summary>
    [GeneratedRegex("((?:(?<![\\w-])(?:--?|/)[a-z0-9_-]{0,40}?(?:" + SecretWord + SecretTail + @"|pass|pat|auth|key)(?:""?\s*,\s*(?="")|\s+(?=[^\s-]))|(?<!\S)(?:-u|--user|--proxy-user)[\s=]+[^\s:""']+:|\bsshpass\s+-p\s*|\bmysql\w*\s[^\r\n]{0,200}?(?<=\s)-p(?=[^\s=])"
        + @"|\bnet1?(?:\.exe)?\s+use[^\r\n]{0,300}?/user:\S+\s+(?=[^\s/])|\bnet1?(?:\.exe)?\s+user\s+\S+\s+(?=[^\s/])|\bConvertTo-SecureString\s+(?:-String\s+)?(?=[^\s-])))(?:""[^""\r\n]*""?|'[^'\r\n]*'?|[^\s"",;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OptionSecret();

    /// <summary>"the token is hunter2", "password 'two words'", "key: 8 or more letters and digits", and a long word right after any of the names.</summary>
    [GeneratedRegex("((?:pass(?:word|wd|phrase)\\s+(?=[^\\s\\d]*\\d)(?=\\S{6})|pass(?:word|wd|phrase)\\s+(?=['\"])|(?<![a-z])key['\"`]?\\s*[:=]\\s*['\"`]?(?=[^\\s'\"]*\\d)(?=[^\\s'\"]*[a-z])(?=[^\\s'\"]{8})|" + SecretWord + @"\s+(?:is|was)\s+(?=[^\s\d]*\d)(?=\S{6})|" + SecretWord + @"\s+(?=\S{16})))(?:""[^""\r\n]*""?|'[^'\r\n]*'?|[^\s"",;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpokenSecret();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?:gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|gl(?:pat|dt|rt|ptt|cbt|ft|soat|imt|agent)-[A-Za-z0-9_-]{16,}|sk-[A-Za-z0-9_-]{16,}|(?:[srp]k_(?:live|test)_|whsec_)[A-Za-z0-9]{8,}|(?:xox[abeprs]|xapp)-[A-Za-z0-9-]{10,}|SG\.[A-Za-z0-9_-]{16,}\.[A-Za-z0-9_-]{16,}|dckr_pat_[A-Za-z0-9_-]{16,}|do[opr]_v1_[A-Za-z0-9]{16,}|AGE-SECRET-KEY-1[A-Z0-9]{16,}|gsk_[A-Za-z0-9]{16,}|(?:xai|nvapi|pplx)-[A-Za-z0-9_-]{20,}|r8_[A-Za-z0-9]{20,}|(?:lin_api|rubygems|shp(?:at|ca|pa|ss))_[A-Za-z0-9]{16,}|A[KS]IA[0-9A-Z]{16}|AIza[A-Za-z0-9_-]{30,}|ya29\.[A-Za-z0-9_-]{16,}|hf_[A-Za-z0-9]{16,}|npm_[A-Za-z0-9]{30,}|pypi-[A-Za-z0-9_-]{16,}|eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}(?:\.[A-Za-z0-9_-]*)?)")]
    private static partial Regex KnownToken();

    /// <summary>A BitLocker recovery key, and a product key.</summary>
    [GeneratedRegex(@"(?<!\d)(?:\d{6}[- ]){7}\d{6}(?!\d)|(?<![A-Z0-9-])(?:[A-Z0-9]{5}-){4}[A-Z0-9]{5}(?![A-Z0-9-])")]
    private static partial Regex WindowsKey();

    /// <summary>What Windows calls an account by.</summary>
    [GeneratedRegex(@"\bS-1-5-21(?:-\d{1,10}){3,}")]
    private static partial Regex AccountId();

    /// <summary>C:\x, \\server\share, //server/share, /home/x, /c/Users/x, ~/x, %TEMP%\x and $HOME/x, also right after a short
    /// option (-I/home/x). Web addresses and places inside the project are none of these.</summary>
    [GeneratedRegex(@"(?:file:/+|(?:smb|nfs|afp|s?ftp|ssh)://|(?:(?<![A-Za-z0-9])|(?<=(?<!\w)[-/][A-Za-z]{1,2}))[A-Za-z](?::[\\/]|%3A(?:%5C|%2F|[\\/]))|\\\\[^\\\s]|\bVolume\{[0-9A-Fa-f-]{36}\}|\\\?\?\\|%[A-Za-z_]+%[\\/]|\$(?:env:)?[{(]?(?:HOME|USERPROFILE|(?:LOCAL)?APPDATA|TE?MP|PWD)[})]?[\\/]|(?<![\w.:/~-])~[\\/]|(?<![\w.:/])//[\w.-]+/(?=[^\s/])|(?:(?<![\w./])|(?<=(?<!\w)-[A-Za-z]{1,2}))/(?:(?:home|Users|Volumes|cygdrive|mnt|media|root|etc|var|opt|usr|run|private|tmp|srv)/|[A-Za-z]/(?=[^\s/])))[^""<>|\r\n]*", RegexOptions.CultureInvariant)]
    private static partial Regex HostPath();

    /// <summary>name@example.com or name@192.168.1.5, but no version (node@20.11.1) and no file of a game: icon@2x.png,
    /// Hero@Run.fbx.</summary>
    [GeneratedRegex(@"[\w.%+-]+@(?:(?!v?\d+\.\d)[\w-]+(?:\.[\w-]+)*\.(?!(?:" + FileEndings + @")(?![\w-]))(?:xn--[A-Za-z0-9-]+|[A-Za-z]{2,})|(?:\d{1,3}\.){3}\d{1,3}(?![\w.-]))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Mail();

    /// <summary>Endings that are not also those of an internet address.</summary>
    private const string FileEndings = "meta|asset|prefab|anim|controller|mat|unity|uasset|umap|tscn|tres|import|fbx|obj|blend|dae|glb|gltf|png|jpe?g|tga|psd|tiff?|exr|hdr|gif|bmp|webp|svg|wav|ogg|shader|hlsl|cs|js|ts|json|txt|xml|ya?ml|dll|exe|tgz|gz|csv|pdf|html?";
}
