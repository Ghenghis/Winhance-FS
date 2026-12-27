using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>The name of a Git object: a SHA-1 (20 bytes) or SHA-256 (32 bytes), padded with zeros.</summary>
internal readonly record struct GitId(ulong A, ulong B, ulong C, ulong D)
{
    public bool IsZero => (A | B | C | D) == 0;

    public static GitId From(ReadOnlySpan<byte> bytes)
    {
        Span<byte> all = stackalloc byte[32];
        all.Clear();
        bytes.CopyTo(all);
        return new GitId(BinaryPrimitives.ReadUInt64BigEndian(all), BinaryPrimitives.ReadUInt64BigEndian(all[8..]), BinaryPrimitives.ReadUInt64BigEndian(all[16..]), BinaryPrimitives.ReadUInt64BigEndian(all[24..]));
    }

    public static GitId? Parse(string? hex, int size)
    {
        if (hex?.Length != size * 2 || hex.AsSpan().IndexOfAnyExcept("0123456789abcdefABCDEF") >= 0)
        {
            return null;
        }

        return From(Convert.FromHexString(hex));
    }

    public void CopyTo(Span<byte> all)
    {
        BinaryPrimitives.WriteUInt64BigEndian(all, A);
        BinaryPrimitives.WriteUInt64BigEndian(all[8..], B);
        BinaryPrimitives.WriteUInt64BigEndian(all[16..], C);
        BinaryPrimitives.WriteUInt64BigEndian(all[24..], D);
    }

    public string Hex(int size)
    {
        Span<byte> all = stackalloc byte[32];
        CopyTo(all);
        return Convert.ToHexString(all[..size]).ToLowerInvariant();
    }
}

internal enum GitKind
{
    Commit = 1,
    Tree = 2,
    Blob = 3,
    Tag = 4,
}

/// <summary>What reading an object's stored bytes showed.</summary>
internal enum GitBytes
{
    Missing,
    Intact,
    Damaged,

    /// <summary>There, but more would have to be read than allowed.</summary>
    NotRead,
}

/// <summary>
/// Reads a repository's objects: loose ones and packs (index version 2). Packs are opened so that Git can still replace
/// them. Objects borrowed from another repository (alternates) are not looked up. For one thread.
/// </summary>
internal sealed class GitObjects
{
    private const int MostObjectBytes = 256 << 20;
    private const long MostIndexBytes = 1L << 30;
    private const long MostKeptBytes = 64 << 20;

    private readonly string _folder;
    private readonly Dictionary<(Pack Pack, long Offset), (GitKind Kind, byte[] Data)> _kept = new();
    private readonly Dictionary<GitId, GitBytes> _checked = new();
    private readonly Dictionary<string, GitBytes> _checkedPacks = new(StringComparer.OrdinalIgnoreCase);
    private List<Pack>? _packs;
    private HashSet<GitId>? _loose;
    private long _keptBytes;

    public GitObjects(string folder, int idSize)
    {
        _folder = folder;
        IdSize = idSize;
        Borrows = File.Exists(Path.Combine(folder, "info", "alternates"));
    }

    public int IdSize { get; }

    /// <summary>Gets a value indicating whether some objects may be kept in another folder.</summary>
    public bool Borrows { get; }

    private HashSet<GitId> Loose => _loose ??= ListLoose();

    /// <summary>Gets the packs that can be read; what is only in others is missing.</summary>
    private List<Pack> Packs => _packs ??= OpenPacks();

    public bool Has(GitId id) => PackOf(id) != null || Loose.Contains(id);

    /// <summary>An object's kind and bytes; null when it is missing, damaged or larger than this reader takes.</summary>
    public (GitKind Kind, byte[] Data)? Read(GitId id) => Read(id, 0);

    /// <summary>
    /// Whether the stored bytes are still the ones Git wrote: a loose object is hashed by itself, a pack as a whole (once).
    /// </summary>
    public GitBytes Check(GitId id, ReadBudget budget, CancellationToken cancellationToken)
    {
        if (PackOf(id) is { } at)
        {
            if (!_checkedPacks.TryGetValue(at.Pack.File, out var pack) && (pack = CheckPack(at.Pack, budget, cancellationToken)) != GitBytes.NotRead)
            {
                _checkedPacks[at.Pack.File] = pack; // another comparison may have more left to read
            }

            return pack;
        }

        if (!Loose.Contains(id))
        {
            return GitBytes.Missing;
        }

        if (!_checked.TryGetValue(id, out var result))
        {
            _checked[id] = result = CheckLoose(id, budget, cancellationToken);
        }

        return result;
    }

    /// <summary>The file an object is stored in, to tell two stores that share it (hard links) from two copies.</summary>
    public string? FileOf(GitId id) => PackOf(id) is { } at ? at.Pack.File : Loose.Contains(id) ? LooseFile(id) : null;

    /// <summary>Closes the packs and lets go of the memory. They are opened again when they are needed.</summary>
    public void Close()
    {
        _packs?.ForEach(p => p.Dispose());
        _packs = null;
        _loose = null;
        _kept.Clear();
        _keptBytes = 0;
    }

    /// <summary>Hashes the way Git names objects: kind, length, zero byte, content.</summary>
    public static IncrementalHash StartId(int idSize, GitKind kind, long length)
    {
        var hash = IncrementalHash.CreateHash(idSize == 32 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes($"{kind.ToString().ToLowerInvariant()} {length}\0"));
        return hash;
    }

    private (Pack Pack, long Offset)? PackOf(GitId id)
    {
        foreach (var pack in Packs)
        {
            if (pack.Find(id) is { } offset)
            {
                return (pack, offset);
            }
        }

        return null;
    }

    private (GitKind Kind, byte[] Data)? Read(GitId id, int depth)
    {
        try
        {
            return PackOf(id) is { } at ? ReadPacked(at.Pack, at.Offset, depth)
                : Loose.Contains(id) ? ReadLoose(id)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
        {
            return null;
        }
    }

    private List<Pack> OpenPacks()
    {
        try
        {
            var packs = Path.Combine(_folder, "pack");
            return !Directory.Exists(packs) ? new List<Pack>()
                : Directory.EnumerateFiles(packs, "*.idx").Order(StringComparer.OrdinalIgnoreCase).Select(i => Pack.Open(i, IdSize)).OfType<Pack>().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new List<Pack>();
        }
    }

    private (GitKind Kind, byte[] Data) ReadPacked(Pack pack, long offset, int depth)
    {
        if (depth > 50)
        {
            throw new InvalidDataException("Deltas refer to each other.");
        }

        var deltas = new Stack<byte[]>();
        long held = 0; // of all deltas at once: each can be a few bytes in the pack and very large here
        var at = offset;
        (GitKind Kind, byte[] Data) value;
        while (true)
        {
            if (_kept.TryGetValue((pack, at), out value))
            {
                break;
            }

            var (type, size, next) = pack.Header(at);
            held += size;
            if (size < 0 || held > MostObjectBytes || deltas.Count > 5000)
            {
                throw new InvalidDataException("An object is too large to read.");
            }

            if (type is >= 1 and <= 4)
            {
                value = ((GitKind)type, pack.Inflate(next, (int)size));
                Keep(pack, at, value);
                break;
            }

            if (type == 6)
            {
                var (back, start) = pack.BackOffset(next);
                deltas.Push(pack.Inflate(start, (int)size));
                if (back <= 0 || back >= at)
                {
                    throw new InvalidDataException("A delta's base is outside the pack.");
                }

                at -= back;
            }
            else if (type == 7)
            {
                var id = pack.Id(next);
                deltas.Push(pack.Inflate(next + IdSize, (int)size));
                value = Read(id, depth + 1) ?? throw new InvalidDataException("A delta's base is missing.");
                break;
            }
            else
            {
                throw new InvalidDataException("Not an object.");
            }
        }

        if (deltas.Count > 0)
        {
            while (deltas.TryPop(out var delta))
            {
                value = (value.Kind, Apply(value.Data, delta));
            }

            Keep(pack, offset, value);
        }

        return value;
    }

    private void Keep(Pack pack, long offset, (GitKind Kind, byte[] Data) value)
    {
        if (value.Kind == GitKind.Blob || value.Data.Length > MostKeptBytes / 8)
        {
            return;
        }

        if (_keptBytes + value.Data.Length > MostKeptBytes)
        {
            _kept.Clear();
            _keptBytes = 0;
        }

        if (_kept.TryAdd((pack, offset), value))
        {
            _keptBytes += value.Data.Length;
        }
    }

    private static byte[] Apply(byte[] source, byte[] delta)
    {
        var at = 0;
        if (Length(delta, ref at) != source.Length)
        {
            throw new InvalidDataException("A delta does not fit its base.");
        }

        var size = Length(delta, ref at);
        if (size > MostObjectBytes)
        {
            throw new InvalidDataException("An object is too large to read.");
        }

        var result = new byte[size];
        var end = 0;
        while (at < delta.Length)
        {
            int code = Next();
            if ((code & 0x80) != 0)
            {
                int from = 0, count = 0;
                for (var i = 0; i < 4; i++)
                {
                    from |= (code & (1 << i)) != 0 ? Next() << (8 * i) : 0;
                }

                for (var i = 0; i < 3; i++)
                {
                    count |= (code & (0x10 << i)) != 0 ? Next() << (8 * i) : 0;
                }

                count = count == 0 ? 0x10000 : count;
                Copy(source, from, count);
            }
            else if (code != 0)
            {
                Copy(delta, at, code);
                at += code;
            }
            else
            {
                throw new InvalidDataException("Not a delta.");
            }
        }

        return end == result.Length ? result : throw new InvalidDataException("A delta is cut short.");

        int Next() => at < delta.Length ? delta[at++] : throw new InvalidDataException("A delta is cut short.");

        void Copy(byte[] data, int from, int count)
        {
            if (from < 0 || from > data.Length - count || end > result.Length - count)
            {
                throw new InvalidDataException("A delta reaches outside its data.");
            }

            data.AsSpan(from, count).CopyTo(result.AsSpan(end));
            end += count;
        }

        static long Length(byte[] data, ref int at)
        {
            long value = 0;
            for (var shift = 0; ; shift += 7)
            {
                if (at >= data.Length || shift > 56)
                {
                    throw new InvalidDataException("Not a delta.");
                }

                var b = data[at++];
                value |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    return value;
                }
            }
        }
    }

    private HashSet<GitId> ListLoose()
    {
        var found = new HashSet<GitId>();
        try
        {
            foreach (var folder in Directory.Exists(_folder) ? Directory.EnumerateDirectories(_folder, "??") : Array.Empty<string>())
            {
                foreach (var file in Directory.EnumerateFiles(folder))
                {
                    if (GitId.Parse(Path.GetFileName(folder) + Path.GetFileName(file), IdSize) is { } id)
                    {
                        found.Add(id);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Those not listed count as missing.
        }

        return found;
    }

    private string LooseFile(GitId id)
    {
        var hex = id.Hex(IdSize);
        return Path.Combine(_folder, hex[..2], hex[2..]);
    }

    private (GitKind Kind, byte[] Data) ReadLoose(GitId id)
    {
        using var file = SharedFile.Open(LooseFile(id));
        using var content = new ZLibStream(file, CompressionMode.Decompress);
        var (kind, size) = LooseHeader(content);
        if (size > MostObjectBytes)
        {
            throw new InvalidDataException("An object is too large to read.");
        }

        var data = new byte[size];
        content.ReadExactly(data);
        return (kind, data);
    }

    private static GitBytes CheckPack(Pack pack, ReadBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            return pack.Check(budget, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return GitBytes.Damaged; // cut short, or on a bad part of the disk
        }
    }

    private GitBytes CheckLoose(GitId id, ReadBudget budget, CancellationToken cancellationToken)
    {
        try
        {
            using var file = SharedFile.Open(LooseFile(id));
            using var content = new ZLibStream(file, CompressionMode.Decompress);
            var (kind, size) = LooseHeader(content);
            if (!budget.Take(size))
            {
                return GitBytes.NotRead;
            }

            using var hash = StartId(IdSize, kind, size);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = content.Read(buffer)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, read);
            }

            return GitId.From(hash.GetHashAndReset()) == id ? GitBytes.Intact : GitBytes.Damaged;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return GitBytes.Damaged;
        }
    }

    private static (GitKind Kind, long Size) LooseHeader(Stream content)
    {
        var text = new StringBuilder(32);
        for (int b; (b = content.ReadByte()) != 0;)
        {
            if (b < 0 || text.Length > 40)
            {
                throw new InvalidDataException("Not an object.");
            }

            text.Append((char)b);
        }

        var parts = text.ToString().Split(' ');
        return parts.Length == 2 && Enum.TryParse<GitKind>(parts[0], ignoreCase: true, out var kind) && long.TryParse(parts[1], out var size) && size >= 0
            ? (kind, size)
            : throw new InvalidDataException("Not an object.");
    }

    /// <summary>One pack, with its index in memory.</summary>
    private sealed class Pack : IDisposable
    {
        private const int Names = 8 + (256 * 4);

        private readonly SafeFileHandle _pack;
        private readonly byte[] _index;
        private readonly int _count;
        private readonly int _idSize;
        private readonly long _length;

        private Pack(string file, SafeFileHandle pack, byte[] index, int count, int idSize)
        {
            File = file;
            _pack = pack;
            _index = index;
            _count = count;
            _idSize = idSize;
            _length = RandomAccess.GetLength(pack);
        }

        public string File { get; }

        /// <summary>Null when the pack is missing or its index is of a kind this reader does not know.</summary>
        public static Pack? Open(string indexFile, int idSize)
        {
            SafeFileHandle? pack = null;
            try
            {
                byte[] index;
                using (var stream = SharedFile.Open(indexFile))
                {
                    if (stream.Length is < Names + 40 or > MostIndexBytes)
                    {
                        return null;
                    }

                    index = new byte[stream.Length];
                    stream.ReadExactly(index);
                }

                var count = (long)BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(Names - 4));
                if (BinaryPrimitives.ReadUInt32BigEndian(index) != 0xFF744F63 || BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(4)) != 2
                    || Names + (count * (idSize + 8)) + (2 * idSize) > index.Length)
                {
                    return null;
                }

                var file = Path.ChangeExtension(indexFile, ".pack");
                pack = System.IO.File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
                var opened = new Pack(file, pack, index, (int)count, idSize);
                pack = null;
                return opened;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
            finally
            {
                pack?.Dispose();
            }
        }

        public long? Find(GitId id)
        {
            Span<byte> name = stackalloc byte[32];
            id.CopyTo(name);
            name = name[.._idSize];
            var low = name[0] == 0 ? 0 : (int)Math.Min(Fan(name[0] - 1), (uint)_count);
            var high = (int)Math.Min(Fan(name[0]), (uint)_count);
            while (low < high)
            {
                var middle = low + ((high - low) / 2);
                var order = name.SequenceCompareTo(_index.AsSpan(Names + (middle * _idSize), _idSize));
                if (order == 0)
                {
                    var small = BinaryPrimitives.ReadUInt32BigEndian(_index.AsSpan(Names + (_count * (_idSize + 4)) + (middle * 4)));
                    if ((small & 0x80000000) == 0)
                    {
                        return small;
                    }

                    var large = Names + ((long)_count * (_idSize + 8)) + ((small & 0x7FFFFFFF) * 8L);
                    return large + 8 <= _index.Length ? BinaryPrimitives.ReadInt64BigEndian(_index.AsSpan((int)large)) : null;
                }

                (low, high) = order < 0 ? (low, middle) : (middle + 1, high);
            }

            return null;
        }

        /// <summary>The type and size of the object at an offset, and where its data starts.</summary>
        public (int Type, long Size, long Next) Header(long at)
        {
            Span<byte> bytes = stackalloc byte[16];
            var read = Peek(at, bytes);
            var type = (bytes[0] >> 4) & 7;
            long size = bytes[0] & 15;
            var i = 0;
            for (var shift = 4; (bytes[i] & 0x80) != 0; shift += 7)
            {
                if (++i >= read)
                {
                    throw new InvalidDataException("Not an object.");
                }

                size |= (long)(bytes[i] & 0x7F) << shift;
            }

            return (type, size, at + i + 1);
        }

        /// <summary>How far before the delta its base is.</summary>
        public (long Back, long Next) BackOffset(long at)
        {
            Span<byte> bytes = stackalloc byte[16];
            var read = Peek(at, bytes);
            long value = bytes[0] & 0x7F;
            var i = 0;
            while ((bytes[i] & 0x80) != 0)
            {
                if (++i >= read)
                {
                    throw new InvalidDataException("Not a delta.");
                }

                value = ((value + 1) << 7) | (uint)(bytes[i] & 0x7F);
            }

            return (value, at + i + 1);
        }

        public GitId Id(long at)
        {
            Span<byte> bytes = stackalloc byte[32];
            return Peek(at, bytes[.._idSize]) == _idSize ? GitId.From(bytes[.._idSize]) : throw new InvalidDataException("Not a delta.");
        }

        public byte[] Inflate(long at, int size)
        {
            using var window = new Window(_pack, at);
            using var content = new ZLibStream(window, CompressionMode.Decompress);
            var data = new byte[size];
            content.ReadExactly(data);
            return data;
        }

        /// <summary>Hashes the pack and its index against the sums at their ends, and that they belong together.</summary>
        public GitBytes Check(ReadBudget budget, CancellationToken cancellationToken)
        {
            if (!budget.Take(_length))
            {
                return GitBytes.NotRead;
            }

            var name = _idSize == 32 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1;
            using var hash = IncrementalHash.CreateHash(name);
            var buffer = new byte[1 << 20];
            long at = 0;
            while (at < _length - _idSize)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var read = RandomAccess.Read(_pack, buffer.AsSpan(0, (int)Math.Min(buffer.Length, _length - _idSize - at)), at);
                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                at += read;
                ReadPace.Count(File, read);
            }

            Span<byte> end = stackalloc byte[32];
            end = end[..Peek(Math.Max(0, _length - _idSize), end[.._idSize])];
            var ofIndex = _index.AsSpan(_index.Length - (2 * _idSize), _idSize);
            var intact = end.SequenceEqual(hash.GetHashAndReset()) && end.SequenceEqual(ofIndex)
                && CryptographicOperations.HashData(name, _index.AsSpan(0, _index.Length - _idSize)).AsSpan().SequenceEqual(_index.AsSpan(_index.Length - _idSize));
            return intact ? GitBytes.Intact : GitBytes.Damaged;
        }

        public void Dispose() => _pack.Dispose();

        private uint Fan(int i) => BinaryPrimitives.ReadUInt32BigEndian(_index.AsSpan(8 + (i * 4)));

        private int Peek(long at, Span<byte> bytes) => RandomAccess.Read(_pack, bytes, at) is > 0 and var read ? read : throw new InvalidDataException("The pack is cut short.");
    }

    /// <summary>Reads a pack from one place on, without moving a position that others use.</summary>
    private sealed class Window(SafeFileHandle file, long at) : Stream
    {
        private long _at = at;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => _at; set => throw new NotSupportedException(); }

        public override int Read(Span<byte> buffer)
        {
            var read = RandomAccess.Read(file, buffer, _at);
            _at += read;
            return read;
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
