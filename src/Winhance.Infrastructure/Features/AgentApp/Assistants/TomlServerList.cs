using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>MCP servers as the <c>[mcp_servers.name]</c> tables of a TOML file (Codex).</summary>
internal sealed class TomlServerList : ServerList
{
    private const string Section = "mcp_servers";

    private readonly IReadOnlyList<Line> _lines;

    public TomlServerList(string text)
        : base(text)
    {
        _lines = new Reader(text).Lines();
        if (_lines.GroupBy(l => (l.IsList, string.Join('\n', l.Path))).FirstOrDefault(g => !g.Key.IsList && g.Count() > 1) is { } twice)
        {
            throw new FormatException($"It has {string.Join('.', twice.First().Path)} twice.");
        }

        Rest = AgentFiles.Hash(string.Join('\n', _lines.Where(l => l.Path[0] != Section).Select(l => string.Join('.', l.Path) + "\n" + Text[l.Start..l.End].TrimEnd())));
        Entries = Servers().GroupBy(s => s.Name).Select(Entry).ToList();
    }

    public override bool IsSame(ServerEntry a, ServerEntry b) => Written(a) == Written(b);

    protected override ServerList Again(string text) => new TomlServerList(text);

    /// <summary>Gets a text between single quotes, where a backslash is a backslash, unless it has such a quote itself.</summary>
    protected override string Quote(string text) => !text.Contains('\'') && !text.Any(char.IsControl) ? $"'{text}'"
        : "\"" + string.Concat(text.Select(c => c is '"' or '\\' ? "\\" + c : c < ' ' ? $"\\u{(int)c:X4}" : c.ToString())) + "\"";

    protected override string Add(string program) => Behind($"[{Section}.{OurName}]{NewLine}command = {Quote(program)}{NewLine}");

    protected override string Insert(ServerEntry entry) => Behind(entry.Text + NewLine);

    protected override string Remove(ServerEntry entry)
    {
        var rest = new StringBuilder(Text);
        foreach (var (start, end) in Blocks(entry.Name).Reverse())
        {
            // The empty line that set it apart goes with it, unless it is needed for what follows.
            var from = start;
            if (Text[..from].EndsWith("\n" + NewLine, StringComparison.Ordinal) && (end == Text.Length || Text[end] is '\r' or '\n'))
            {
                from -= NewLine.Length;
            }

            rest.Remove(from, end - from);
        }

        return rest.ToString();
    }

    /// <summary>Without empty lines: they count as part of a server or not, by what stands before and after them.</summary>
    protected override string Written(ServerEntry entry) => string.Join('\n', entry.Text.Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0));

    /// <summary>A table can always follow at the end; what is there keeps its place.</summary>
    private string Behind(string block) => _lines.Any(l => l is { Path: [Section] } && (l.Value != null || l.IsList))
        ? throw new FormatException(Unusual)
        : Text + (Text.Length == 0 ? string.Empty : Text.EndsWith('\n') ? NewLine : NewLine + NewLine) + block;

    /// <summary>Each value of each server: its table, its lines, and what is written between braces.</summary>
    private IEnumerable<(string Name, string Field, Value? Value)> Servers()
    {
        foreach (var line in _lines.Where(l => l.Path[0] == Section))
        {
            var fields = line.Value == null ? new[] { (line.Path, (Value?)null) } : Inside(line.Path, line.Value);
            foreach (var (path, value) in fields.Where(f => f.Item1.Count > 1))
            {
                yield return (path[1], string.Join('.', path.Skip(2)), value);
            }
        }
    }

    private static IEnumerable<(IReadOnlyList<string>, Value?)> Inside(IReadOnlyList<string> path, Value value) => value.Members.Count == 0
        ? new[] { (path, (Value?)value) }
        : value.Members.SelectMany(m => Inside(path.Concat(m.Path).ToList(), m.Value));

    private ServerEntry Entry(IGrouping<string, (string Name, string Field, Value? Value)> server)
    {
        Value? Field(string name) => server.FirstOrDefault(f => f.Field == name).Value;
        var command = Field("command");
        return new ServerEntry(server.Key, string.Concat(Blocks(server.Key).Select(b => Text[b.Start..b.End])).TrimEnd('\r', '\n'))
        {
            Command = command?.Text,
            Arguments = Field("args")?.Items.Select(i => i.Text ?? string.Empty).ToList() ?? new List<string>(),
            IsOff = Field("enabled") is { } on && Text[on.Start..on.End] == "false",
            CommandAt = command?.Text == null ? null : (command.Start, command.End),
        };
    }

    /// <summary>The whole lines that are about one server only, those that follow each other as one piece. A comment above
    /// another of its tables is no part of it: it can be a server somebody turned off.</summary>
    private IReadOnlyList<(int Start, int End)> Blocks(string name)
    {
        var blocks = new List<(int Start, int End)>();
        var (isGoingOn, end) = (false, 0);
        foreach (var line in _lines)
        {
            var isIts = line.Path.Count > 1 && line.Path[0] == Section && line.Path[1] == name;
            if (isIts)
            {
                isGoingOn &= line.Value != null || !Text.AsSpan(end, line.Start - end).Contains('#');
                blocks.Add(isGoingOn ? (blocks[^1].Start, line.End) : (line.Start, line.End));
                if (isGoingOn)
                {
                    blocks.RemoveAt(blocks.Count - 2);
                }
            }

            (isGoingOn, end) = (isIts, line.End);
        }

        return blocks;
    }

    /// <summary>A table's name, or a key with its value.</summary>
    /// <param name="Path">The key from the top, e.g. <c>mcp_servers, name, command</c>.</param>
    /// <param name="Value">Null for a table's name.</param>
    /// <param name="Start">Where its line starts.</param>
    /// <param name="End">Behind its line end.</param>
    /// <param name="IsList">A <c>[[table]]</c>, which may come again.</param>
    private sealed record Line(IReadOnlyList<string> Path, Value? Value, int Start, int End, bool IsList);

    /// <param name="Text">What a string says; null for anything else.</param>
    private sealed record Value(int Start, int End, string? Text, IReadOnlyList<Value> Items, IReadOnlyList<(IReadOnlyList<string> Path, Value Value)> Members);

    /// <summary>Reads TOML just far enough to know what belongs where. Throws <see cref="FormatException"/>.</summary>
    private sealed class Reader(string text)
    {
        private const int MaxDepth = 100;

        private int _at;
        private int _depth;

        private char Now => _at < text.Length ? text[_at] : '\0';

        public IReadOnlyList<Line> Lines()
        {
            var lines = new List<Line>();
            IReadOnlyList<string> table = Array.Empty<string>();
            var tables = 0;
            while (true)
            {
                Blank(lineEnds: true);
                if (_at == text.Length)
                {
                    return lines;
                }

                var start = text.AsSpan(0, _at).LastIndexOf('\n') + 1;
                if (Now != '[')
                {
                    var key = Key();
                    Expect('=');
                    var value = Next();
                    lines.Add(new Line(table.Concat(key).ToList(), value, start, LineEnd(), IsList: tables > 0));
                    continue;
                }

                _at++;
                var isList = Now == '[';
                _at += isList ? 1 : 0;
                Blank(lineEnds: false);
                table = Key();
                Expect(']');
                if (isList)
                {
                    Expect(']');
                }

                // Below a [[table]] the same names come again.
                tables = isList ? 1 : lines.Exists(l => l.IsList && l.Value == null && l.Path.Count <= table.Count && l.Path.SequenceEqual(table.Take(l.Path.Count))) ? 1 : 0;
                lines.Add(new Line(table, null, start, LineEnd(), IsList: tables > 0));
            }
        }

        private FormatException Wrong() => new($"It is not valid TOML. Look at line {(text.AsSpan(0, Math.Min(_at, text.Length)).Count('\n') + 1).ToString(CultureInfo.InvariantCulture)}.");

        private void Expect(char wanted)
        {
            Blank(lineEnds: false);
            _at = Now == wanted ? _at + 1 : throw Wrong();
            Blank(lineEnds: false);
        }

        /// <summary>Goes past white space, and over line ends and comments where they may be.</summary>
        private void Blank(bool lineEnds)
        {
            while (Now is ' ' or '\t' || (lineEnds && Now is '\r' or '\n' or '#'))
            {
                _at = Now == '#' ? End(_at) : _at + 1;
            }
        }

        private int End(int from) => text.IndexOf('\n', from) is var end and >= 0 ? end : text.Length;

        /// <summary>Only a comment may follow on the line. Answers where the next line starts.</summary>
        private int LineEnd()
        {
            Blank(lineEnds: false);
            if (Now is not ('#' or '\r' or '\n') && _at < text.Length)
            {
                throw Wrong();
            }

            return _at = Math.Min(text.Length, End(_at) + 1);
        }

        private List<string> Key()
        {
            var parts = new List<string>();
            while (true)
            {
                Blank(lineEnds: false);
                if (Now is '"' or '\'')
                {
                    parts.Add(Quoted());
                }
                else
                {
                    var from = _at;
                    while (char.IsAsciiLetterOrDigit(Now) || Now is '_' or '-')
                    {
                        _at++;
                    }

                    parts.Add(_at > from ? text[from.._at] : throw Wrong());
                }

                Blank(lineEnds: false);
                if (Now != '.')
                {
                    return parts;
                }

                _at++;
            }
        }

        private Value Next()
        {
            var start = _at;
            var items = new List<Value>();
            var members = new List<(IReadOnlyList<string>, Value)>();
            switch (Now)
            {
                case '"' or '\'':
                    var said = Quoted();
                    return new Value(start, _at, said, items, members);
                case '[':
                    Each(']', () => items.Add(Next()));
                    break;
                case '{':
                    Each('}', () =>
                    {
                        var key = Key();
                        Expect('=');
                        members.Add((key, Next()));
                    });
                    break;
                default:
                    // A number, a date or true and false.
                    while (char.IsAsciiLetterOrDigit(Now) || Now is '+' or '-' or '_' or '.' or ':' || (Now == ' ' && _at + 1 < text.Length && char.IsAsciiDigit(text[_at + 1])))
                    {
                        _at++;
                    }

                    if (_at == start)
                    {
                        throw Wrong();
                    }

                    break;
            }

            return new Value(start, _at, null, items, members);
        }

        /// <summary>What is between brackets, with commas.</summary>
        private void Each(char close, Action one)
        {
            _at++;
            _depth = _depth < MaxDepth ? _depth + 1 : throw Wrong(); // a damaged file must not use up the stack
            while (true)
            {
                Blank(lineEnds: true);
                if (Now == close)
                {
                    _at++;
                    _depth--;
                    return;
                }

                one();
                Blank(lineEnds: true);
                if (Now == ',')
                {
                    _at++;
                }
                else if (Now != close)
                {
                    throw Wrong();
                }
            }
        }

        private string Quoted()
        {
            var quote = Now;
            var isLong = text.AsSpan(_at).StartsWith(new string(quote, 3));
            _at += isLong ? 3 : 1;
            var said = new StringBuilder();
            while (true)
            {
                if (_at >= text.Length || (!isLong && Now is '\r' or '\n'))
                {
                    throw Wrong();
                }

                if (Now == quote && (!isLong || text.AsSpan(_at).StartsWith(new string(quote, 3))))
                {
                    _at += isLong ? 3 : 1;

                    // Up to two more quotes at the end of a long text belong to it.
                    while (isLong && Now == quote)
                    {
                        said.Append(quote);
                        _at++;
                    }

                    return said.ToString();
                }

                if (quote == '\'' || Now != '\\')
                {
                    said.Append(Now);
                    _at++;
                    continue;
                }

                _at++;
                Escaped(said, isLong);
            }
        }

        private void Escaped(StringBuilder said, bool isLong)
        {
            const string Letters = "btnfre\"\\";
            const string Meant = "\b\t\n\f\r\u001b\"\\";
            var digits = Now switch { 'x' => 2, 'u' => 4, 'U' => 8, _ => 0 };
            if (digits > 0)
            {
                if (_at + digits >= text.Length || !uint.TryParse(text.AsSpan(_at + 1, digits), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code) || !Rune.IsValid(code))
                {
                    throw Wrong();
                }

                said.Append(new Rune(code).ToString());
                _at += digits + 1;
            }
            else if (Letters.IndexOf(Now) is var letter and >= 0)
            {
                said.Append(Meant[letter]);
                _at++;
            }
            else if (isLong && char.IsWhiteSpace(Now))
            {
                // A backslash at the end of a line joins it with the next.
                while (char.IsWhiteSpace(Now))
                {
                    _at++;
                }
            }
            else
            {
                throw Wrong();
            }
        }
    }
}
