using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>How a file is written, and so how one of its fields can be changed without touching the rest.</summary>
internal enum PathFormat
{
    /// <summary>JSON, with comments and trailing commas allowed. A string holding JSON is read as JSON too.</summary>
    Json,

    /// <summary><c>[section]</c> and <c>key=value</c> lines.</summary>
    Ini,
    Xml,

    /// <summary>Anything else: only a path named exactly once is changed.</summary>
    Text,

    /// <summary>A row of Unity Hub's <c>hub.db</c>: the project's path and its JSON.</summary>
    HubDatabase,

    /// <summary>The recent list in <c>state.vscdb</c> of VS Code and its relatives.</summary>
    CodeDatabase,
}

/// <summary>
/// A string in a file: its value, and where each of its characters is in the file's text. A change of a piece of the
/// value becomes a change of that piece of the text, so everything else keeps its bytes.
/// </summary>
internal sealed class PathField
{
    private readonly PathField? _outer;
    private readonly int _start;
    private readonly int[]? _map;
    private readonly Func<string, string>? _escape;

    /// <param name="start">Where the value starts in the outer value (or the text).</param>
    /// <param name="map">Where each character starts there, plus the end; null when they are one to one.</param>
    /// <param name="escape">Writes new text the way the format needs it.</param>
    public PathField(string address, string value, PathField? outer, int start, int[]? map = null, Func<string, string>? escape = null, string? group = null)
    {
        (Address, Value, _outer, _start, _map, _escape, Group) = (address, value, outer, start, map, escape, group);
    }

    /// <summary>Gets where the field is, e.g. <c>/data/recent/0</c>. The same field has the same address next time.</summary>
    public string Address { get; }

    public string Value { get; }

    /// <summary>Gets what a name belongs to (a JSON key, an INI section): two equal names there would clash. Null for a value.</summary>
    public string? Group { get; }

    /// <summary>The change of the whole text that replaces a piece of this value.</summary>
    public (int Start, int End, string Text) InText(int start, int end, string text)
    {
        var from = _map == null ? _start + start : _map[start];
        var to = _map == null ? _start + end : _map[end];
        var written = _escape == null ? text : _escape(text);
        return _outer == null ? (from, to, written) : _outer.InText(from, to, written);
    }
}

/// <summary>Finds the strings of a text in one of the known formats.</summary>
internal static partial class PathFields
{
    private const int MaxNested = 3;

    private static readonly UTF8Encoding Strict = new(false, true);

    /// <summary>The fields in the order they are written. Throws <see cref="FormatException"/> when the text is not in the format.</summary>
    public static IReadOnlyList<PathField> Read(PathFormat format, string text)
    {
        var fields = new FieldList();
        switch (format)
        {
            case PathFormat.Json:
                Json(new PathField(string.Empty, text, null, 0), string.Empty, fields, 0);
                break;
            case PathFormat.Ini:
                Ini(text, fields);
                break;
            case PathFormat.Xml:
                Xml(text, fields);
                break;
            case PathFormat.HubDatabase or PathFormat.CodeDatabase:
                // A row as text: its key, a line break, its value (see SqliteRows).
                var split = text.IndexOf('\n', StringComparison.Ordinal);
                if (split < 0)
                {
                    throw new FormatException("Not a row.");
                }

                if (format == PathFormat.HubDatabase)
                {
                    fields.Add(new PathField("row", text[..split], null, 0, group: "rows"));
                }

                Json(new PathField(string.Empty, text[(split + 1)..], null, split + 1), string.Empty, fields, 0);
                break;
            default:
                fields.Add(new PathField("text", text, null, 0));
                break;
        }

        return fields;
    }

    private static void Json(PathField outer, string prefix, FieldList fields, int depth)
    {
        var text = outer.Value;
        byte[] bytes;
        try
        {
            bytes = Strict.GetBytes(text);
        }
        catch (EncoderFallbackException ex)
        {
            throw new FormatException("It holds broken characters.", ex);
        }

        var (atByte, atChar) = (0, 0);
        var levels = new Stack<JsonLevel>();
        string? key = null;

        // The address of the value that starts here: its property, or its place in the array.
        string Next()
        {
            var address = key ?? (levels.TryPeek(out var level) ? level.Address + "/" + level.Count++.ToString(CultureInfo.InvariantCulture) : prefix);
            key = null;
            return address;
        }

        int CharAt(int position)
        {
            atChar += Encoding.UTF8.GetCharCount(bytes, atByte, position - atByte);
            atByte = position;
            return atChar;
        }

        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = 256 });
        try
        {
            // Stops at the end of the first value: what follows it (a line break, filler) is left alone.
            do
            {
                if (!reader.Read())
                {
                    throw new FormatException("There is no JSON.");
                }

                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject or JsonTokenType.StartArray:
                        levels.Push(new JsonLevel(Next()));
                        break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray:
                        levels.Pop();
                        break;
                    case JsonTokenType.PropertyName or JsonTokenType.String:
                        var start = CharAt((int)reader.TokenStartIndex) + 1;
                        var end = CharAt((int)reader.TokenStartIndex + 1 + reader.ValueSpan.Length);
                        var (value, map) = Unescape(text, start, end);
                        if (reader.TokenType == JsonTokenType.PropertyName)
                        {
                            var parent = levels.Peek().Address;
                            key = parent + "/" + value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
                            fields.Add(new PathField(key + "~key", value, outer, start, map, EscapeJson, group: parent));
                        }
                        else
                        {
                            Value(new PathField(Next(), value, outer, start, map, EscapeJson), fields, depth);
                        }

                        break;
                    default:
                        Next();
                        break;
                }
            }
            while (levels.Count > 0);
        }
        catch (JsonException ex)
        {
            throw new FormatException("It is not valid JSON.", ex);
        }
    }

    /// <summary>Adds a string value, or what is inside when it is JSON itself.</summary>
    private static void Value(PathField field, FieldList fields, int depth)
    {
        if (depth < MaxNested && field.Value.AsSpan().TrimStart() is ['{' or '[', ..])
        {
            var inside = new FieldList();
            try
            {
                Json(field, field.Address + "~json", inside, depth + 1);
                inside.ForEach(fields.Add);
                return;
            }
            catch (FormatException)
            {
                // Just a text that starts with a bracket.
            }
        }

        fields.Add(field);
    }

    /// <summary>The value of a raw JSON string (already known to be valid) and where each character comes from.</summary>
    private static (string Value, int[] Map) Unescape(string text, int start, int end)
    {
        var value = new StringBuilder(end - start);
        var map = new List<int>(end - start + 1);
        for (var i = start; i < end; i++)
        {
            map.Add(i);
            if (text[i] != '\\')
            {
                value.Append(text[i]);
                continue;
            }

            i++;
            value.Append(text[i] switch
            {
                'b' => '\b',
                'f' => '\f',
                'n' => '\n',
                'r' => '\r',
                't' => '\t',
                'u' => (char)int.Parse(text.AsSpan(i + 1, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                var other => other,
            });
            if (text[i] == 'u')
            {
                i += 4;
            }
        }

        map.Add(end);
        return (value.ToString(), map.ToArray());
    }

    private static string EscapeJson(string text)
    {
        var written = new StringBuilder(text.Length + 4);
        foreach (var c in text)
        {
            if (c is '"' or '\\')
            {
                written.Append('\\').Append(c);
            }
            else if (c < ' ')
            {
                written.Append(CultureInfo.InvariantCulture, $"\\u{(int)c:x4}");
            }
            else
            {
                written.Append(c);
            }
        }

        return written.ToString();
    }

    private static void Ini(string text, FieldList fields)
    {
        var section = "[]";
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var at = 0; at < text.Length;)
        {
            var end = text.AsSpan(at).IndexOfAny('\r', '\n');
            end = end < 0 ? text.Length : at + end;
            var from = at;
            var to = end;
            at = end + 1;
            while (from < to && char.IsWhiteSpace(text[from]))
            {
                from++;
            }

            while (to > from && char.IsWhiteSpace(text[to - 1]))
            {
                to--;
            }

            if (from == to || text[from] is ';' or '#')
            {
                continue;
            }

            if (text[from] == '[' && text[to - 1] == ']')
            {
                section = text[from..to];
                fields.Add(new PathField(section, text[(from + 1)..(to - 1)], null, from + 1, group: "sections"));
                continue;
            }

            var equals = text.IndexOf('=', from, to - from);
            if (equals < 0)
            {
                continue;
            }

            var name = section + " " + text[from..equals].TrimEnd();
            var count = seen[name] = seen.GetValueOrDefault(name) + 1;
            var value = equals + 1;
            while (value < to && char.IsWhiteSpace(text[value]))
            {
                value++;
            }

            fields.Add(new PathField(count == 1 ? name : name + " #" + count.ToString(CultureInfo.InvariantCulture), text[value..to], null, value));
        }
    }

    /// <summary>Attribute values and element texts of well-formed XML without a DTD.</summary>
    private static void Xml(string text, FieldList fields)
    {
        var lines = LineStarts(text);
        var levels = new Stack<XmlLevel>();
        levels.Push(new XmlLevel(string.Empty));
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var at = (IXmlLineInfo)reader;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element)
                {
                    var address = levels.Peek().Child(reader.Name);
                    var empty = reader.IsEmptyElement;
                    while (reader.MoveToNextAttribute())
                    {
                        var name = lines[at.LineNumber - 1] + at.LinePosition - 1;
                        var quote = text.AsSpan(name).IndexOfAny('"', '\'') + name;
                        var end = text.IndexOf(text[quote], quote + 1);
                        Decoded(address + "/@" + reader.Name, quote + 1, end, reader.Value, text[quote], group: reader.Name == "key" ? levels.Peek().Address : null);
                    }

                    if (!empty)
                    {
                        levels.Push(new XmlLevel(address));
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement)
                {
                    levels.Pop();
                }
                else if (reader.NodeType == XmlNodeType.Text)
                {
                    var start = lines[at.LineNumber - 1] + at.LinePosition - 1;
                    var end = text.IndexOf('<', start);
                    Decoded(levels.Peek().Address + "/text()", start, end < 0 ? text.Length : end, reader.Value, '\0', group: null);
                }
            }
        }
        catch (XmlException ex)
        {
            throw new FormatException("It is not valid XML.", ex);
        }

        void Decoded(string address, int start, int end, string expected, char quote, string? group)
        {
            var (value, map) = UnescapeXml(text, start, end);

            // The reader joins some white space; a value it reads differently is not a path worth the risk.
            if (value == expected)
            {
                fields.Add(new PathField(address, value, null, start, map, t => EscapeXml(t, quote), group));
            }
        }
    }

    private static (string Value, int[] Map) UnescapeXml(string text, int start, int end)
    {
        var value = new StringBuilder(end - start);
        var map = new List<int>(end - start + 1);
        for (var i = start; i < end; i++)
        {
            var stop = text[i] == '&' ? text.IndexOf(';', i, end - i) : -1;
            var decoded = stop < 0 ? text[i].ToString() : System.Net.WebUtility.HtmlDecode(text[i..(stop + 1)]);
            foreach (var c in decoded)
            {
                map.Add(i);
                value.Append(c);
            }

            i = stop < 0 ? i : stop;
        }

        map.Add(end);
        return (value.ToString(), map.ToArray());
    }

    private static string EscapeXml(string text, char quote)
    {
        var written = text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);
        return quote switch
        {
            '"' => written.Replace("\"", "&quot;", StringComparison.Ordinal),
            '\'' => written.Replace("'", "&apos;", StringComparison.Ordinal),
            _ => written,
        };
    }

    private static List<int> LineStarts(string text)
    {
        var starts = new List<int> { 0 };
        starts.AddRange(LineBreak().Matches(text).Select(m => m.Index + m.Length));
        return starts;
    }

    [GeneratedRegex("\r\n|\r|\n")]
    private static partial Regex LineBreak();

    /// <summary>The fields of one text. A long name comes back in the address of every field below it, so a small file could fill
    /// the memory: what the addresses take together has a limit.</summary>
    private sealed class FieldList : List<PathField>
    {
        private const long MaxAddresses = 100_000_000;
        private long _addresses;

        public new void Add(PathField field)
        {
            _addresses += field.Address.Length;
            if (_addresses > MaxAddresses)
            {
                throw new FormatException("It has names that are too long to be checked.");
            }

            base.Add(field);
        }
    }

    private sealed class JsonLevel(string address)
    {
        public string Address { get; } = address;

        public int Count { get; set; }
    }

    private sealed class XmlLevel(string address)
    {
        private readonly Dictionary<string, int> _children = new(StringComparer.Ordinal);

        public string Address { get; } = address;

        public string Child(string name)
        {
            var count = _children[name] = _children.GetValueOrDefault(name) + 1;
            return $"{Address}/{name}[{count.ToString(CultureInfo.InvariantCulture)}]";
        }
    }
}
