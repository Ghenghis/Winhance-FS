using System;
using System.IO;
using System.Linq;
using System.Threading;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Folder copy and cross-drive move that never follow junctions or symbolic links (which can loop, e.g. the
/// "Application Data" junctions in a profile, or pull in another drive's contents) and that only remove a
/// moved source after the copy has been verified.
/// </summary>
public static class SafeDirectoryCopy
{
    /// <summary>What a copy did.</summary>
    public sealed record CopyStats(int Files, long Bytes, int SkippedLinks);

    /// <summary>
    /// Copies <paramref name="sourceDir"/> to <paramref name="destDir"/> (created if missing). Never overwrites an
    /// existing file. Linked folders inside the tree are skipped and counted, not followed.
    /// </summary>
    public static CopyStats Copy(string sourceDir, string destDir, CancellationToken cancellationToken = default)
    {
        int files = 0, skipped = 0;
        long bytes = 0;
        CopyInto(new DirectoryInfo(sourceDir), destDir, ref files, ref bytes, ref skipped, cancellationToken);
        return new CopyStats(files, bytes, skipped);
    }

    /// <summary>
    /// Moves a folder to another drive: refuses trees that contain links (they cannot be carried over safely),
    /// copies, verifies file count and size, and only then deletes the source. If the copy fails the partial
    /// destination is removed and the source is left untouched.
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
        CopyStats stats;
        try
        {
            stats = Copy(sourceDir, destDir, cancellationToken);
            if (stats.Files != expectedFiles || stats.Bytes != expectedBytes)
            {
                throw new IOException(
                    $"The copy of '{source.Name}' is incomplete ({stats.Files} of {expectedFiles} files, {stats.Bytes} of {expectedBytes} bytes). The original was kept.");
            }
        }
        catch
        {
            TryDelete(destDir);
            throw;
        }

        // Directory.Delete removes links themselves and never follows them; there are none here anyway.
        Directory.Delete(sourceDir, recursive: true);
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

        foreach (var entry in dir.EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 }))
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
        foreach (var f in dir.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 }))
        {
            files++;
            bytes += f.Length;
        }

        return (files, bytes);
    }

    private static void CopyInto(DirectoryInfo source, string destDir, ref int files, ref long bytes, ref int skipped, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        var direct = new EnumerationOptions { RecurseSubdirectories = false, AttributesToSkip = 0 };

        foreach (var file in source.EnumerateFiles("*", direct))
        {
            ct.ThrowIfCancellationRequested();
            file.CopyTo(Path.Combine(destDir, file.Name), overwrite: false);
            files++;
            bytes += file.Length;
        }

        foreach (var sub in source.EnumerateDirectories("*", direct))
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
}
