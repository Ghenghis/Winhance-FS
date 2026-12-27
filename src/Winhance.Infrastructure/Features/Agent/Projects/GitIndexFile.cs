using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>A file Git tracks, as staged.</summary>
/// <param name="Stage">0, or 1 to 3 for the sides of a conflict.</param>
/// <param name="Seconds">When the file was written, in Unix time, when Git last looked at it.</param>
internal sealed record GitIndexEntry(string Path, int Mode, GitId Id, int Stage, uint Size, uint Seconds, uint Nanoseconds)
{
    public const int Link = 0xA000;
    public const int Repository = 0xE000;
    public const int Folder = 0x4000;

    /// <summary>Gets a value indicating whether Git was told not to have it in the working folder (sparse checkout).</summary>
    public bool MayBeAbsent { get; init; }

    /// <summary>Gets a value indicating whether it was only announced (<c>git add -N</c>).</summary>
    public bool OnlyAnnounced { get; init; }
}

/// <summary>Git's list of tracked files (the index, versions 2 to 4).</summary>
internal sealed class GitIndexFile
{
    private const long MostBytes = 1L << 30;

    /// <summary>The most that all paths together may take, and the longest one. Version 4 writes only what differs from the path
    /// before, so a small file can stand for any number of long ones.</summary>
    private const long MostNames = 256L << 20;
    private const int LongestName = 32 * 1024;

    public List<GitIndexEntry> Entries { get; } = new();

    /// <summary>Gets the tree of everything staged, when Git had written it down and nothing was staged since.</summary>
    public GitId? RootTree { get; private set; }

    /// <summary>Gets when the file itself was written: files changed at that moment or later must be compared.</summary>
    public DateTime WrittenUtc { get; private init; }

    /// <summary>Reads the index of a checkout. Null with a <paramref name="problem"/> when it cannot be trusted.</summary>
    public static GitIndexFile? Read(string file, int idSize, out string? problem)
    {
        try
        {
            byte[] data;
            DateTime written;
            using (var stream = SharedFile.Open(file))
            {
                if (stream.Length > MostBytes)
                {
                    problem = "Its list of tracked files is too large to read.";
                    return null;
                }

                data = new byte[stream.Length];
                stream.ReadExactly(data);
                written = File.GetLastWriteTimeUtc(stream.SafeFileHandle);
            }

            var index = new GitIndexFile { WrittenUtc = written };
            problem = index.Parse(data, idSize);
            return problem == null ? index : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            problem = "Its list of tracked files (the Git index) could not be read.";
            return null;
        }
    }

    private string? Parse(byte[] data, int idSize)
    {
        const string damaged = "Its list of tracked files (the Git index) is damaged or being written.";
        if (data.Length < 12 + idSize || !data.AsSpan(0, 4).SequenceEqual("DIRC"u8))
        {
            return damaged;
        }

        var body = data.AsSpan(0, data.Length - idSize);
        var sum = data.AsSpan(data.Length - idSize);
        var version = BinaryPrimitives.ReadInt32BigEndian(body[4..]);
        if (version is < 2 or > 4)
        {
            return $"Its list of tracked files has version {version}, which Winhance does not read.";
        }

        // Git may leave the sum out (index.skipHash): it is then all zeros.
        if (sum.IndexOfAnyExcept((byte)0) >= 0 && !CryptographicOperations.HashData(idSize == 32 ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA1, body).AsSpan().SequenceEqual(sum))
        {
            return damaged;
        }

        var count = BinaryPrimitives.ReadInt32BigEndian(body[8..]);
        var at = 12;
        var path = Array.Empty<byte>();
        long names = 0;
        for (var i = 0; i < count; i++)
        {
            var start = at;
            var fixedPart = body.Slice(at, 40 + idSize + 2);
            int flags = BinaryPrimitives.ReadUInt16BigEndian(fixedPart[(40 + idSize)..]);
            at += fixedPart.Length;
            var more = 0;
            if ((flags & 0x4000) != 0)
            {
                more = BinaryPrimitives.ReadUInt16BigEndian(body[at..]);
                at += 2;
            }

            if (version == 4)
            {
                var strip = Offset(body, ref at);
                var end = body[at..].IndexOf((byte)0);
                if (end < 0 || strip > path.Length)
                {
                    return damaged;
                }

                path = [.. path.AsSpan(0, path.Length - strip), .. body.Slice(at, end)];
                at += end + 1;
            }
            else
            {
                var length = body[at..].IndexOf((byte)0);
                if (length < 0)
                {
                    return damaged;
                }

                path = body.Slice(at, length).ToArray();
                at = start + ((at - start + length + 8) & ~7);
            }

            names += path.Length;
            if (path.Length > LongestName || names > MostNames)
            {
                return "Its list of tracked files is too large to read.";
            }

            Entries.Add(new GitIndexEntry(
                Encoding.UTF8.GetString(path),
                BinaryPrimitives.ReadInt32BigEndian(fixedPart[24..]) & 0xF000,
                GitId.From(fixedPart.Slice(40, idSize)),
                (flags >> 12) & 3,
                BinaryPrimitives.ReadUInt32BigEndian(fixedPart[36..]),
                BinaryPrimitives.ReadUInt32BigEndian(fixedPart[8..]),
                BinaryPrimitives.ReadUInt32BigEndian(fixedPart[12..]))
            {
                MayBeAbsent = (more & 0x4000) != 0,
                OnlyAnnounced = (more & 0x2000) != 0,
            });
        }

        while (at + 8 <= body.Length)
        {
            var name = body.Slice(at, 4);
            var size = BinaryPrimitives.ReadUInt32BigEndian(body[(at + 4)..]);
            if (size > body.Length - at - 8)
            {
                return damaged;
            }

            var content = body.Slice(at + 8, (int)size);
            if (name.SequenceEqual("TREE"u8))
            {
                ReadRootTree(content, idSize);
            }
            else if (name[0] is >= (byte)'a' and <= (byte)'z' && !name.SequenceEqual("sdir"u8))
            {
                return "Its list of tracked files is split over more than one file, which Winhance does not read.";
            }

            at += 8 + (int)size;
        }

        return null;
    }

    /// <summary>The first record is the whole checkout: an empty path, how many files it covers (-1 when something was
    /// staged since), its folders, and the tree.</summary>
    private void ReadRootTree(ReadOnlySpan<byte> content, int idSize)
    {
        var line = content.IndexOf((byte)'\n');
        if (line > 1 && content[0] == 0 && content[1] != '-' && content.Length >= line + 1 + idSize)
        {
            RootTree = GitId.From(content.Slice(line + 1, idSize));
        }
    }

    private static int Offset(ReadOnlySpan<byte> data, ref int at)
    {
        int b = data[at++];
        var value = b & 0x7F;
        while ((b & 0x80) != 0)
        {
            b = data[at++];
            value = ((value + 1) << 7) | (b & 0x7F);
        }

        return value;
    }
}
