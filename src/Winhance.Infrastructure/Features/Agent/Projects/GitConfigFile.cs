using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>
/// The values of one Git configuration file (also .gitmodules). Files it includes are not read, and nothing it names
/// (programs, hooks, filters) is run.
/// </summary>
internal sealed class GitConfigFile
{
    private readonly List<(string Section, string Name, string Key, string Value)> _values = new();

    public static GitConfigFile Parse(string text)
    {
        var file = new GitConfigFile();
        var (section, name) = (string.Empty, string.Empty);
        foreach (var raw in text.Replace("\\\r\n", string.Empty).Replace("\\\n", string.Empty).Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                var end = line.LastIndexOf(']');
                var head = end < 0 ? line[1..] : line[1..end];
                var quote = head.IndexOf('"');
                section = (quote < 0 ? head : head[..quote]).Trim().ToLowerInvariant();
                name = quote < 0 ? string.Empty : Unquote(head[quote..]);
                if (quote < 0 && section.IndexOf('.') is > 0 and var dot)
                {
                    (section, name) = (section[..dot], section[(dot + 1)..]);
                }
            }
            else if (line.Length > 0 && line[0] is not ('#' or ';') && section.Length > 0)
            {
                var equals = line.IndexOf('=');
                file._values.Add((section, name, (equals < 0 ? line : line[..equals]).Trim().ToLowerInvariant(), equals < 0 ? "true" : Unquote(line[(equals + 1)..].Trim())));
            }
        }

        return file;
    }

    /// <summary>The last value of a key; null when there is none.</summary>
    public string? Get(string section, string key, string name = "") =>
        _values.LastOrDefault(v => v.Section == section && v.Key == key && v.Name == name).Value;

    public IEnumerable<string> Names(string section) => _values.Where(v => v.Section == section && v.Name.Length > 0).Select(v => v.Name).Distinct(StringComparer.Ordinal);

    public bool Has(string section) => _values.Any(v => v.Section == section);

    private static string Unquote(string value)
    {
        var text = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                i++;
                text.Append(value[i] switch { 'n' => '\n', 't' => '\t', _ => value[i] });
            }
            else if (value[i] == '"')
            {
                quoted = !quoted;
            }
            else if (!quoted && value[i] is '#' or ';')
            {
                break;
            }
            else
            {
                text.Append(value[i]);
            }
        }

        return quoted ? text.ToString() : text.ToString().TrimEnd();
    }
}

/// <summary>What a remote address may say outside the repository: the host and path, never a user name or password.</summary>
internal static class RemoteAddress
{
    /// <summary>E.g. <c>github.com/owner/game</c>; null for a folder on this PC or something unreadable.</summary>
    public static string? Public(string? address)
    {
        if (string.IsNullOrWhiteSpace(address) || IsLocal(address))
        {
            return null;
        }

        var text = address.Trim();
        var scheme = text.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
        {
            text = text[(scheme + 3)..];
        }

        var slash = text.IndexOf('/');
        var host = slash < 0 ? text : text[..slash];
        var path = slash < 0 ? string.Empty : text[(slash + 1)..];
        host = host[(host.LastIndexOf('@') + 1)..];
        if (host.IndexOf(':') is >= 0 and var colon)
        {
            // host:port in an address with a scheme, host:path in the short form of ssh.
            path = scheme >= 0 ? path : host[(colon + 1)..] + (slash < 0 ? string.Empty : "/" + path);
            host = host[..colon];
        }

        path = path.Split('?', '#')[0].Trim('/');
        path = path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;
        return host.Length == 0 || path.Length == 0 ? null : (host + "/" + path).ToLowerInvariant();
    }

    /// <summary>One text for every way to write the same address; never shown.</summary>
    public static string? Key(string? address) =>
        Public(address) ?? (string.IsNullOrWhiteSpace(address) ? null : "local:" + AgentFiles.Hash(address.Trim().Replace('\\', '/').TrimEnd('/').ToUpperInvariant()));

    private static bool IsLocal(string address) =>
        address.StartsWith("file:", StringComparison.OrdinalIgnoreCase) || address.StartsWith('/') || address.StartsWith('\\') || address.StartsWith('.')
        || (address.Length > 2 && address[1] == ':' && address[2] is '\\' or '/');
}
