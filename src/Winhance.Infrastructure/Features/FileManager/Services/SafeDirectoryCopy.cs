using System;
using System.Collections.Generic;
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

    /// <summary>Test hook: runs right after the destination is reserved (to simulate a concurrent writer).</summary>
    internal static Action<string>? AfterReserveForTests { get; set; }

    /// <summary>Test hook: runs after the copy is verified, before the source is removed.</summary>
    internal static Action<string>? BeforeRemoveSourceForTests { get; set; }

    /// <summary>
    /// Moves a folder to another drive: refuses trees that contain links (they cannot be carried over safely) and
    /// destinations that already exist, copies, verifies file count and size, and only then removes the source,
    /// file by file, deleting only files that are still exactly the ones copied. If the copy fails, only the
    /// files and folders this move created are removed and the source is left untouched.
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
        var created = new List<string> { destDir }; // what this move created, in creation order
        var copied = new Dictionary<string, FileIdentity>(StringComparer.OrdinalIgnoreCase);
        try
        {
            AfterReserveForTests?.Invoke(destDir);
            int files = 0, skipped = 0;
            long bytes = 0;
            CopyInto(source, destDir, ref files, ref bytes, ref skipped, cancellationToken, created, copied);
            if (files != expectedFiles || bytes != expectedBytes)
            {
                throw new IOException(
                    $"The copy of '{source.Name}' is incomplete ({files} of {expectedFiles} files, {bytes} of {expectedBytes} bytes). The original was kept.");
            }
        }
        catch
        {
            RemoveCreated(created); // never anything another operation put there
            throw;
        }

        BeforeRemoveSourceForTests?.Invoke(sourceDir);
        var left = RemoveCopiedSource(source, copied);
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

    private static void CopyInto(
        DirectoryInfo source,
        string destDir,
        ref int files,
        ref long bytes,
        ref int skipped,
        CancellationToken ct,
        List<string>? created = null,
        Dictionary<string, FileIdentity>? copied = null)
    {
        if (!Directory.Exists(destDir))
        {
            Directory.CreateDirectory(destDir);
            created?.Add(destDir);
        }

        foreach (var file in source.EnumerateFiles("*", Direct))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                // A file symbolic link: copying it would copy whatever it points to.
                skipped++;
                continue;
            }

            var target = Path.Combine(destDir, file.Name);
            if (copied == null)
            {
                file.CopyTo(target, overwrite: false);
            }
            else
            {
                // Remember exactly which file was copied (file ID, size, write time), so only that file is ever
                // deleted from the source later; a file that changes while being copied fails the move.
                var before = Identify(file.FullName);
                file.CopyTo(target, overwrite: false);
                created?.Add(target);
                if (Identify(file.FullName) != before)
                {
                    throw new IOException($"'{file.Name}' changed while it was being copied. The original was kept.");
                }

                copied[file.FullName] = before;
            }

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

            CopyInto(sub, Path.Combine(destDir, sub.Name), ref files, ref bytes, ref skipped, ct, created, copied);
        }
    }

    /// <summary>
    /// Deletes source files that are still exactly the files copied, then the emptied folders (never recursively,
    /// so anything added during the move stays). Each file is checked and deleted through one handle that denies
    /// writers: it cannot be modified, and it cannot be replaced, because a new file cannot take the name of a file
    /// that is open and pending deletion. Returns how many items were kept.
    /// </summary>
    private static int RemoveCopiedSource(DirectoryInfo source, IReadOnlyDictionary<string, FileIdentity> copied)
    {
        var kept = 0;
        foreach (var file in source.EnumerateFiles("*", Direct))
        {
            if (!copied.TryGetValue(file.FullName, out var expected))
            {
                kept++; // added during the move
                continue;
            }

            try
            {
                using var handle = File.OpenHandle(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (IdentityOf(handle) != expected)
                {
                    kept++; // replaced or modified after it was copied
                    continue;
                }

                if (file.Attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(file.FullName, file.Attributes & ~FileAttributes.ReadOnly);
                }

                File.Delete(file.FullName); // removed when the handle above closes
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                kept++; // in use by another program (e.g. open for writing): keep it
            }
        }

        foreach (var sub in source.EnumerateDirectories("*", Direct))
        {
            kept += RemoveCopiedSource(sub, copied);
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

    /// <summary>Removes what a failed move created (files first, then folders, newest first, never recursively).</summary>
    private static void RemoveCreated(List<string> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            var path = created[i];
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
                else if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: false); // fails, and is kept, if someone else added to it
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best effort: a partial copy may be left behind; the source is intact.
            }
        }
    }

    /// <summary>Which file a path is, and its state: volume, file ID, size and last write time.</summary>
    internal readonly record struct FileIdentity(uint Volume, ulong FileId, long Size, long LastWrite);

    private static FileIdentity Identify(string path)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return IdentityOf(handle);
    }

    private static FileIdentity IdentityOf(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw new IOException($"File information could not be read (Windows error {Marshal.GetLastWin32Error()}).");
        }

        return new FileIdentity(
            info.VolumeSerialNumber,
            ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            info.LastWriteTime);
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle file, out ByHandleFileInformation info);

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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateDirectoryW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateDirectoryW(string path, IntPtr securityAttributes);
}
