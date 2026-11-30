using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Folder copy and cross-drive move that never follow junctions or symbolic links (which can loop, e.g. the
/// "Application Data" junctions in a profile, or pull in another drive's contents) and that only remove a
/// moved source after the copy has been verified.
/// </summary>
public static class SafeDirectoryCopy
{
    private const int ErrorAlreadyExists = 183;

    /// <summary>
    /// Every enumeration lists hidden and system items and fails on folders it cannot read, so a copy is never
    /// silently incomplete.
    /// </summary>
    private static readonly EnumerationOptions Direct = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
    };

    /// <summary>What a copy did.</summary>
    public sealed record CopyStats(int Files, long Bytes, int SkippedLinks);

    /// <summary>
    /// Copies <paramref name="sourceDir"/> to <paramref name="destDir"/> (created if missing). Never overwrites an
    /// existing file. Linked folders and linked files inside the tree are skipped and counted, not followed; a
    /// source that is itself a link is refused. Throws when part of the source cannot be read.
    /// </summary>
    public static CopyStats Copy(string sourceDir, string destDir, CancellationToken cancellationToken = default)
    {
        var source = new DirectoryInfo(sourceDir);
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"'{source.Name}' is a link (junction or symbolic link) to another folder; it is not copied. Open the folder it points to and copy that instead.");
        }

        int files = 0, skipped = 0;
        long bytes = 0;
        Directory.CreateDirectory(destDir);
        CopyInto(source, destDir, ref files, ref bytes, ref skipped, cancellationToken);
        return new CopyStats(files, bytes, skipped);
    }

    /// <summary>
    /// Moves a folder to another drive: refuses trees that contain links (they cannot be carried over safely) and
    /// destinations that already exist, copies, verifies file count and size, and only then removes the source,
    /// file by file, deleting only what was copied. If the copy fails, the destination this move created is
    /// removed and the source is left untouched.
    /// </summary>
    public static void MoveAcrossVolumes(string sourceDir, string destDir, CancellationToken cancellationToken = default)
    {
        var source = new DirectoryInfo(sourceDir);
        if (ContainsLinks(source))
        {
            throw new IOException(
                $"'{source.Name}' contains links or cloud placeholder files (junctions, symbolic links, OneDrive online-only files), which cannot be moved to another drive safely. Copy it instead, or move it within the same drive.");
        }

        var (expectedFiles, expectedBytes) = Measure(source);

        // Reserve the destination atomically: if anything else created it meanwhile, refuse rather than mix
        // (and later clean up) someone else's folder.
        ReserveDirectory(destDir);
        try
        {
            int files = 0, skipped = 0;
            long bytes = 0;
            CopyInto(source, destDir, ref files, ref bytes, ref skipped, cancellationToken);
            if (files != expectedFiles || bytes != expectedBytes)
            {
                throw new IOException(
                    $"The copy of '{source.Name}' is incomplete ({files} of {expectedFiles} files, {bytes} of {expectedBytes} bytes). The original was kept.");
            }
        }
        catch
        {
            TryDelete(destDir); // created by this move above
            throw;
        }

        var left = RemoveCopiedSource(source, destDir);
        if (left > 0)
        {
            throw new IOException(
                $"'{source.Name}' was copied to {destDir}, but {left} item(s) in the original folder changed during the move and were kept there: {sourceDir}");
        }
    }

    /// <summary>
    /// True when the folder or anything below it is a reparse point: a junction, a symbolic link, or a cloud
    /// placeholder (OneDrive "online-only" files). Linked folders are not descended into.
    /// </summary>
    public static bool ContainsLinks(DirectoryInfo dir)
    {
        if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return true;
        }

        foreach (var entry in dir.EnumerateFileSystemInfos("*", Direct))
        {
            if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return true;
            }

            if (entry is DirectoryInfo sub && ContainsLinks(sub))
            {
                return true;
            }
        }

        return false;
    }

    private static (int Files, long Bytes) Measure(DirectoryInfo dir)
    {
        int files = 0;
        long bytes = 0;
        foreach (var f in dir.EnumerateFiles("*", Direct))
        {
            files++;
            bytes += f.Length;
        }

        foreach (var sub in dir.EnumerateDirectories("*", Direct))
        {
            var (n, b) = Measure(sub);
            files += n;
            bytes += b;
        }

        return (files, bytes);
    }

    private static void CopyInto(DirectoryInfo source, string destDir, ref int files, ref long bytes, ref int skipped, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);

        foreach (var file in source.EnumerateFiles("*", Direct))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // A file symbolic link: copying it would copy whatever it points to.
                skipped++;
                continue;
            }

            file.CopyTo(Path.Combine(destDir, file.Name), overwrite: false);
            files++;
            bytes += file.Length;
        }

        foreach (var sub in source.EnumerateDirectories("*", Direct))
        {
            ct.ThrowIfCancellationRequested();
            if (sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                skipped++;
                continue;
            }

            CopyInto(sub, Path.Combine(destDir, sub.Name), ref files, ref bytes, ref skipped, ct);
        }
    }

    /// <summary>
    /// Deletes source files whose copy exists with the same size, then the emptied folders (never recursively, so
    /// anything added during the move stays). Returns how many items were kept.
    /// </summary>
    private static int RemoveCopiedSource(DirectoryInfo source, string destDir)
    {
        var kept = 0;
        foreach (var file in source.EnumerateFiles("*", Direct))
        {
            var copy = new FileInfo(Path.Combine(destDir, file.Name));
            if (copy.Exists && copy.Length == file.Length)
            {
                file.Attributes &= ~FileAttributes.ReadOnly;
                file.Delete();
            }
            else
            {
                kept++;
            }
        }

        foreach (var sub in source.EnumerateDirectories("*", Direct))
        {
            kept += RemoveCopiedSource(sub, Path.Combine(destDir, sub.Name));
        }

        if (kept == 0)
        {
            try
            {
                source.Delete(recursive: false);
            }
            catch (IOException)
            {
                kept++; // something new appeared in this folder
            }
        }

        return kept;
    }

    /// <summary>Creates a folder that must not exist yet (atomic, unlike <see cref="Directory.CreateDirectory(string)"/>).</summary>
    private static void ReserveDirectory(string path)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (CreateDirectoryW(path, IntPtr.Zero))
        {
            return;
        }

        var error = Marshal.GetLastWin32Error();
        throw error == ErrorAlreadyExists
            ? new IOException($"{path} already exists; the folder was not moved.")
            : new IOException($"{path} could not be created (Windows error {error}); the folder was not moved.");
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch (Exception)
        {
            // Best effort: a partial copy is left behind, the source is intact.
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
