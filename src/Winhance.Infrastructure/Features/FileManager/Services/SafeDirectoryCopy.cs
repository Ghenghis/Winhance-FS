using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Folder copy and cross-drive move that never follow junctions or symbolic links (which can loop, e.g. the
/// "Application Data" junctions in a profile, or pull in another drive's contents) and that only remove a
/// moved source after the copy has been verified.
/// </summary>
/// <remarks>
/// A move never deletes by path. Every delete (source files after the copy, and this move's own files and folders
/// after a failure) goes through a handle that was opened with delete access while denying other programs write and
/// delete access, and only after that handle shows the same file (volume, file ID and, for files, size and last
/// write time) that the move recorded. Nothing can be modified, renamed or replaced between that check and the
/// delete.
/// </remarks>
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

    /// <summary>Which file a path is, and its state: volume, file ID, size and last write time.</summary>
    internal readonly record struct FileIdentity(uint Volume, ulong FileId, long Size, long LastWrite)
    {
        /// <summary>Same object; for folders only the volume and ID count (their size and time change with contents).</summary>
        public bool Matches(FileIdentity other, bool isDirectory) =>
            Volume == other.Volume && FileId == other.FileId && (isDirectory || (Size == other.Size && LastWrite == other.LastWrite));
    }

    /// <summary>Something this move created, so a failed move can remove exactly that and nothing else.</summary>
    /// <remarks>
    /// Identities come from the handle that created the item, so there is no moment in which another program could
    /// swap something in and have it recorded as this move's. Folders keep that handle (denying delete and rename to
    /// everyone else) until the move ends; a failed move deletes them through it.
    /// </remarks>
    private sealed record Created(string Path, FileIdentity Identity, bool IsDirectory, SafeFileHandle? Handle);

    /// <summary>
    /// A source file and its copy: the source's identity and SHA-256 when it was read, and the copy's identity from
    /// its creation handle.
    /// </summary>
    /// <remarks><c>Streams</c> is the SHA-256 of the file's named data streams (names and contents), null when it has none.
    /// <c>Fingerprint</c> is the copy's fingerprint right after it was written (see <see cref="Fingerprint"/>).</remarks>
    private sealed record CopiedFile(FileIdentity Source, byte[] Sha256, byte[]? Streams, string Target, FileIdentity TargetIdentity, string? Fingerprint);

    /// <summary>Test hook: runs right after the destination is reserved (to simulate a concurrent writer).</summary>
    internal static Action<string>? AfterReserveForTests { get; set; }

    /// <summary>Test hook: runs after each file of a move is copied and closed, with the new file's path.</summary>
    internal static Action<string>? AfterFileCopiedForTests { get; set; }

    /// <summary>Test hook: runs while a new copy is still open (created, written, identity not yet recorded).</summary>
    internal static Action<string>? WhileCopyOpenForTests { get; set; }

    /// <summary>Test hook: runs right after a subfolder of a move is created, while its creation handle is held.</summary>
    internal static Action<string>? AfterFolderCreatedForTests { get; set; }

    /// <summary>Test hook: runs after the copy is verified, before the source is removed.</summary>
    internal static Action<string>? BeforeRemoveSourceForTests { get; set; }

    /// <summary>Test hook: runs after a source subfolder is opened, checked and held, before its contents are removed.</summary>
    internal static Action<string>? BeforeDescendForTests { get; set; }

    /// <summary>Test hook: runs while a checked file is held for deletion (between the identity check and the delete).</summary>
    internal static Action<string>? AfterIdentityCheckForTests { get; set; }

    /// <summary>
    /// Copies <paramref name="sourceDir"/> to <paramref name="destDir"/> (created if missing). Never overwrites an
    /// existing file. Linked folders and linked files inside the tree are skipped and counted, not followed; a
    /// source that is itself a link is refused. Throws when part of the source cannot be read.
    /// </summary>
    /// <param name="sourceDir">The folder to copy.</param>
    /// <param name="destDir">The new folder.</param>
    /// <param name="cancellationToken">Stops the copy, also inside a large file (its partial copy is removed).</param>
    /// <param name="bytesCopied">
    /// Called as data is copied, with the bytes since the last call (progress; it may block to pause the copy, or
    /// throw <see cref="OperationCanceledException"/> to cancel it).
    /// </param>
    /// <param name="created">
    /// Called for every file and folder this copy created, right after creating it (path, is a folder, and for files
    /// the fingerprint of the file this copy wrote). Folders that already existed (or that another program created
    /// meanwhile) are not reported. Folders come with their identity; a file whose fingerprint is null could not be
    /// verified as this copy's (it may have been replaced) and must not be removed.
    /// </param>
    public static CopyStats Copy(
        string sourceDir,
        string destDir,
        CancellationToken cancellationToken = default,
        Action<long>? bytesCopied = null,
        Action<string, bool, string?>? created = null)
    {
        var source = new DirectoryInfo(sourceDir);
        if (source.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            throw new IOException($"'{source.Name}' is a link (junction or symbolic link) to another folder; it is not copied. Open the folder it points to and copy that instead.");
        }

        int files = 0, skipped = 0;
        long bytes = 0;
        var parent = Path.GetDirectoryName(Path.GetFullPath(destDir));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        CopyTree(source, destDir, ref files, ref bytes, ref skipped, cancellationToken, bytesCopied, created);
        return new CopyStats(files, bytes, skipped);
    }

    /// <summary>Test hook: the copy's own handle yields no identity (as when reading it fails).</summary>
    internal static bool NoCopyIdentityForTests { get; set; }

    /// <summary>Test hook: behave as on a drive that keeps no change time (FAT, exFAT).</summary>
    internal static bool NoChangeTimeForTests { get; set; }

    /// <summary>Test hook: runs right after a folder copy wrote a file, before its identity is checked.</summary>
    internal static Action<string>? AfterCopyFileForTests { get; set; }

    /// <summary>
    /// Test hook for listing named streams: given the file and how many streams were listed so far (0 before the
    /// first call), returns a Windows error that the next native call reports instead of its own result
    /// (38, ERROR_HANDLE_EOF, means "no more").
    /// </summary>
    internal static Func<string, int, int?>? StreamListResultForTests { get; set; }

    /// <summary>
    /// Evidence of a file's content as it is now: volume, file ID, size, last write and change time, and, on drives
    /// without a change time (FAT, exFAT), a SHA-256 of the content. Any write to the file changes the change time
    /// (programs cannot keep it the way they can keep the last write time), so an equal fingerprint means the file
    /// was not edited. Null when the file cannot be read.
    /// </summary>
    internal static string? Fingerprint(string path)
    {
        using var handle = CreateFileW(path, FileReadAttributes | FileReadData, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        return handle.IsInvalid ? null : Fingerprint(handle);
    }

    /// <summary>
    /// The fingerprint of <paramref name="path"/>, but only while it is the file described by
    /// <paramref name="expected"/> (read from the handle that created it). The identity check and the fingerprint use
    /// one handle that nobody else can use to write, so a file swapped in under the name is never fingerprinted as
    /// this one. Null when it is a different file or cannot be read.
    /// </summary>
    /// <remarks>
    /// The content is compared with the hash of what this move wrote, so an in-place edit that keeps the size and
    /// puts the last write time back is not mistaken for the copy either.
    /// </remarks>
    private static string? FingerprintIfSame(string path, FileIdentity expected, byte[] writtenSha256)
    {
        using var handle = CreateFileW(path, FileReadAttributes | FileReadData, FileShareRead, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        return !handle.IsInvalid && TryIdentity(handle, out var now) && now.Matches(expected, isDirectory: false) &&
               HashThrough(handle).AsSpan().SequenceEqual(writtenSha256)
            ? Fingerprint(handle)
            : null;
    }

    /// <summary>The fingerprint of the file behind <paramref name="handle"/> (opened with read-data access).</summary>
    internal static string? Fingerprint(SafeFileHandle handle)
    {
        if (!TryIdentity(handle, out var id) ||
            !GetFileInformationByHandleEx(handle, FileBasicInfoClass, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()))
        {
            return null;
        }

        var changeTime = NoChangeTimeForTests ? 0 : basic.ChangeTime;
        var text = $"{id.Volume:x}-{id.FileId:x}-{id.Size}-{id.LastWrite}-{changeTime}";
        if (changeTime == 0)
        {
            try
            {
                text += "-" + Convert.ToHexString(HashThrough(handle));
            }
            catch (IOException)
            {
                return null; // no content evidence: callers keep the file
            }
        }

        return text;
    }

    /// <summary>
    /// Opens a file or folder for sending it to the Recycle Bin through this handle: delete access, no link
    /// following, and nobody else may write to the file or delete or rename it meanwhile.
    /// </summary>
    internal static SafeFileHandle OpenForRecycle(string path, bool isDirectory) => CreateFileW(
        path,
        Delete | FileReadAttributes | (isDirectory ? FileListDirectory : FileReadData),
        isDirectory ? FileShareRead | FileShareWrite : FileShareRead,
        IntPtr.Zero,
        OpenExisting,
        FileFlagBackupSemantics | FileFlagOpenReparsePoint,
        IntPtr.Zero);

    /// <summary>Renames the item behind <paramref name="handle"/> (same drive); returns 0 or the Windows error.</summary>
    internal static int RenameThroughHandle(SafeFileHandle handle, string newPath)
    {
        var error = Rename(handle, newPath);
        return error is 0 or not (123 or 161 or 3) ? error : Rename(handle, @"\??\" + newPath);
    }

    private static int Rename(SafeFileHandle handle, string newPath)
    {
        var nameOffset = (int)Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileNameLength)) + sizeof(uint);
        var size = Math.Max(nameOffset + ((newPath.Length + 1) * 2), Marshal.SizeOf<FileRenameInfo>());
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.Copy(new byte[size], 0, buffer, size);
            Marshal.StructureToPtr(new FileRenameInfo { FileNameLength = (uint)(newPath.Length * 2) }, buffer, false);
            Marshal.Copy(newPath.ToCharArray(), 0, buffer + nameOffset, newPath.Length);
            return SetFileInformationByHandle(handle, FileRenameInfoClass, buffer, (uint)size) ? 0 : Marshal.GetLastWin32Error();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>Volume and file ID (and size and time) of a file or folder, without following links.</summary>
    internal static bool TryIdentify(string path, out FileIdentity identity) => TryIdentify(path, out identity, out _);

    /// <summary>The identity and whether it is a folder, both from one read of one handle.</summary>
    internal static bool TryIdentify(string path, out FileIdentity identity, out bool isDirectory)
    {
        identity = default;
        isDirectory = false;
        using var handle = CreateFileW(path, FileReadAttributes, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
        {
            return false;
        }

        isDirectory = (info.FileAttributes & (uint)FileAttributes.Directory) != 0;
        identity = new FileIdentity(
            info.VolumeSerialNumber,
            ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            info.LastWriteTime);
        return true;
    }

    /// <summary>Test hook: replaces resolving real paths (null: resolution failed).</summary>
    internal static Func<string, string?>? RealPathForTests { get; set; }

    /// <summary>
    /// The path Windows really opens for <paramref name="path"/>, with every junction and symbolic link on the way
    /// resolved. False when it cannot be resolved (for example, access to a part of the path is denied).
    /// </summary>
    internal static bool TryRealPath(string path, out string real)
    {
        var full = Path.GetFullPath(path);
        real = full;
        if (RealPathForTests != null)
        {
            var resolved = RealPathForTests(full);
            real = resolved ?? full;
            return resolved != null;
        }

        using var handle = CreateFileW(full, 0, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            return false;
        }

        var buffer = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length == 0 || length >= buffer.Length)
        {
            return false;
        }

        var final = new string(buffer, 0, (int)length);
        real = final.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ? @"\\" + final[8..]
            : final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..]
            : final;
        return true;
    }

    private static void CopyTree(
        DirectoryInfo source,
        string destDir,
        ref int files,
        ref long bytes,
        ref int skipped,
        CancellationToken ct,
        Action<long>? bytesCopied,
        Action<string, bool, string?>? created)
    {
        // Atomic: a folder only counts as this copy's if this copy created it.
        var folder = CreateOwnedDirectory(destDir, out var error);
        if (folder != null)
        {
            if (folder.Handle != null && IsCaseSensitive(source.FullName))
            {
                // Plan B12: names that differ only in case stay apart in the copy (set while the folder is empty).
                MakeCaseSensitive(folder.Handle);
            }

            folder.Handle?.Dispose();
            created?.Invoke(destDir, true, FolderId(folder.Identity));
        }
        else if (error != ErrorAlreadyExists)
        {
            throw new IOException($"{destDir} could not be created (Windows error {error}).");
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
            // Never overwrites. A copy that cannot be verified (null) is still reported: Undo keeps it and says so.
            var fingerprint = CopyFileWithProgress(file.FullName, target, ct, bytesCopied);
            created?.Invoke(target, false, fingerprint);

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

            CopyTree(sub, Path.Combine(destDir, sub.Name), ref files, ref bytes, ref skipped, ct, bytesCopied, created);
        }
    }

    /// <summary>
    /// Copies one file with <c>CopyFileEx</c> (all data streams, attributes and times) to a path that must not
    /// exist. Progress is reported while copying; cancelling (or the callback throwing) stops inside the file and
    /// Windows removes the partial copy. Returns the fingerprint of the new file, but only while it is still the file
    /// this copy created (its volume and file ID are read from the copy's own handle during the copy); null when it
    /// was replaced meanwhile or cannot be read.
    /// </summary>
    internal static string? CopyFileWithProgress(string source, string target, CancellationToken ct, Action<long>? bytesCopied, bool move = false)
    {
        long reported = 0;
        Exception? failure = null;
        (uint Volume, ulong FileId)? written = null;
        CopyProgressRoutine routine = (_, transferred, _, _, _, _, _, destinationFile, _) =>
        {
            try
            {
                if (written == null && !NoCopyIdentityForTests && destinationFile != IntPtr.Zero && destinationFile != InvalidHandle &&
                    GetFileInformationByHandle(destinationFile, out var info))
                {
                    written = (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow);
                }

                var delta = transferred - reported;
                reported = transferred;
                if (delta > 0)
                {
                    bytesCopied?.Invoke(delta);
                }

                ct.ThrowIfCancellationRequested();
                return ProgressContinue;
            }
            catch (Exception ex)
            {
                failure = ex; // never let an exception cross the native callback
                return ProgressCancel;
            }
        };

        var cancel = 0;
        var ok = move
            ? MoveFileWithProgressW(source, target, routine, IntPtr.Zero, MoveFileCopyAllowed | MoveFileWriteThrough)
            : CopyFileExW(source, target, routine, IntPtr.Zero, ref cancel, CopyFileFailIfExists);
        var error = Marshal.GetLastWin32Error();
        GC.KeepAlive(routine);
        if (ok)
        {
            AfterCopyFileForTests?.Invoke(target);
            using var handle = CreateFileW(target, FileReadAttributes | FileReadData, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics | FileFlagOpenReparsePoint, IntPtr.Zero);
            return !handle.IsInvalid && TryIdentity(handle, out var now) &&
                   written is { } mine && now.Volume == mine.Volume && now.FileId == mine.FileId // unknown: not provably this copy's
                ? Fingerprint(handle)
                : null;
        }

        if (failure != null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        if (error == ErrorRequestAborted || ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }

        throw error is ErrorAlreadyExists or ErrorFileExists
            ? new IOException($"'{target}' already exists.")
            : new IOException($"'{Path.GetFileName(source)}' could not be copied: {new System.ComponentModel.Win32Exception(error).Message}");
    }

    /// <summary>
    /// Moves a folder to another drive: refuses trees that contain links (they cannot be carried over safely) and
    /// destinations that already exist, copies, verifies file count and size, and only then removes the source,
    /// file by file, deleting only files that are still exactly the ones copied. If the copy fails, only the
    /// files and folders this move created (and that are still unchanged) are removed; the source is untouched.
    /// </summary>
    /// <param name="sourceDir">The folder to move.</param>
    /// <param name="destDir">Its new place on the other drive (must not exist).</param>
    /// <param name="cancellationToken">Stops the copy, also inside a large file; what was copied is removed again.</param>
    /// <param name="bytesCopied">
    /// Called as data is copied, with the bytes since the last call (progress; it may block to pause the move, or
    /// throw <see cref="OperationCanceledException"/> to cancel it).
    /// </param>
    /// <remarks>
    /// Named data streams (for example the "downloaded from the internet" mark) are copied and verified too; a move
    /// to a drive that cannot store them (FAT, exFAT) is refused before anything is removed. When some originals
    /// changed during the move and were kept, a <see cref="PartialMoveException"/> says what was moved.
    /// </remarks>
    public static void MoveAcrossVolumes(string sourceDir, string destDir, CancellationToken cancellationToken = default, Action<long>? bytesCopied = null)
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
        var parent = Path.GetDirectoryName(Path.GetFullPath(destDir));
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var root = CreateOwnedDirectory(destDir, out var error);
        if (root == null)
        {
            throw error == ErrorAlreadyExists
                ? new IOException($"{destDir} already exists; the folder was not moved.")
                : new IOException($"{destDir} could not be created (Windows error {error}); the folder was not moved.");
        }

        var created = new List<Created> { root };
        var copied = new Dictionary<string, CopiedFile>(StringComparer.OrdinalIgnoreCase);
        var copiedFolders = new Dictionary<string, FileIdentity>(StringComparer.OrdinalIgnoreCase);
        try
        {
            AfterReserveForTests?.Invoke(destDir);
            int files = 0, skipped = 0;
            long bytes = 0;
            CopyInto(source, destDir, ref files, ref bytes, ref skipped, cancellationToken, bytesCopied, created, copied, copiedFolders);
            if (files != expectedFiles || bytes != expectedBytes)
            {
                throw new IOException(
                    $"The copy of '{source.Name}' is incomplete ({files} of {expectedFiles} files, {bytes} of {expectedBytes} bytes). The original was kept.");
            }
        }
        catch
        {
            RemoveCreated(created); // only what this move created and nobody changed since
            throw;
        }
        finally
        {
            foreach (var c in created)
            {
                c.Handle?.Dispose();
            }
        }

        BeforeRemoveSourceForTests?.Invoke(sourceDir);
        int left;
        var removed = new List<string>();
        var removedFolders = new List<string>();
        using (var rootHandle = OpenFolderHeld(source.FullName, copiedFolders))
        {
            left = rootHandle == null ? 1 : RemoveCopiedSource(source, rootHandle, copied, copiedFolders, removed, removedFolders);
        }

        if (left > 0)
        {
            var moved = new HashSet<string>(removed, StringComparer.OrdinalIgnoreCase);
            throw new PartialMoveException(
                $"'{source.Name}' was copied to {destDir}, but {left} item(s) in the original folder changed during the move and were kept there: {sourceDir}",
                removed.Select(s => (s, copied[s].Target)).ToList(),
                copied.Where(c => !moved.Contains(c.Key)).Select(c => (c.Value.Target, c.Value.Fingerprint)).ToList(),
                created.Where(c => c.IsDirectory).Select(c => c.Path).ToList(),
                removedFolders);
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
        Action<long>? bytesCopied,
        List<Created> created,
        Dictionary<string, CopiedFile> copied,
        Dictionary<string, FileIdentity> copiedFolders)
    {
        copiedFolders[source.FullName] = IdentifyPath(source.FullName, isDirectory: true);

        // Folders can carry named streams too; they are not carried over, so refuse before anything is removed.
        if (NamedStreams(source.FullName).Count > 0)
        {
            throw new IOException($"The folder '{source.Name}' has extra data (named streams) that a move to another drive does not carry over; it was not moved. Copy it instead.");
        }

        if (!Directory.Exists(destDir) || !created.Exists(c => c.IsDirectory && string.Equals(c.Path, destDir, StringComparison.OrdinalIgnoreCase)))
        {
            // Atomic: a folder only counts as this move's if this move created it. One that another program
            // created meanwhile is used but never removed.
            var folder = CreateOwnedDirectory(destDir, out var error);
            if (folder != null)
            {
                created.Add(folder);
                AfterFolderCreatedForTests?.Invoke(destDir);
            }
            else if (error != ErrorAlreadyExists)
            {
                throw new IOException($"{destDir} could not be created (Windows error {error}).");
            }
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

            // Remember exactly which file was copied, so only that file is ever deleted from the source later;
            // a file that changes while being copied fails the move.
            var target = Path.Combine(destDir, file.Name);
            var before = IdentifyPath(file.FullName, isDirectory: false);
            var (targetIdentity, sha256, streams) = CopyFileOwned(file, target, ct, bytesCopied);
            created.Add(new Created(target, targetIdentity, false, null));
            AfterFileCopiedForTests?.Invoke(target);
            if (!IdentifyPath(file.FullName, isDirectory: false).Matches(before, isDirectory: false))
            {
                throw new IOException($"'{file.Name}' changed while it was being copied. The original was kept.");
            }

            // The copy as this move wrote it (only if it is still that file), so a later undo never takes a copy
            // that was changed or replaced since for this move's own.
            var fingerprint = FingerprintIfSame(target, targetIdentity, sha256);
            copied[file.FullName] = new CopiedFile(before, sha256, streams, target, targetIdentity, fingerprint);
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

            CopyInto(sub, Path.Combine(destDir, sub.Name), ref files, ref bytes, ref skipped, ct, bytesCopied, created, copied, copiedFolders);
        }
    }

    /// <summary>
    /// Deletes source files that are still exactly the files copied, then the emptied folders (never recursively,
    /// so anything added during the move stays). Returns how many items were kept.
    /// </summary>
    private static int RemoveCopiedSource(
        DirectoryInfo source,
        SafeFileHandle sourceHandle,
        IReadOnlyDictionary<string, CopiedFile> copied,
        IReadOnlyDictionary<string, FileIdentity> copiedFolders,
        List<string> removed,
        List<string> removedFolders)
    {
        // sourceHandle is held for the whole call (no delete/rename sharing), so this path keeps naming the folder
        // that was checked; it cannot be swapped for a junction or another folder while its contents are processed.
        var kept = 0;
        foreach (var file in source.EnumerateFiles("*", Direct))
        {
            if (!copied.TryGetValue(file.FullName, out var expected))
            {
                kept++; // added since it was copied
                continue;
            }

            // The copy stays held (its data and every named stream: no writers, no delete or rename) from its check
            // until the original is gone, so the only copy can never change or vanish in between.
            using var hold = HoldCopyAsWritten(expected);
            if (hold != null && DeleteIfSame(file.FullName, expected.Source, isDirectory: false, expected.Sha256, expected.Streams))
            {
                removed.Add(file.FullName);
            }
            else
            {
                kept++; // copy missing, changed or unreadable, or source replaced, modified or in use
            }
        }

        foreach (var sub in source.EnumerateDirectories("*", Direct))
        {
            // Open without following links, check through the handle (not a link, the folder that was copied),
            // and keep it held while descending; a link or a substituted folder is kept, never followed.
            using var subHandle = OpenFolderHeld(sub.FullName, copiedFolders);
            if (subHandle == null)
            {
                kept++;
                continue;
            }

            BeforeDescendForTests?.Invoke(sub.FullName);
            kept += RemoveCopiedSource(sub, subHandle, copied, copiedFolders, removed, removedFolders);
        }

        if (kept == 0)
        {
            if (DeleteThroughHandle(sourceHandle, isDirectory: true))
            {
                removedFolders.Add(source.FullName);
            }
            else
            {
                kept++; // something new appeared in this folder
            }
        }

        return kept;
    }

    /// <summary>Test hook: runs right before a copy is verified during source cleanup (may throw to simulate a read error).</summary>
    internal static Action<string>? BeforeVerifyCopyForTests { get; set; }

    /// <summary>
    /// Holds the copy and checks that it is still exactly what this move wrote: same file, same size and time, same
    /// content, and the same named streams. Every stream has its own sharing, so the data and each named stream are
    /// opened denying other writers and deleters, and checked through those handles. Returns the held handles (keep
    /// them until the original is deleted), or null when the copy is not as written or cannot be verified.
    /// </summary>
    private static Hold? HoldCopyAsWritten(CopiedFile expected)
    {
        var hold = new Hold();
        try
        {
            BeforeVerifyCopyForTests?.Invoke(expected.Target);
            var copy = hold.Add(OpenHeld(expected.Target, readData: true));
            if (copy.IsInvalid || !TryIdentity(copy, out var now) || !now.Matches(expected.TargetIdentity, isDirectory: false) ||
                !HashThrough(copy).AsSpan().SequenceEqual(expected.Sha256))
            {
                hold.Dispose();
                return null;
            }

            var names = NamedStreams(expected.Target);
            byte[]? streams = null;
            if (names.Count > 0)
            {
                using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                foreach (var name in names)
                {
                    var stream = hold.Add(CreateFileW(expected.Target + name, GenericRead, FileShareRead, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero));
                    if (stream.IsInvalid)
                    {
                        hold.Dispose();
                        return null;
                    }

                    hash.AppendData(System.Text.Encoding.Unicode.GetBytes(name.ToUpperInvariant())); // as HashStreams
                    hash.AppendData(HashInput(stream));
                }

                streams = hash.GetHashAndReset();
            }

            if (streams == null ? expected.Streams != null : expected.Streams == null || !streams.AsSpan().SequenceEqual(expected.Streams))
            {
                hold.Dispose();
                return null;
            }

            return hold;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            hold.Dispose();
            return null;
        }
    }

    /// <summary>All bytes behind a handle (named streams are small: zone marks, tags).</summary>
    private static byte[] HashInput(SafeFileHandle handle)
    {
        using var data = new MemoryStream();
        var buffer = new byte[1 << 16];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            data.Write(buffer, 0, read);
            offset += read;
        }

        return data.ToArray();
    }

    /// <summary>Handles kept open together and closed together.</summary>
    private sealed class Hold : IDisposable
    {
        private readonly List<SafeFileHandle> _handles = new();

        public SafeFileHandle Add(SafeFileHandle handle)
        {
            _handles.Add(handle);
            return handle;
        }

        public void Dispose()
        {
            foreach (var handle in _handles)
            {
                handle.Dispose();
            }

            _handles.Clear();
        }
    }

    /// <summary>A folder's identity as text (volume and file ID), as recorded for undo.</summary>
    internal static string FolderId(FileIdentity identity) => $"{identity.Volume:x}-{identity.FileId:x}";

    /// <summary>The identity of the folder at <paramref name="path"/> (not following links), or null.</summary>
    internal static string? FolderId(string path) =>
        Directory.Exists(path) && TryIdentify(path, out var identity) ? FolderId(identity) : null;

    /// <summary>
    /// The two files hold the same data (both read through handles that deny writers). False when either cannot be
    /// read.
    /// </summary>
    internal static bool SameContent(string a, string b)
    {
        try
        {
            using var first = CreateFileW(a, FileReadAttributes | FileReadData, FileShareRead, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            using var second = CreateFileW(b, FileReadAttributes | FileReadData, FileShareRead, IntPtr.Zero, OpenExisting, FileFlagOpenReparsePoint, IntPtr.Zero);
            if (first.IsInvalid || second.IsInvalid || RandomAccess.GetLength(first) != RandomAccess.GetLength(second))
            {
                return false;
            }

            var x = new byte[1 << 16];
            var y = new byte[1 << 16];
            long offset = 0;
            while (true)
            {
                var n = RandomAccess.Read(first, x, offset);
                var m = RandomAccess.Read(second, y, offset);
                if (n != m || !x.AsSpan(0, n).SequenceEqual(y.AsSpan(0, m)))
                {
                    return false;
                }

                if (n == 0)
                {
                    return true;
                }

                offset += n;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Opens a source folder for cleanup: no link following, delete access, others may read and write inside it but
    /// not delete or rename it. Returns null (and keeps the folder) when it is a link, is not the folder that was
    /// copied, or cannot be opened.
    /// </summary>
    private static SafeFileHandle? OpenFolderHeld(string path, IReadOnlyDictionary<string, FileIdentity> copiedFolders)
    {
        if (!copiedFolders.TryGetValue(path, out var expected))
        {
            return null;
        }

        var handle = CreateFileW(
            path,
            Delete | FileReadAttributes | FileListDirectory,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
            (info.FileAttributes & (uint)FileAttributes.ReparsePoint) != 0 ||
            (info.FileAttributes & (uint)FileAttributes.Directory) == 0 ||
            !TryIdentity(handle, out var actual) || !actual.Matches(expected, isDirectory: true))
        {
            handle.Dispose();
            return null;
        }

        return handle;
    }

    /// <summary>Removes what a failed move created, newest first, skipping anything changed or replaced since.</summary>
    private static void RemoveCreated(List<Created> created)
    {
        for (var i = created.Count - 1; i >= 0; i--)
        {
            var c = created[i];
            if (c.Handle != null)
            {
                // A folder that is not empty (another program added to it) is not deleted: deletion fails.
                DeleteThroughHandle(c.Handle, isDirectory: true);
            }
            else
            {
                DeleteIfSame(c.Path, c.Identity, c.IsDirectory);
            }
        }
    }

    /// <summary>
    /// Deletes <paramref name="path"/> only if it is still the file or folder described by
    /// <paramref name="expected"/>. The check and the delete use one handle opened with delete access that denies
    /// other programs write and delete access, so nothing can be changed, renamed or swapped in between. Folders
    /// are only deleted when empty. Returns false (and deletes nothing) when the item is different, in use or gone.
    /// </summary>
    /// <param name="path">The item to delete.</param>
    /// <param name="expected">What it must still be.</param>
    /// <param name="isDirectory">A folder (deleted only when empty).</param>
    /// <param name="expectedSha256">For a moved file: the hash of its data as copied.</param>
    /// <param name="expectedStreams">For a moved file: the hash of its named streams as copied (null: it had none).</param>
    private static bool DeleteIfSame(string path, FileIdentity expected, bool isDirectory, byte[]? expectedSha256 = null, byte[]? expectedStreams = null)
    {
        using var handle = CreateFileW(
            path,
            Delete | FileReadAttributes | FileWriteAttributes | (expectedSha256 != null ? FileReadData : 0),
            FileShareRead,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid || !TryIdentity(handle, out var actual) || !actual.Matches(expected, isDirectory))
        {
            return false;
        }

        // File ID, size and time do not describe the contents (an in-place edit of the same size can keep all
        // three, e.g. within FAT's two-second time resolution), so compare the bytes too. No one can write
        // meanwhile: the handle denies write access.
        try
        {
            if (expectedSha256 != null && !HashThrough(handle).AsSpan().SequenceEqual(expectedSha256))
            {
                return false;
            }
        }
        catch (IOException)
        {
            return false; // cannot be compared: keep it
        }

        // Named streams (gained, lost or changed since the copy) would be lost with the original.
        if (expectedSha256 != null)
        {
            byte[]? streams;
            try
            {
                streams = HashStreams(path, input: null);
            }
            catch (IOException)
            {
                return false; // cannot tell: keep the original
            }

            if (streams == null ? expectedStreams != null : expectedStreams == null || !streams.AsSpan().SequenceEqual(expectedStreams))
            {
                return false;
            }
        }

        AfterIdentityCheckForTests?.Invoke(path);
        return DeleteThroughHandle(handle, isDirectory);
    }

    /// <summary>Opens a file so that nobody else can write, delete or rename it while the handle is held.</summary>
    private static SafeFileHandle OpenHeld(string path, bool readData) => CreateFileW(
        path,
        FileReadAttributes | (readData ? FileReadData : 0),
        FileShareRead,
        IntPtr.Zero,
        OpenExisting,
        FileFlagOpenReparsePoint,
        IntPtr.Zero);

    private static byte[] HashThrough(SafeFileHandle handle)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        long offset = 0;
        int read;
        while ((read = RandomAccess.Read(handle, buffer, offset)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            offset += read;
        }

        return hash.GetHashAndReset();
    }

    /// <summary>Marks the file or (empty) folder behind <paramref name="handle"/> for deletion.</summary>
    private static bool DeleteThroughHandle(SafeFileHandle handle, bool isDirectory)
    {
        // Delete through the handle (POSIX semantics: the name is gone immediately; read-only is ignored).
        var ex = new FileDispositionInfoEx { Flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly };
        if (SetFileInformationByHandle(handle, FileDispositionInfoExClass, ref ex, (uint)Marshal.SizeOf<FileDispositionInfoEx>()))
        {
            return true;
        }

        // Older Windows: clear read-only through the handle, then mark the file for deletion.
        if (!isDirectory && GetFileInformationByHandleEx(handle, FileBasicInfoClass, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>()) &&
            (basic.FileAttributes & (uint)FileAttributes.ReadOnly) != 0)
        {
            basic.FileAttributes &= ~(uint)FileAttributes.ReadOnly;
            SetFileInformationByHandle(handle, FileBasicInfoClass, ref basic, (uint)Marshal.SizeOf<FileBasicInfo>());
        }

        var plain = new FileDispositionInfo { DeleteFile = 1 };
        return SetFileInformationByHandle(handle, FileDispositionInfoClass, ref plain, (uint)Marshal.SizeOf<FileDispositionInfo>());
    }

    private static FileIdentity IdentifyPath(string path, bool isDirectory)
    {
        using var handle = CreateFileW(
            path,
            FileReadAttributes,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics | FileFlagOpenReparsePoint,
            IntPtr.Zero);
        if (handle.IsInvalid || !TryIdentity(handle, out var identity))
        {
            throw new IOException($"{(isDirectory ? "Folder" : "File")} information for '{path}' could not be read (Windows error {Marshal.GetLastWin32Error()}).");
        }

        return identity;
    }

    internal static bool TryIdentity(SafeFileHandle handle, out FileIdentity identity)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            identity = default;
            return false;
        }

        identity = new FileIdentity(
            info.VolumeSerialNumber,
            ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow,
            ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            info.LastWriteTime);
        return true;
    }

    /// <summary>
    /// The named data streams of a file (":name:$DATA"), without the main one. Empty when it has none or its drive
    /// cannot store any. Any other failure to list them throws, so a move never treats an incomplete list as all of
    /// them.
    /// </summary>
    internal static List<string> NamedStreams(string path)
    {
        var names = new List<string>();
        var find = FindFirstStreamW(path, 0, out var data, 0);
        var firstError = find == InvalidHandle ? Marshal.GetLastWin32Error() : 0;
        if (StreamListResultForTests?.Invoke(path, 0) is int simulatedFirst)
        {
            if (find != InvalidHandle)
            {
                FindClose(find);
            }

            find = InvalidHandle;
            firstError = simulatedFirst;
        }

        if (find == InvalidHandle)
        {
            var error = firstError;
            if (error == ErrorHandleEof || !DriveHasNamedStreams(path))
            {
                return names;
            }

            throw StreamListError(path, error);
        }

        try
        {
            var listed = 0;
            while (true)
            {
                listed++;
                if (!string.Equals(data.StreamName, "::$DATA", StringComparison.OrdinalIgnoreCase) &&
                    data.StreamName.EndsWith(":$DATA", StringComparison.OrdinalIgnoreCase))
                {
                    names.Add(data.StreamName);
                }

                var more = FindNextStreamW(find, out data);
                var nextError = more ? 0 : Marshal.GetLastWin32Error();
                if (StreamListResultForTests?.Invoke(path, listed) is int simulated)
                {
                    more = false;
                    nextError = simulated;
                }

                if (!more)
                {
                    var error = nextError;
                    if (error != ErrorHandleEof)
                    {
                        throw StreamListError(path, error);
                    }

                    break;
                }
            }
        }
        finally
        {
            FindClose(find);
        }

        return names;
    }

    private static IOException StreamListError(string path, int error) =>
        new($"The extra data of '{Path.GetFileName(path)}' could not be listed (Windows error {error}); it was not moved.");

    internal static bool DriveHasNamedStreams(string path)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(path));
        return string.IsNullOrEmpty(root) ||
               !GetVolumeInformationW(root, null, 0, out _, out _, out var flags, null, 0) ||
               (flags & FileNamedStreams) != 0;
    }

    /// <summary>
    /// SHA-256 over the names and contents of a file's named streams, null when it has none. With
    /// <paramref name="input"/> the streams are also copied to that file (it must be new); a drive that cannot store
    /// them fails the copy.
    /// </summary>
    internal static byte[]? HashStreams(string path, string? input, CancellationToken ct = default, Action<long>? bytesCopied = null)
    {
        var names = NamedStreams(path);
        if (names.Count == 0)
        {
            return null;
        }

        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        foreach (var name in names)
        {
            using var from = CreateFileW(path + name, GenericRead, FileShareRead | FileShareDelete, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
            if (from.IsInvalid)
            {
                throw new IOException($"'{Path.GetFileName(path)}' has extra data ({name}) that could not be read (Windows error {Marshal.GetLastWin32Error()}).");
            }

            SafeFileHandle? to = null;
            if (input != null)
            {
                to = CreateFileW(input + name, GenericWrite, FileShareDelete, IntPtr.Zero, CreateNew, FileAttributeNormal, IntPtr.Zero);
                if (to.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    to.Dispose();
                    throw new IOException(
                        $"'{Path.GetFileName(path)}' has extra data ({name.Split(':')[1]}) that {Path.GetPathRoot(Path.GetFullPath(input))} cannot store (Windows error {error}); the folder was not moved.");
                }
            }

            using (to)
            {
                hash.AppendData(System.Text.Encoding.Unicode.GetBytes(name.ToUpperInvariant()));
                long offset = 0;
                int read;
                while ((read = RandomAccess.Read(from, buffer, offset)) > 0)
                {
                    if (to != null)
                    {
                        RandomAccess.Write(to, buffer.AsSpan(0, read), offset);
                        bytesCopied?.Invoke(read);
                        ct.ThrowIfCancellationRequested();
                    }

                    hash.AppendData(buffer, 0, read);
                    offset += read;
                }
            }
        }

        return hash.GetHashAndReset();
    }

    /// <summary>
    /// Copies a file to a new path through a handle this move created exclusively (no sharing), with its named
    /// streams, times and attributes, and returns the identity read from that handle before it is closed. Progress
    /// is reported per chunk, so pausing and cancelling work inside a large file.
    /// </summary>
    private static (FileIdentity Identity, byte[] Sha256, byte[]? Streams) CopyFileOwned(FileInfo file, string target, CancellationToken ct, Action<long>? bytesCopied)
    {
        using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);

        // Created with delete access and no sharing: if anything below fails, the partial copy is deleted through
        // this same handle, so it can never be left behind (or confused with another program's file).
        var handle = CreateFileW(target, GenericRead | GenericWrite | Delete, 0, IntPtr.Zero, CreateNew, FileAttributeNormal, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw error is ErrorAlreadyExists or ErrorFileExists
                ? new IOException($"'{target}' already exists.")
                : new IOException($"'{target}' could not be created (Windows error {error}).");
        }

        using var output = new FileStream(handle, FileAccess.ReadWrite, 1 << 16);
        try
        {
            using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
            var buffer = new byte[1 << 16];
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                hash.AppendData(buffer, 0, read);
                bytesCopied?.Invoke(read); // may pause, or throw to cancel
                ct.ThrowIfCancellationRequested();
            }

            output.Flush(flushToDisk: false);
            var streams = HashStreams(file.FullName, target, ct, bytesCopied);
            File.SetCreationTimeUtc(handle, file.CreationTimeUtc);
            File.SetLastWriteTimeUtc(handle, file.LastWriteTimeUtc);
            File.SetAttributes(handle, file.Attributes & ~(FileAttributes.Compressed | FileAttributes.Encrypted | FileAttributes.SparseFile | FileAttributes.ReparsePoint));
            WhileCopyOpenForTests?.Invoke(target);
            if (!TryIdentity(handle, out var identity))
            {
                throw new IOException($"File information for '{target}' could not be read (Windows error {Marshal.GetLastWin32Error()}).");
            }

            return (identity, hash.GetHashAndReset(), streams);
        }
        catch
        {
            DeleteThroughHandle(handle, isDirectory: false); // the partial copy is this move's own
            throw;
        }
    }

    private const int FileCaseSensitiveInfo = 23; // FILE_INFO_BY_HANDLE_CLASS

    /// <summary>Gets a value indicating whether names in the folder that differ only in case are different files.</summary>
    internal static bool IsCaseSensitive(string folder)
    {
        using var handle = CreateFileW(folder, FileReadAttributes, FileShareRead | FileShareWrite | FileShareDelete, IntPtr.Zero, OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
        return !handle.IsInvalid && GetFileFlagsByHandle(handle, FileCaseSensitiveInfo, out uint flags, sizeof(uint)) && (flags & 1) != 0;
    }

    /// <summary>Makes an empty folder case-sensitive; false where Windows does not allow it (FAT, older Windows).</summary>
    private static bool MakeCaseSensitive(SafeFileHandle folder)
    {
        var info = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            Marshal.WriteInt32(info, 1);
            return SetFileInformationByHandle(folder, FileCaseSensitiveInfo, info, sizeof(uint));
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }
    }

    /// <summary>
    /// Creates a folder that must not exist yet, atomically, and returns it with the handle it was created with
    /// (delete access; others may read and write inside it but not delete or rename it). Null when it could not be
    /// created; <paramref name="error"/> is <see cref="ErrorAlreadyExists"/> when the name was taken.
    /// </summary>
    private static Created? CreateOwnedDirectory(string path, out int error)
    {
        var full = Path.GetFullPath(path);
        var ntPath = full.StartsWith(@"\\?\", StringComparison.Ordinal) ? @"\??\" + full[4..]
            : full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\??\UNC\" + full[2..]
            : @"\??\" + full;
        var buffer = Marshal.StringToHGlobalUni(ntPath);
        var name = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        try
        {
            Marshal.StructureToPtr(new UnicodeString { Length = (ushort)(ntPath.Length * 2), MaximumLength = (ushort)(ntPath.Length * 2), Buffer = buffer }, name, false);
            var attributes = new ObjectAttributes { Length = Marshal.SizeOf<ObjectAttributes>(), ObjectName = name, Attributes = ObjCaseInsensitive };
            var status = NtCreateFile(
                out var handle,
                Delete | FileReadAttributes | FileWriteAttributes | Synchronize | FileListDirectory,
                ref attributes,
                out _,
                IntPtr.Zero,
                0,
                FileShareRead | FileShareWrite,
                FileCreateDisposition,
                FileDirectoryFile | FileSynchronousIoNonAlert | FileOpenReparsePointOption,
                IntPtr.Zero,
                0);
            if (status != 0)
            {
                handle.Dispose();
                error = status == StatusObjectNameCollision ? ErrorAlreadyExists : RtlNtStatusToDosError(status);
                return null;
            }

            if (!TryIdentity(handle, out var identity))
            {
                handle.Dispose();
                error = Marshal.GetLastWin32Error();
                return null;
            }

            error = 0;
            return new Created(path, identity, true, handle);
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(buffer);
        }
    }

    private const int ErrorHandleEof = 38;
    private const uint FileNamedStreams = 0x00040000;
    private const int FileRenameInfoClass = 3;
    private const uint MoveFileCopyAllowed = 0x2;
    private const uint MoveFileWriteThrough = 0x8;
    private const uint ProgressContinue = 0;
    private const uint ProgressCancel = 1;
    private const uint CopyFileFailIfExists = 0x1;
    private const int ErrorRequestAborted = 1235;
    private static readonly IntPtr InvalidHandle = new(-1);
    private const uint Delete = 0x00010000;
    private const uint FileReadAttributes = 0x0080;
    private const uint FileWriteAttributes = 0x0100;
    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileReadData = 0x0001;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint CreateNew = 1;
    private const uint FileAttributeNormal = 0x80;
    private const int ErrorFileExists = 80;
    private const uint Synchronize = 0x00100000;
    private const uint FileListDirectory = 0x0001;
    private const uint ObjCaseInsensitive = 0x40;
    private const uint FileCreateDisposition = 2;
    private const uint FileDirectoryFile = 0x1;
    private const uint FileSynchronousIoNonAlert = 0x20;
    private const uint FileOpenReparsePointOption = 0x00200000;
    private const int StatusObjectNameCollision = unchecked((int)0xC0000035);
    private const int FileBasicInfoClass = 0;
    private const int FileDispositionInfoClass = 4;
    private const int FileDispositionInfoExClass = 21;
    private const uint DispositionDelete = 0x1;
    private const uint DispositionPosixSemantics = 0x2;
    private const uint DispositionIgnoreReadOnly = 0x10;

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

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public IntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        public long CreationTime;
        public long LastAccessTime;
        public long LastWriteTime;
        public long ChangeTime;
        public uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo
    {
        public byte DeleteFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoEx
    {
        public uint Flags;
    }

    private delegate uint CopyProgressRoutine(
        long totalFileSize,
        long totalBytesTransferred,
        long streamSize,
        long streamBytesTransferred,
        uint streamNumber,
        uint callbackReason,
        IntPtr sourceFile,
        IntPtr destinationFile,
        IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileRenameInfo
    {
        public byte ReplaceIfExists;
        public IntPtr RootDirectory;
        public uint FileNameLength;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Win32FindStreamData
    {
        public long StreamSize;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 296)]
        public string StreamName;
    }

    // 2.0 (plan B12): every path handed to Windows here goes through ExactPath.ForNative, so paths over 260
    // characters and names ending in a dot or a space work whether or not long paths are turned on in Windows.
    private static bool CopyFileExW(string existingFileName, string newFileName, CopyProgressRoutine progressRoutine, IntPtr data, ref int cancel, uint copyFlags) =>
        CopyFileExNative(ExactPath.ForNative(existingFileName), ExactPath.ForNative(newFileName), progressRoutine, data, ref cancel, copyFlags);

    private static bool MoveFileWithProgressW(string existingFileName, string newFileName, CopyProgressRoutine progressRoutine, IntPtr data, uint flags) =>
        MoveFileWithProgressNative(ExactPath.ForNative(existingFileName), ExactPath.ForNative(newFileName), progressRoutine, data, flags);

    private static IntPtr FindFirstStreamW(string fileName, int infoLevel, out Win32FindStreamData data, uint flags) =>
        FindFirstStreamNative(ExactPath.ForNative(fileName), infoLevel, out data, flags);

    private static SafeFileHandle CreateFileW(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template) =>
        CreateFileNative(ExactPath.ForNative(fileName), access, share, security, creation, flags, template);

    [DllImport("kernel32.dll", EntryPoint = "CopyFileExW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileExNative(string existingFileName, string newFileName, CopyProgressRoutine progressRoutine, IntPtr data, ref int cancel, uint copyFlags);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileWithProgressW", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileWithProgressNative(string existingFileName, string newFileName, CopyProgressRoutine progressRoutine, IntPtr data, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr file, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, IntPtr info, uint size);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumeInformationW(string rootPath, char[]? volumeName, uint volumeNameSize, out uint serial, out uint maxComponent, out uint flags, char[]? fileSystemName, uint fileSystemNameSize);

    [DllImport("kernel32.dll", EntryPoint = "FindFirstStreamW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr FindFirstStreamNative(string fileName, int infoLevel, out Win32FindStreamData data, uint flags);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindNextStreamW(IntPtr findStream, out Win32FindStreamData data);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(IntPtr findFile);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileNative(string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int infoClass, out FileBasicInfo info, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileFlagsByHandle(SafeFileHandle file, int infoClass, out uint info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FileDispositionInfoEx info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FileDispositionInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int infoClass, ref FileBasicInfo info, uint size);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(
        out SafeFileHandle handle,
        uint access,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatus,
        IntPtr allocationSize,
        uint fileAttributes,
        uint shareAccess,
        uint createDisposition,
        uint createOptions,
        IntPtr eaBuffer,
        uint eaLength);

    [DllImport("ntdll.dll")]
    private static extern int RtlNtStatusToDosError(int status);
}

/// <summary>
/// A move to another drive that copied everything but kept some originals (they changed during the move). Says what
/// was moved and what was only copied, so the move can still be undone.
/// </summary>
public sealed class PartialMoveException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="PartialMoveException"/> class.</summary>
    public PartialMoveException(
        string message,
        IReadOnlyList<(string Source, string Target)> moved,
        IReadOnlyList<(string Target, string? Fingerprint)> copiedOnly,
        IReadOnlyList<string> createdFolders,
        IReadOnlyList<string>? removedFolders = null)
        : base(message)
    {
        Moved = moved;
        CopiedOnly = copiedOnly;
        CreatedFolders = createdFolders;
        RemovedFolders = removedFolders ?? Array.Empty<string>();
    }

    /// <summary>Gets the original folders that were emptied and removed (all their contents moved).</summary>
    public IReadOnlyList<string> RemovedFolders { get; }

    /// <summary>Gets the files whose original was removed: they are now only at the target.</summary>
    public IReadOnlyList<(string Source, string Target)> Moved { get; }

    /// <summary>
    /// Gets the copies whose original was kept (it changed during the move), with their fingerprint as written (null
    /// when it could not be read; such a copy is never removed by undo).
    /// </summary>
    public IReadOnlyList<(string Target, string? Fingerprint)> CopiedOnly { get; }

    /// <summary>Gets the folders the move created, parents first.</summary>
    public IReadOnlyList<string> CreatedFolders { get; }
}
