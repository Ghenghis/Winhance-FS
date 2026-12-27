using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Board;

/// <summary>
/// Checks a HermesProof evidence ledger: every entry must have the hash of its own contents and name the hash of the one
/// before it. The file is read as a stream, line by line; of one that is too large only the newest part is checked, and the
/// result says so. A last line without its end is still being written, so it is left for the next look. Breaks the project
/// documented (<c>PROOF/evidence-ledger-checkpoints.json</c>, itself hashed) count as accepted, as they do for HermesProof.
/// </summary>
internal sealed class HermesLedger
{
    /// <summary>The most that is checked at once.</summary>
    internal const long MaxLedger = 32L * 1024 * 1024;

    private const int MaxCheckpoint = 256 * 1024;
    private const int MaxLine = 4 * 1024 * 1024;

    /// <summary>The longest entry that is taken apart; it takes many times its size then.</summary>
    private const int MaxLine = 4 * 1024 * 1024;

    private readonly IReadOnlyList<Dictionary<string, object?>> _accepted;
    private readonly Dictionary<string, DateTime> _seen = new(StringComparer.Ordinal);
    private string? _before;
    private string? _problem;
    private int _breaks;
    private int _allowed;
    private int _line;
    private bool _isTooLong;

    private HermesLedger(IReadOnlyList<Dictionary<string, object?>> accepted) => _accepted = accepted;

    /// <summary>What a check found.</summary>
    /// <param name="Seen">When each agent added its last entry.</param>
    internal sealed record Result(BoardLedger Ledger, IReadOnlyDictionary<string, DateTime> Seen);

    public static string CheckpointOf(string project) => Path.Combine(project, "PROOF", "evidence-ledger-checkpoints.json");

    public static Result Check(string file, string project, long most = MaxLedger, CancellationToken cancellationToken = default)
    {
        var nobody = new Dictionary<string, DateTime>();
        if (!Directory.Exists(Path.GetDirectoryName(file)) || !File.Exists(file))
        {
            return new Result(new BoardLedger(LedgerState.None, null), nobody);
        }

        if (HermesFiles.IsLink(Path.GetDirectoryName(file)!) || HermesFiles.IsLink(file))
        {
            return new Result(new BoardLedger(LedgerState.Unchecked, "The evidence ledger is a link to another place, so it is not read."), nobody);
        }

        var ledger = new HermesLedger(Accepted(project));
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.SequentialScan);
            var isWhole = stream.Length <= most;
            stream.Position = isWhole ? 0 : stream.Length - most;
            ledger._line = isWhole ? 0 : int.MinValue;
            ledger.Read(stream, stream.Length - stream.Position, isWhole, cancellationToken);
            return new Result(ledger.Ruling(isWhole), ledger._seen);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Result(new BoardLedger(LedgerState.Unchecked, "The evidence ledger cannot be read now."), nobody);
        }
    }

    private BoardLedger Ruling(bool isWhole) =>
        _problem != null ? new BoardLedger(LedgerState.Broken, _breaks == 1 ? _problem : $"{_problem} Breaks in all: {_breaks}.")
        : _isTooLong ? new BoardLedger(LedgerState.Unchecked, "The evidence ledger has an entry that is too large to check.")
        : !isWhole ? new BoardLedger(LedgerState.Unchecked, "The evidence ledger is too large to check at once. Its newest part fits together.")
        : new BoardLedger(LedgerState.Whole, _allowed == 0 ? null : $"Old breaks the project documented itself: {_allowed}.");

    private void Read(Stream stream, long length, bool isWhole, CancellationToken cancellationToken)
    {
        var part = new byte[64 * 1024];
        using var line = new MemoryStream();
        for (var skip = !isWhole; length > 0;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = stream.Read(part, 0, (int)Math.Min(part.Length, length));
            if (read == 0)
            {
                break;
            }

            length -= read;
            var rest = part.AsSpan(0, read);
            for (int end; (end = rest.IndexOf((byte)'\n')) >= 0; rest = rest[(end + 1)..])
            {
                Add(rest[..end]);
                if (skip)
                {
                    skip = false; // the first line of a part is not whole
                }
                else if (line.Length > MaxLine)
                {
                    (_isTooLong, _before) = (true, null); // whether the next one follows it cannot be told
                    _line++;
                }
                else if (line.Length > 0)
                {
                    Look(line.GetBuffer().AsSpan(0, (int)line.Length));
                }

                line.SetLength(0);
            }

            Add(rest);
        }

        // Of a line that is too long no more is kept than shows that it is.
        void Add(ReadOnlySpan<byte> bytes) => line.Write(line.Length > MaxLine ? default : bytes);
    }

    private void Look(ReadOnlySpan<byte> line)
    {
        var index = _line++;

        // Bytes that are no text are replaced first, as Node does before it reads them.
        var entry = line.Length > MaxLine ? null : HermesJson.Parse(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(line)));
        if (entry == null)
        {
            Break(index < 0 ? "A line of the evidence ledger is damaged." : $"Line {index + 1} of the evidence ledger is damaged.");
            return;
        }

        if (HermesBridge.Word(entry, "owner") is { } owner && HermesBridge.Time(entry, "ts_utc") is { } at && (!_seen.TryGetValue(owner, out var last) || last < at))
        {
            _seen[owner] = at;
        }

        if (entry.GetValueOrDefault("entry_hash") is not string hash || !entry.ContainsKey("prev_hash"))
        {
            return; // from before HermesProof had a chain
        }

        var name = HermesBridge.Word(entry, "id") is { } id ? OutsideText.Name(id) : "without a name";
        if (HermesJson.Hash(entry, "entry_hash") != hash)
        {
            Break($"Entry {name} of the evidence ledger was changed after it was written.");
            return;
        }

        if (_before != null && entry["prev_hash"] as string != _before)
        {
            if (IsAccepted(entry, index))
            {
                _allowed++;
            }
            else
            {
                Break($"Entry {name} of the evidence ledger does not follow the one before it.");
            }
        }

        _before = hash;
    }

    private void Break(string problem)
    {
        _problem ??= problem;
        _breaks++;
    }

    /// <param name="index">The entry's place in the file; below 0 when only the end of the file is read.</param>
    private bool IsAccepted(Dictionary<string, object?> entry, int index) => _accepted.Any(a =>
    {
        var id = a.GetValueOrDefault("id") as string;
        var place = a.GetValueOrDefault("index") as double?;
        return (a.GetValueOrDefault("reason") as string ?? "prev_hash") == "prev_hash"
            && (id != null || (place != null && index >= 0))
            && (place == null || index < 0 || place == index)
            && new[] { "id", "prev_entry_id", "ts_utc" }.All(n => a.GetValueOrDefault(n) is not string s || s.Length == 0 || s == entry.GetValueOrDefault(n) as string);
    });

    private static IReadOnlyList<Dictionary<string, object?>> Accepted(string project)
    {
        var file = CheckpointOf(project);
        try
        {
            if (File.Exists(file) && !HermesFiles.IsLink(Path.GetDirectoryName(file)!) && !HermesFiles.IsLink(file)
                && HermesFiles.Bytes(file, MaxCheckpoint) is { } bytes && HermesJson.Parse(bytes) is { } list
                && list.GetValueOrDefault("checkpoint_hash") as string == HermesJson.Hash(list, "checkpoint_hash"))
            {
                return (list.GetValueOrDefault("accepted_breaks") as List<object?>)?.OfType<Dictionary<string, object?>>().ToList() ?? new List<Dictionary<string, object?>>();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Then no break is accepted, and the result says what is broken.
        }

        return Array.Empty<Dictionary<string, object?>>();
    }
}
