using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>
/// A file of lines that is only ever added to. A line counts once its end is written, so a crash in the middle of one
/// leaves the lines before it. While it is open nobody else can write to it.
/// </summary>
internal sealed class LineLog : IDisposable
{
    private readonly FileStream _file;

    /// <param name="mustBeNew">Fails when the file exists (<see cref="IOException"/>).</param>
    public LineLog(string file, bool mustBeNew = false)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        _file = new FileStream(file, mustBeNew ? FileMode.CreateNew : FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        Lines = ReadLines(_file, out var good);
        _file.SetLength(good);
        _file.Position = good;
    }

    /// <summary>Gets the lines it had when it was opened.</summary>
    public IReadOnlyList<string> Lines { get; }

    /// <summary>Takes the lines after the first <paramref name="count"/> away: nobody vouches for them.</summary>
    public void Keep(int count)
    {
        if (count < Lines.Count)
        {
            _file.SetLength(Lines.Take(count).Sum(l => (long)Encoding.UTF8.GetByteCount(l) + 1));
            _file.Position = _file.Length;
        }
    }

    /// <param name="onDisk">Returns only when the line is on the disk itself, not in Windows' memory.</param>
    public void Add(string line, bool onDisk = true)
    {
        _file.Write(Encoding.UTF8.GetBytes(line + "\n"));
        _file.Flush(onDisk);
    }

    public void Dispose() => _file.Dispose();

    /// <summary>The whole lines of a file; null when it cannot be read.</summary>
    public static IReadOnlyList<string>? Read(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadLines(stream, out _);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether a program has it open for writing now.</summary>
    public static bool IsHeld(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return false;
        }
        catch (IOException) when (File.Exists(file))
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static List<string> ReadLines(Stream stream, out long good)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        var bytes = copy.GetBuffer().AsSpan(0, (int)copy.Length);
        good = bytes.LastIndexOf((byte)'\n') + 1;
        var lines = new List<string>(Encoding.UTF8.GetString(bytes[..(int)good]).Split('\n'));
        lines.RemoveAt(lines.Count - 1);
        return lines;
    }
}
