using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>What a file holds, as hashes: its own, and the names Git would give it.</summary>
/// <param name="Id">The Git object with exactly these bytes.</param>
/// <param name="UnixId">The Git object with Windows line ends turned into plain ones; the same as <paramref name="Id"/> without any.</param>
/// <param name="PointerId">The Git object of the Git LFS pointer that stands for these bytes.</param>
internal sealed record FileContent(string Sha256, long Length, GitId Id, GitId UnixId, GitId PointerId)
{
    /// <summary>Reads a whole file.</summary>
    /// <exception cref="IOException">It cannot be read, or changed while it was read.</exception>
    public static FileContent Read(string path, int idSize, CancellationToken cancellationToken)
    {
        long length, windowsEnds = 0;
        var binary = false;
        GitId id;
        string sha;
        using (var stream = SharedFile.Open(path))
        {
            length = stream.Length;
            using var git = GitObjects.StartId(idSize, GitKind.Blob, length);
            using var plain = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte last = 0;
            Each(stream, length, cancellationToken, bytes =>
            {
                git.AppendData(bytes);
                plain.AppendData(bytes);
                binary |= bytes.Contains((byte)0);
                for (var i = 0; !binary && i < bytes.Length; i++)
                {
                    windowsEnds += bytes[i] == '\n' && last == '\r' ? 1 : 0;
                    last = bytes[i];
                }
            });
            id = GitId.From(git.GetHashAndReset());
            sha = Convert.ToHexString(plain.GetHashAndReset()).ToLowerInvariant();
        }

        return new FileContent(sha, length, id, binary || windowsEnds == 0 ? id : ReadUnix(path, idSize, length, windowsEnds, cancellationToken), PointerOf(sha, length, idSize));
    }

    /// <summary>The Git object of the pointer file for a Git LFS object.</summary>
    private static GitId PointerOf(string sha, long length, int idSize)
    {
        var pointer = Encoding.ASCII.GetBytes($"version https://git-lfs.github.com/spec/v1\noid sha256:{sha}\nsize {length}\n");
        using var hash = GitObjects.StartId(idSize, GitKind.Blob, pointer.Length);
        hash.AppendData(pointer);
        return GitId.From(hash.GetHashAndReset());
    }

    private static GitId ReadUnix(string path, int idSize, long length, long windowsEnds, CancellationToken cancellationToken)
    {
        using var stream = SharedFile.Open(path);
        using var hash = GitObjects.StartId(idSize, GitKind.Blob, length - windowsEnds);
        var held = false; // a \r at the end of a block, until the next byte is known
        Each(stream, length, cancellationToken, bytes =>
        {
            var from = 0;
            if (held && bytes[0] != '\n')
            {
                hash.AppendData("\r"u8);
            }

            held = false;
            for (var i = 0; i < bytes.Length; i++)
            {
                if (bytes[i] == '\r' && (i + 1 == bytes.Length || bytes[i + 1] == '\n'))
                {
                    hash.AppendData(bytes[from..i]);
                    from = i + 1;
                    held = i + 1 == bytes.Length;
                }
            }

            hash.AppendData(bytes[from..]);
        });
        if (held)
        {
            hash.AppendData("\r"u8);
        }

        return GitId.From(hash.GetHashAndReset());
    }

    private delegate void Block(ReadOnlySpan<byte> bytes);

    private static void Each(Stream stream, long length, CancellationToken cancellationToken, Block block)
    {
        var buffer = new byte[256 * 1024];
        long total = 0;
        for (int read; (read = stream.Read(buffer)) > 0; total += read)
        {
            cancellationToken.ThrowIfCancellationRequested();
            block(buffer.AsSpan(0, read));
        }

        if (total != length)
        {
            throw new IOException("The file changed while it was read.");
        }
    }
}
