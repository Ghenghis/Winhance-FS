using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>MCP servers as the members of one object of a JSON file, with comments and trailing commas where the
/// assistant allows them.</summary>
internal sealed class JsonServerList : ServerList
{
    private const int MaxDepth = 256;

    private static readonly UTF8Encoding Strict = new(false, true);
    private static readonly JsonDocumentOptions Lenient = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = MaxDepth };

    private readonly AssistantFile _file;
    private readonly Part? _root;
    private readonly Member? _section;

    public JsonServerList(string text, AssistantFile file)
        : base(text)
    {
        _file = file;
        if (string.IsNullOrWhiteSpace(text))
        {
            return; // An empty file is one without servers.
        }

        _root = Parse(text, file);
        var sections = _root.Members.Where(m => m.Name == file.Section).ToList();
        _section = sections.Count > 1 ? throw new FormatException($"It has \"{file.Section}\" twice.") : sections.FirstOrDefault();
        if (_root.Type != JsonTokenType.StartObject || _section is { Value.Type: not JsonTokenType.StartObject })
        {
            throw new FormatException(_section == null ? "It is not a list of settings." : $"Its \"{file.Section}\" is not a list of servers.");
        }

        Rest = AgentFiles.Hash(string.Join('\n', _root.Members.Where(m => m != _section).Select(m => m.Name + "\n" + Of(m.Value))));
        Entries = _section?.Value.Members.Select(Entry).ToList() ?? Entries;
        if (Ours is { } ours && Entries.Count(e => e.Name == ours.Name) > 1)
        {
            throw new FormatException($"It has the server {ours.Name} twice.");
        }
    }

    public override bool IsSame(ServerEntry a, ServerEntry b)
    {
        using var one = JsonDocument.Parse(a.Text, Lenient);
        using var other = JsonDocument.Parse(b.Text, Lenient);
        return JsonElement.DeepEquals(one.RootElement, other.RootElement);
    }

    protected override ServerList Again(string text) => new JsonServerList(text, _file);

    protected override string Quote(string text) => JsonSerializer.Serialize(text, AgentFiles.Results);

    protected override string Add(string program)
    {
        var fields = _file.Style switch
        {
            EntryStyle.CommandList => new[] { "\"type\": \"local\"", $"\"command\": [{Quote(program)}]", "\"enabled\": true" },
            EntryStyle.WithType => new[] { "\"type\": \"stdio\"", $"\"command\": {Quote(program)}", "\"args\": []" },
            _ => new[] { $"\"command\": {Quote(program)}", "\"args\": []" },
        };
        return Put(OurName, (lead, unit, flat) => flat
            ? "{ " + string.Join(", ", fields) + " }"
            : "{" + string.Concat(fields.Select((f, i) => (i > 0 ? "," : string.Empty) + NewLine + lead + unit + f)) + NewLine + lead + "}");
    }

    protected override string Insert(ServerEntry entry) => Put(entry.Name, (_, _, _) => entry.Text);

    protected override string Remove(ServerEntry entry)
    {
        var members = _section!.Value.Members;
        var index = Entries.ToList().IndexOf(entry);
        var (from, to) = (members[index].Start, members[index].Value.End);
        while (from > 0 && Text[from - 1] is ' ' or '\t' or '\r' or '\n')
        {
            from--;
        }

        // The comma after it goes too; the last one takes the comma before it.
        var comma = Skip(to);
        if (Text[comma] == ',')
        {
            return Text[..from] + Text[to..comma] + Text[(comma + 1)..];
        }

        comma = index == 0 ? from : Skip(members[index - 1].Value.End);
        return index == 0 ? Text[..from] + Text[to..] : Text[..comma] + Text[(comma + 1)..from] + Text[to..];
    }

    /// <summary>The text with a new last member in the list of servers, which is made when there is none.</summary>
    /// <param name="value">Writes its value: the white space its line starts with, one step more, and whether all stays on one line.</param>
    private string Put(string name, Func<string, string, bool, string> value)
    {
        const string Step = "  ";
        if (_root == null)
        {
            return $"{{{NewLine}{Step}{Quote(_file.Section)}: {{{NewLine}{Step}{Step}{Quote(name)}: {value(Step + Step, Step, false)}{NewLine}{Step}}}{NewLine}}}{NewLine}";
        }

        var unit = _root.Members.Count > 0 && Lead(_root.Members[0].Start) is { Length: > 0 } first ? first : Step;
        if (_section == null)
        {
            var isFlat = IsFlat(_root);
            var list = value(unit + unit, unit, isFlat);
            return Append(_root, string.Empty, unit, isFlat, Quote(_file.Section) + ": " + (isFlat ? $"{{ {Quote(name)}: {list} }}" : $"{{{NewLine}{unit}{unit}{Quote(name)}: {list}{NewLine}{unit}}}"));
        }

        var outer = Lead(_section.Start) ?? unit;
        var lead = _section.Value.Members.Count > 0 && Lead(_section.Value.Members[0].Start) is { } own ? own : outer + unit;
        var flat = IsFlat(_section.Value) || IsFlat(_root);
        return Append(_section.Value, outer, lead, flat, $"{Quote(name)}: {value(lead, unit, flat)}");
    }

    /// <summary>Puts a member behind the last one and whatever comment follows that.</summary>
    /// <param name="outer">What the line of the closing bracket starts with, when there is no such line yet.</param>
    private string Append(Part list, string outer, string lead, bool flat, string member)
    {
        var last = list.Members.Count > 0 ? list.Members[^1].Value.End : (int?)null;
        var close = list.End - 1;
        var at = close;
        while (char.IsWhiteSpace(Text[at - 1]))
        {
            at--;
        }

        var before = last is not { } end ? Text[..at] : Text[Skip(end)] == ',' ? Text[..at] : Text[..end] + "," + Text[end..at];
        return flat
            ? before + " " + member + (at == close ? " " : string.Empty) + Text[at..]
            : before + NewLine + lead + member + (Text.AsSpan(at, close - at).Contains('\n') ? string.Empty : NewLine + outer) + Text[at..];
    }

    private bool IsFlat(Part part) => part.Members.Count > 0 && !Text.AsSpan(part.Start, part.End - part.Start).Contains('\n');

    /// <summary>The white space a line starts with, when nothing else is before this place in it.</summary>
    private string? Lead(int at)
    {
        var from = at;
        while (from > 0 && Text[from - 1] is ' ' or '\t')
        {
            from--;
        }

        return from > 0 && Text[from - 1] == '\n' ? Text[from..at] : null;
    }

    /// <summary>The next place that is neither white space nor a comment.</summary>
    private int Skip(int at)
    {
        while (true)
        {
            if (char.IsWhiteSpace(Text[at]))
            {
                at++;
            }
            else if (Text[at] == '/')
            {
                at = Text[at + 1] == '*' ? Text.IndexOf("*/", at + 2, StringComparison.Ordinal) + 2 : Text.IndexOfAny(new[] { '\r', '\n' }, at);
            }
            else
            {
                return at;
            }
        }
    }

    private string Of(Part part) => Text[part.Start..part.End];

    private ServerEntry Entry(Member member)
    {
        Part? Field(string name) => member.Value.Members.LastOrDefault(m => m.Name == name)?.Value;
        var command = Field("command");
        var list = command?.Items.Select(i => i.Text ?? string.Empty).ToList();
        return new ServerEntry(member.Name, Of(member.Value))
        {
            Command = list is { Count: > 0 } ? list[0] : command?.Text,
            Arguments = list is { Count: > 0 } ? list.Skip(1).ToList() : Field("args")?.Items.Select(i => i.Text ?? string.Empty).ToList() ?? new List<string>(),
            IsOff = Field("disabled")?.Type == JsonTokenType.True || Field("enabled")?.Type == JsonTokenType.False,
            CommandAt = command is { Type: JsonTokenType.String } ? (command.Start, command.End) : null,
        };
    }

    private static Part Parse(string text, AssistantFile file)
    {
        byte[] bytes;
        try
        {
            bytes = Strict.GetBytes(text);
        }
        catch (EncoderFallbackException ex)
        {
            throw new FormatException("It holds broken characters.", ex);
        }

        try
        {
            return Parse(bytes, file.Section, file.IsStrict);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            if (file.IsStrict && IsLenient(bytes, file.Section))
            {
                throw new FormatException("It has a comment, or a comma too many, which this assistant does not accept.", ex);
            }

            var line = ex is JsonException { LineNumber: { } number } ? $" Look at line {(number + 1).ToString(CultureInfo.InvariantCulture)}." : string.Empty;
            throw new FormatException("It is not valid JSON." + line, ex);
        }
    }

    private static bool IsLenient(byte[] bytes, string section)
    {
        try
        {
            Parse(bytes, section, isStrict: false);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static Part Parse(byte[] bytes, string section, bool isStrict)
    {
        var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { AllowTrailingCommas = !isStrict, CommentHandling = isStrict ? JsonCommentHandling.Disallow : JsonCommentHandling.Skip, MaxDepth = MaxDepth });
        reader.Read();
        var root = Next(ref reader, new Places(bytes), section);
        reader.Read(); // Throws when something follows the end.
        return root;
    }

    /// <summary>The value the reader is at, with what is in it.</summary>
    /// <param name="only">Of an object, the one member to look into; null for all.</param>
    private static Part Next(ref Utf8JsonReader reader, Places places, string? only)
    {
        var type = reader.TokenType;
        var start = places.Of(reader.TokenStartIndex);
        var text = type == JsonTokenType.String ? reader.GetString() : null;
        var members = new List<Member>();
        var items = new List<Part>();
        while (type == JsonTokenType.StartObject && reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var (name, at) = (reader.GetString()!, places.Of(reader.TokenStartIndex));
            reader.Read();
            if (only != null && name != only)
            {
                var (skipped, from) = (reader.TokenType, places.Of(reader.TokenStartIndex));
                reader.Skip();
                members.Add(new Member(name, at, new Part(skipped, from, places.Of(reader.BytesConsumed), null, Array.Empty<Member>(), Array.Empty<Part>())));
                continue;
            }

            members.Add(new Member(name, at, Next(ref reader, places, null)));
        }

        while (type == JsonTokenType.StartArray && reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            items.Add(Next(ref reader, places, null));
        }

        return new Part(type, start, places.Of(reader.BytesConsumed), text, members, items);
    }

    /// <summary>Where a byte of the text is among its characters. Asked in rising order.</summary>
    private sealed class Places(byte[] bytes)
    {
        private int _byte;
        private int _char;

        public int Of(long at)
        {
            _char += Encoding.UTF8.GetCharCount(bytes, _byte, (int)at - _byte);
            _byte = (int)at;
            return _char;
        }
    }

    private sealed record Part(JsonTokenType Type, int Start, int End, string? Text, IReadOnlyList<Member> Members, IReadOnlyList<Part> Items);

    /// <param name="Start">Where its name starts.</param>
    private sealed record Member(string Name, int Start, Part Value);
}
