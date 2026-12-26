using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>A file, or a table in a database, that may name project folders.</summary>
/// <param name="Source">See <see cref="Core.Features.Agent.BrokenPath.Source"/>.</param>
internal sealed record PathPlace(string Source, string File, PathFormat Format)
{
    /// <summary>Gets the program that writes this file while it runs, so that it must be closed for a change; null when there is none.</summary>
    public string? Program { get; init; }

    /// <summary>Gets the pinned project whose folder it is in; null for an app's own file.</summary>
    public string? ProjectId { get; init; }

    /// <summary>Gets the file a Unity editor holds open while it has the project open.</summary>
    public string? LockFile { get; init; }
}

/// <summary>
/// What is changed as a whole: a file's text, or one row of a database. Nothing is kept open between reading and saving.
/// </summary>
internal sealed class PathText
{
    private const int MaxFile = 16 * 1024 * 1024;

    private static readonly SqliteTable Hub = new("projects", "path", "data");
    private static readonly SqliteTable Code = new("ItemTable", "key", "value", "history.recentlyOpenedPathsList");

    private readonly PathPlace _place;
    private readonly byte[] _bytes = Array.Empty<byte>();
    private readonly Encoding _encoding = Encoding.Latin1;
    private readonly int _preamble;

    private PathText(PathPlace place, string row, string value) => (_place, Row, Text) = (place, row, row + "\n" + value);

    private PathText(PathPlace place, byte[] bytes)
    {
        (_place, _bytes) = (place, bytes);
        (_encoding, _preamble) = EncodingOf(bytes);
        Text = _encoding.GetString(bytes, _preamble, bytes.Length - _preamble);
        if (!Write(Text).AsSpan().SequenceEqual(bytes))
        {
            throw new FormatException("It cannot be written back exactly as it is.");
        }
    }

    /// <summary>Gets the whole text, without a byte order mark. A row is its key, a line break and its value.</summary>
    public string Text { get; }

    /// <summary>Gets the key of the row; null for a file.</summary>
    public string? Row { get; }

    /// <summary>
    /// Reads a place: one text for a file, one for each row of a database. Throws <see cref="IOException"/>,
    /// <see cref="UnauthorizedAccessException"/> or <see cref="FormatException"/> when it cannot be read.
    /// </summary>
    public static IReadOnlyList<PathText> Open(PathPlace place)
    {
        if (TableOf(place) is { } table)
        {
            return SqliteRows.Read(place.File, table).Select(r => new PathText(place, r.Key, r.Value)).ToList();
        }

        using var stream = new FileStream(place.File, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxFile)
        {
            throw new FormatException("It is too large to be checked.");
        }

        return new[] { new PathText(place, ReadAll(stream)) };
    }

    /// <summary>
    /// Writes the changed text whole: a new file beside it takes its place, or one database transaction. Null when done,
    /// else why nothing was changed.
    /// </summary>
    public string? Save(string text)
    {
        if (TableOf(_place) is { } table)
        {
            var (was, next) = (Split(Text), Split(text));
            return SqliteRows.Replace(_place.File, table, was, next);
        }

        var bytes = Write(text);
        if (_encoding.GetString(bytes, _preamble, bytes.Length - _preamble) != text || (_encoding is not (UTF8Encoding or UnicodeEncoding) && text.Count(NotPlain) != Text.Count(NotPlain)))
        {
            return "The new folder has letters this file's encoding cannot hold.";
        }

        var file = new FileInfo(_place.File);
        if (file.LinkTarget != null)
        {
            return "It is a link to another file.";
        }

        if (file.IsReadOnly)
        {
            return "It is read-only.";
        }

        // Nobody else may have it open, and it must be what was read.
        using (var stream = new FileStream(_place.File, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            if (!ReadAll(stream).AsSpan().SequenceEqual(_bytes))
            {
                return "It changed while it was being fixed.";
            }
        }

        var (fresh, old) = Beside(_place.File);
        File.Delete(fresh);
        using (var stream = new FileStream(fresh, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        // Keeps the file's permissions and streams. The old file waits under another name until the new one is in place.
        try
        {
            File.Replace(fresh, _place.File, old);
        }
        finally
        {
            Recover(_place.File);
        }

        return null;
    }

    /// <summary>Finishes what a crash or power cut left in the middle of <see cref="Save"/>: the file is whole again, old or new.</summary>
    public static void Recover(string file)
    {
        var (fresh, old) = Beside(file);
        if (!File.Exists(file) && File.Exists(old))
        {
            File.Move(old, file);
        }

        File.Delete(fresh);
        File.Delete(old);
    }

    private static bool NotPlain(char c) => c > 127;

    private static (string Fresh, string Old) Beside(string file) => (file + ".winhance-new", file + ".winhance-old");

    private static SqliteTable? TableOf(PathPlace place) => place.Format switch
    {
        PathFormat.HubDatabase => Hub,
        PathFormat.CodeDatabase => Code,
        _ => null,
    };

    private static (string Key, string Value) Split(string text) => text.IndexOf('\n', StringComparison.Ordinal) is var at ? (text[..at], text[(at + 1)..]) : default;

    private static byte[] ReadAll(FileStream stream)
    {
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private byte[] Write(string text)
    {
        var body = _encoding.GetBytes(text);
        var bytes = new byte[_preamble + body.Length];
        _bytes.AsSpan(0, _preamble).CopyTo(bytes);
        body.CopyTo(bytes, _preamble);
        return bytes;
    }

    /// <summary>What a byte order mark says, else UTF-8, else one character for each byte (an old code page: such a file
    /// only takes plain letters).</summary>
    private static (Encoding Encoding, int Preamble) EncodingOf(byte[] bytes)
    {
        foreach (var marked in new Encoding[] { new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true) })
        {
            if (bytes.AsSpan().StartsWith(marked.Preamble))
            {
                return (marked, marked.Preamble.Length);
            }
        }

        var utf8 = new UTF8Encoding(false, true);
        try
        {
            utf8.GetCharCount(bytes);
            return (utf8, 0);
        }
        catch (DecoderFallbackException)
        {
            return (Encoding.Latin1, 0);
        }
    }
}
