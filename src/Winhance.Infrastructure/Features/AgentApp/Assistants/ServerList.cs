using System;
using System.Collections.Generic;
using System.Linq;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp.Assistants;

/// <summary>One MCP server as a settings file has it.</summary>
/// <param name="Text">Its whole entry as it is written. It can hold keys: never shown, logged or put into a plan.</param>
internal sealed record ServerEntry(string Name, string Text)
{
    /// <summary>Gets the program it starts; null when it names none (a server on the network).</summary>
    public string? Command { get; init; }

    public IReadOnlyList<string> Arguments { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether it is turned off in the assistant.</summary>
    public bool IsOff { get; init; }

    /// <summary>Gets where the program is written in the file, with its quotes; null when it cannot be changed there.</summary>
    public (int Start, int End)? CommandAt { get; init; }
}

/// <summary>
/// The MCP servers in the text of a settings file. A change is made at the entry's own place in the text, so everything
/// else keeps its bytes: comments, order, unknown fields, line ends. It is only given when reading the result again shows
/// the entry as wanted and everything else as it was.
/// </summary>
internal abstract class ServerList(string text)
{
    /// <summary>What the server is called in the assistants' settings.</summary>
    public const string OurName = "winhance-fs";

    public const string OurProgram = DriveCare.GuardBackupOperation.CheckerName;

    protected const string Unusual = "The file is written in an unusual way. Change it by hand.";

    public IReadOnlyList<ServerEntry> Entries { get; protected init; } = Array.Empty<ServerEntry>();

    /// <summary>Gets the Winhance-FS entry: by its name, else the one that starts the server program.</summary>
    public ServerEntry? Ours => Entries.FirstOrDefault(e => e.Name.Equals(OurName, StringComparison.OrdinalIgnoreCase)) ?? Entries.FirstOrDefault(StartsOurs);

    protected string Text { get; } = text;

    /// <summary>Gets the line end the file uses.</summary>
    protected string NewLine { get; } = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    /// <summary>Gets a hash of what the file has beside MCP servers.</summary>
    protected string Rest { get; init; } = AgentFiles.Hash(string.Empty);

    /// <summary>Throws <see cref="FormatException"/> when the text is not in the file's format.</summary>
    public static ServerList Read(string text, AssistantFile file) => file.IsToml ? new TomlServerList(text) : new JsonServerList(text, file);

    public static bool StartsOurs(ServerEntry entry) => FileName(entry.Command).Equals(OurProgram, StringComparison.OrdinalIgnoreCase);

    /// <summary>The text with a new Winhance-FS entry.</summary>
    public string WithOurs(string program) => Checked(Add(program), e => e?.Command == program);

    /// <summary>The text with the entry pointing to another program; its other fields stay.</summary>
    public string Pointing(ServerEntry entry, string program) => entry.CommandAt is not { } at
        ? throw new FormatException(Unusual)
        : Checked(Text[..at.Start] + Quote(program) + Text[at.End..], e => e?.Command == program && e.Arguments.SequenceEqual(entry.Arguments));

    public string Without(ServerEntry entry) => Checked(Remove(entry), e => e == null || e.Name != entry.Name);

    /// <summary>The text with an entry that was taken out before.</summary>
    public string WithAgain(ServerEntry entry) => Checked(Insert(entry), e => e != null && IsSame(e, entry));

    /// <summary>Whether two entries say the same, however they are laid out.</summary>
    public abstract bool IsSame(ServerEntry a, ServerEntry b);

    protected static string FileName(string? path) => path == null ? string.Empty : path[(path.LastIndexOfAny(new[] { '\\', '/' }) + 1)..];

    protected abstract ServerList Again(string text);

    protected abstract string Add(string program);

    protected abstract string Insert(ServerEntry entry);

    protected abstract string Remove(ServerEntry entry);

    protected abstract string Quote(string text);

    /// <summary>What of an entry must stay as it is when another one is changed.</summary>
    protected virtual string Written(ServerEntry entry) => entry.Text;

    private string Checked(string changed, Func<ServerEntry?, bool> isWanted)
    {
        ServerList after;
        try
        {
            after = Again(changed);
        }
        catch (FormatException ex)
        {
            throw new FormatException(Unusual, ex); // the changed text, not the user's file, would be wrong
        }

        var name = Ours?.Name ?? after.Ours?.Name;
        IEnumerable<(string, string)> Others(ServerList list) => list.Entries.Where(e => e.Name != name).Select(e => (e.Name, Written(e)));
        return isWanted(after.Entries.FirstOrDefault(e => e.Name == name)) && after.Rest == Rest && Others(this).SequenceEqual(Others(after)) ? changed : throw new FormatException(Unusual);
    }
}
