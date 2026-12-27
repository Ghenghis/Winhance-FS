using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Repairs;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>One line of a copy's checkpoints.</summary>
/// <param name="Kind"><c>folder</c>, <c>part</c>, <c>chunk</c>, <c>recheck</c>, <c>done</c>, <c>there</c>, <c>failed</c>, <c>lost</c>,
/// <c>undone</c>, <c>restored</c>, <c>changed</c>, <c>invalid</c>, <c>loads</c> or <c>retired</c>.</param>
internal sealed record CopyMark(string Kind)
{
    /// <summary>Gets the file's place in the manifest.</summary>
    public int? File { get; init; }

    /// <summary>Gets the SHA-256 of the file or chunk.</summary>
    public string? Hash { get; init; }

    /// <summary>Gets which file it is on its volume; null on file systems without lasting file ids.</summary>
    public string? Id { get; init; }

    /// <summary>Gets the copy's last write time in UTC ticks.</summary>
    public long? Modified { get; init; }

    /// <summary>Gets a folder's place on its volume.</summary>
    public string? Path { get; init; }

    public IReadOnlyList<string>? Lost { get; init; }

    public string? Text { get; init; }
}

/// <summary>
/// How far one copy_verified step is: which files are copied and checked, and which chunks of the file it was in. It is
/// on this PC, not on the drives, so it is there when one of them is unplugged. Undo removes what it names, so each line is
/// sealed together with the one before it like those of a journal. What follows a line that does not fit counts as not
/// written: those files are looked at again and never taken away.
/// </summary>
internal sealed class CopyLog : IDisposable
{
    private const int SealLength = 64;

    private readonly LineLog? _file;
    private readonly RepairSeal _seal;
    private string _last;

    /// <param name="name">Which copy it is of: a log does not fit another one.</param>
    private CopyLog(string name, IReadOnlyList<string> lines, RepairSeal seal, LineLog? file)
    {
        (_file, _seal, _last) = (file, seal, name);
        var whole = 0;
        foreach (var line in lines)
        {
            if (line.Length <= SealLength || !seal.Fits(_last + line[SealLength..], line[..SealLength]) || TryParse(line[SealLength..]) is not { } mark)
            {
                break;
            }

            Apply(mark);
            _last = line[..SealLength];
            whole++;
        }

        IsEmpty = whole == 0;
        file?.Keep(whole);
    }

    /// <summary>Gets a value indicating whether there is nothing in it that this Winhance wrote.</summary>
    public bool IsEmpty { get; private set; }

    /// <summary>Gets the files whose copy is complete: made by this step (<c>done</c>) or there before (<c>there</c>).</summary>
    public Dictionary<int, CopyMark> Done { get; } = new();

    public Dictionary<int, string> Failed { get; } = new();

    /// <summary>Gets the folders it made, by their place on the volume, parents first.</summary>
    public List<string> Folders { get; } = new();

    /// <summary>Gets what could not be kept, by file or folder.</summary>
    public Dictionary<string, IReadOnlyList<string>> LostOfFolders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Gets the file that was being copied when it stopped.</summary>
    public CopyMark? Part { get; private set; }

    /// <summary>Gets the SHA-256 of the chunks of <see cref="Part"/> that are on the destination.</summary>
    public List<string> Chunks { get; } = new();

    /// <summary>Gets why the plan is not valid any more, for good.</summary>
    public string? Invalid { get; private set; }

    /// <summary>Gets what the last restore test brought back.</summary>
    public string? Restored { get; private set; }

    /// <summary>Gets the files whose original was not as copied any more at the last restore test.</summary>
    public SortedSet<int> Changed { get; } = new();

    /// <summary>Gets when the models passed their load check.</summary>
    public string? Loads { get; private set; }

    /// <summary>Gets the proposal that offers the originals to the Recycle Bin.</summary>
    public string? Retired { get; private set; }

    public static CopyLog Read(string file, RepairSeal seal) => new(Path.GetFileName(file), LineLog.Read(file) ?? Array.Empty<string>(), seal, null);

    public static CopyLog Open(string file, RepairSeal seal)
    {
        var log = new LineLog(file);
        return new CopyLog(Path.GetFileName(file), log.Lines, seal, log);
    }

    /// <param name="onDisk">False for the many small files: a line lost in a power cut only means that file is compared again.</param>
    public void Add(CopyMark mark, bool onDisk = true)
    {
        var text = JsonSerializer.Serialize(mark, AgentFiles.Json);
        _last = _seal.Of(_last + text);
        _file!.Add(_last + text, onDisk);
        IsEmpty = false;
        Apply(mark);
    }

    public void Dispose() => _file?.Dispose();

    private static CopyMark? TryParse(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<CopyMark>(line, AgentFiles.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Apply(CopyMark mark)
    {
        switch (mark.Kind)
        {
            case "folder" when mark.Path != null && VolumeRef.IsPlain(mark.Path):
                Folders.Add(mark.Path);
                break;
            case "part":
                Part = mark;
                Chunks.Clear();
                break;
            case "chunk" when mark.Hash != null:
                Chunks.Add(mark.Hash);
                break;
            case "recheck" when int.TryParse(mark.Text, out var good) && good >= 0 && good < Chunks.Count:
                Chunks.RemoveRange(good, Chunks.Count - good);
                break;
            case "done" or "there" when mark.File is { } done:
                Done[done] = mark;
                Failed.Remove(done);
                break;
            case "failed" when mark.File is { } failed:
                Failed[failed] = mark.Text ?? string.Empty;
                break;
            case "lost" when mark is { Path: not null, Lost: not null }:
                LostOfFolders[mark.Path] = mark.Lost;
                break;
            case "undone" when mark.File is { } undone:
                Done.Remove(undone);
                break;
            case "restored":
                Restored = mark.Text;
                Changed.Clear();
                break;
            case "changed" when mark.File is { } changed:
                Changed.Add(changed);
                break;
            case "invalid":
                Invalid = mark.Text;
                break;
            case "loads":
                Loads = mark.Text;
                break;
            case "retired":
                Retired = mark.Text;
                break;
        }

        if (Part != null && Done.ContainsKey(Part.File ?? -1))
        {
            Part = null;
        }
    }
}
