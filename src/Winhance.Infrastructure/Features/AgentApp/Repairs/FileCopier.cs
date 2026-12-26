using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>
/// Copies one file so that it can be trusted: in chunks that are on the disk before they are noted, under a name of its
/// own, read back from the destination past Windows' memory, and only then given its real name. While it runs nobody
/// can change or replace the original.
/// </summary>
internal sealed class FileCopier(CopyJob job, CopyLog log, int chunkBytes, Action<long> copied)
{
    private const int Buffer = 1 << 20;
    private const int NoSuchRead = unchecked((int)0x80070057), NotSupported = unchecked((int)0x80070032); // ERROR_INVALID_PARAMETER, ERROR_NOT_SUPPORTED
    private const FileOptions PastTheCache = (FileOptions)0x20000000; // FILE_FLAG_NO_BUFFERING

    private static readonly FileAttributes Kept = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    [ThreadStatic]
    private static byte[]? _sectors;

    private readonly byte[] _buffer = new byte[Buffer];

    /// <summary>Gets or sets a test hook: a chunk is on the destination and noted.</summary>
    public Action<string, long>? ChunkDone { get; set; }

    /// <summary>Gets or sets a test hook: a file is written and not read back yet.</summary>
    public Action<SafeFileHandle>? Written { get; set; }

    /// <exception cref="IOException">This file cannot be copied; others may.</exception>
    /// <exception cref="CopyStoppedException">Nothing more can be copied now.</exception>
    public void Copy(int index, CancellationToken cancellationToken)
    {
        var file = job.Manifest.Files[index];
        var (source, target, part) = (job.Source(file.Path), job.Target(file.Path), job.Part(index));

        // Nobody may write to the original, move it or replace it from here on, nor any folder it is in.
        using var input = File.OpenHandle(source, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.SequentialScan);
        if (!IsAsPlanned(input, file))
        {
            throw new IOException("it changed since the plan was made");
        }

        if (!job.IsRealSource(file) || !job.IsRealFolder(file))
        {
            throw new IOException("its folder is a link to another place now");
        }

        if (File.Exists(target))
        {
            var there = HashOf(target, cancellationToken).Hash;
            if (there != Whole(input, file, cancellationToken))
            {
                throw new IOException("another file with that name is there; it was not overwritten");
            }

            log.Add(new CopyMark("there") { File = index, Hash = there }, onDisk: false);
            return;
        }

        string hash;
        var lost = new List<string>();
        using (var output = Resume(index, part, file, out var chunks))
        {
            hash = Write(input, output, file, chunks, cancellationToken);
            if (file.Sha256 != null && !hash.Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("the original is damaged: its content is not what its name says");
            }

            KeepExtras(source, part, output, lost, cancellationToken);
            Written?.Invoke(output);
            var (read, cached) = HashOf(part, cancellationToken);
            if (read != hash)
            {
                throw new IOException("what was read back from the destination is not what was written there; check that drive");
            }

            if (cached)
            {
                lost.Add("the check against the disk itself (this drive only answered through Windows' memory)");
            }
        }

        File.Move(part, target, overwrite: false);
        log.Add(new CopyMark("done") { File = index, Hash = hash, Id = job.IdOf(target), Modified = File.GetLastWriteTimeUtc(target).Ticks, Lost = lost.Count == 0 ? null : lost }, onDisk: file.Size > chunkBytes);
    }

    /// <summary>Whether an open original has the size and time it had when the plan was made.</summary>
    public static bool IsAsPlanned(SafeFileHandle original, CopyFile file) => RandomAccess.GetLength(original) == file.Size && File.GetLastWriteTimeUtc(original).Ticks == file.Modified;

    /// <summary>The SHA-256 of a file read from the disk itself, or through Windows' memory where the file system knows no
    /// other way (some network and virtual drives).</summary>
    public static (string Hash, bool Cached) HashOf(string path, CancellationToken cancellationToken)
    {
        // Such reads need memory and offsets at whole sectors; 4096 fits every disk.
        var memory = _sectors ??= GC.AllocateUninitializedArray<byte>(Buffer + 4096, pinned: true);
        var start = (int)((4096 - (Marshal.UnsafeAddrOfPinnedArrayElement(memory, 0) % 4096)) % 4096);
        try
        {
            return (HashOf(path, memory.AsMemory(start, Buffer), PastTheCache, cancellationToken), false);
        }
        catch (IOException ex) when (ex.HResult is NoSuchRead or NotSupported) // never for a disk that fails to read
        {
            return (HashOf(path, memory.AsMemory(start, Buffer), FileOptions.SequentialScan, cancellationToken), true);
        }
    }

    /// <summary>Copies the times, attributes and extra streams a folder has, and tells which it could not.</summary>
    public static IReadOnlyList<string> KeepFolder(string source, string target, CancellationToken cancellationToken)
    {
        var lost = new List<string>();
        CopyStreams(source, target, lost, cancellationToken);
        var info = new DirectoryInfo(source);
        try
        {
            Directory.SetCreationTimeUtc(target, info.CreationTimeUtc);
            Directory.SetLastWriteTimeUtc(target, info.LastWriteTimeUtc);
            File.SetAttributes(target, (info.Attributes & Kept) | FileAttributes.Directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            lost.Add("times or attributes");
        }

        return lost;
    }

    private static string HashOf(string path, Memory<byte> memory, FileOptions options, CancellationToken cancellationToken)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long at = 0;
        int n;
        while ((n = RandomAccess.Read(handle, memory.Span, at)) > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            hash.AppendData(memory.Span[..n]);
            at += n;
            if (n < memory.Length)
            {
                break; // the end; the next read would not start at a whole sector
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private string Whole(SafeFileHandle input, CopyFile file, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Range(input, 0, file.Size, hash, null, cancellationToken);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>The unfinished copy to go on with, or a new one with its space taken at once.</summary>
    private SafeFileHandle Resume(int index, string part, CopyFile file, out IReadOnlyList<string> chunks)
    {
        chunks = Array.Empty<string>();
        if (File.Exists(part))
        {
            File.SetAttributes(part, FileAttributes.Normal); // it may have been read-only like its original already
            if (log.Part?.File == index && log.Chunks.Count > 0 && new FileInfo(part) is { LinkTarget: null } info && info.Length == file.Size && job.IdOf(part) == log.Part.Id)
            {
                chunks = log.Chunks.ToList();
                return File.OpenHandle(part, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            }

            File.Delete(part); // its name is this plan's own: an unfinished copy nothing is known of
        }

        var output = File.OpenHandle(part, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            // Asked again now that it is open: from here on its folder cannot be replaced by a link to another place.
            if (!job.IsRealFolder(file))
            {
                throw new IOException("its folder is a link to another place now");
            }

            RandomAccess.SetLength(output, file.Size);
            if (file.Size > chunkBytes)
            {
                log.Add(new CopyMark("part") { File = index, Id = job.IdOf(part) });
            }

            return output;
        }
        catch
        {
            output.Dispose();
            throw;
        }
    }

    private string Write(SafeFileHandle input, SafeFileHandle output, CopyFile file, IReadOnlyList<string> chunks, CancellationToken cancellationToken)
    {
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long at = 0;
        foreach (var expected in chunks)
        {
            // Both ends are read again: a chunk counts only if it still is what the original has there.
            using var here = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var there = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Range(output, at, at + chunkBytes, there, null, cancellationToken);
            if (Convert.ToHexString(there.GetHashAndReset()) != expected)
            {
                break;
            }

            Range(input, at, at + chunkBytes, here, whole, cancellationToken);
            if (Convert.ToHexString(here.GetHashAndReset()) != expected)
            {
                throw new IOException("it changed since the first part of it was copied");
            }

            at += chunkBytes;
            copied(chunkBytes);
        }

        if (chunks.Count > 0)
        {
            log.Add(new CopyMark("recheck") { Text = (at / chunkBytes).ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }

        while (at < file.Size)
        {
            using var chunk = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var end = Math.Min(at + chunkBytes, file.Size);
            while (at < end)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var n = RandomAccess.Read(input, _buffer.AsSpan(0, (int)Math.Min(Buffer, end - at)), at);
                if (n == 0)
                {
                    throw new IOException("it ended before its end");
                }

                RandomAccess.Write(output, _buffer.AsSpan(0, n), at);
                chunk.AppendData(_buffer, 0, n);
                whole.AppendData(_buffer, 0, n);
                at += n;
                copied(n);
            }

            if (at < file.Size)
            {
                RandomAccess.FlushToDisk(output);
                log.Add(new CopyMark("chunk") { Hash = Convert.ToHexString(chunk.GetHashAndReset()) });
                ChunkDone?.Invoke(file.Path, at);
                job.RequireDrives();
                if (job.LinkProblem(all: false) is { } moved)
                {
                    log.Add(new CopyMark("invalid") { Text = moved });
                    throw new CopyStoppedException(moved);
                }
            }
        }

        return Convert.ToHexString(whole.GetHashAndReset());
    }

    private void Range(SafeFileHandle file, long from, long to, IncrementalHash hash, IncrementalHash? also, CancellationToken cancellationToken)
    {
        for (var at = from; at < to;)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var n = RandomAccess.Read(file, _buffer.AsSpan(0, (int)Math.Min(Buffer, to - at)), at);
            if (n == 0)
            {
                return;
            }

            hash.AppendData(_buffer, 0, n);
            also?.AppendData(_buffer, 0, n);
            at += n;
        }
    }

    private static void KeepExtras(string source, string part, SafeFileHandle output, List<string> lost, CancellationToken cancellationToken)
    {
        CopyStreams(source, part, lost, cancellationToken);
        var info = new FileInfo(source);
        try
        {
            var kept = info.Attributes & Kept;
            File.SetAttributes(output, kept == 0 ? FileAttributes.Normal : kept);
            File.SetCreationTimeUtc(output, info.CreationTimeUtc);
            File.SetLastWriteTimeUtc(output, info.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            lost.Add("times or attributes");
        }

        // FAT drives round times to two seconds and drop some attributes without saying so.
        if ((File.GetLastWriteTimeUtc(output) - info.LastWriteTimeUtc).Duration() > TimeSpan.FromSeconds(2) || (File.GetCreationTimeUtc(output) - info.CreationTimeUtc).Duration() > TimeSpan.FromSeconds(2))
        {
            lost.Add("times");
        }

        if (((File.GetAttributes(output) ^ info.Attributes) & Kept) != 0)
        {
            lost.Add("attributes");
        }

        if (info.Attributes.HasFlag(FileAttributes.Encrypted))
        {
            lost.Add("its encryption: the copy can be read by anyone who can open the folder");
        }

        if ((info.Attributes & (FileAttributes.Compressed | FileAttributes.SparseFile)) != 0)
        {
            lost.Add("its compression: the copy takes its full size");
        }
    }

    private static void CopyStreams(string source, string target, List<string> lost, CancellationToken cancellationToken)
    {
        var names = SafeDirectoryCopy.NamedStreams(source);
        if (names.Count == 0)
        {
            return;
        }

        if (!SafeDirectoryCopy.DriveHasNamedStreams(target))
        {
            lost.Add("extra data streams (" + string.Join(", ", names.Select(n => n.Split(':')[1])) + ")");
            return;
        }

        foreach (var old in SafeDirectoryCopy.NamedStreams(target))
        {
            File.Delete(target + old); // from before an interruption
        }

        var wanted = SafeDirectoryCopy.HashStreams(source, target, cancellationToken);
        if (!wanted.AsSpan().SequenceEqual(SafeDirectoryCopy.HashStreams(target, null, cancellationToken)))
        {
            throw new IOException("its extra data streams could not be checked on the destination");
        }
    }
}
