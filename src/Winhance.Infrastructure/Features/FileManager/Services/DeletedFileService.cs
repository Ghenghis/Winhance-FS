using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Deleted-file listing and recovery through the Rust engine (<c>nexus_undelete_*</c>).</summary>
public sealed class DeletedFileService(ILogService? log = null) : IDeletedFileService
{
    /// <summary>
    /// One scan or recovery at a time. The engine has one cancel switch for both (<c>nexus_undelete_cancel</c>), so a
    /// cancel registered by one operation must never be able to reach another one. Background checks
    /// (<see cref="DeletedFileScanOptions.Background"/>) give way to the user's own scans and recoveries.
    /// </summary>
    internal static DeletedFileGate Gate { get; } = new();

    internal const string BusyMessage = "Another deleted-file scan or recovery is running";

    public IReadOnlyList<string> ScannableDrives()
    {
        var drives = new List<string>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase)
                    && d.DriveType is DriveType.Fixed or DriveType.Removable)
                {
                    drives.Add(d.RootDirectory.FullName);
                }
            }
            catch (IOException)
            {
                // drive went away while listing
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return drives;
    }

    public async Task<DeletedFileScan> ScanAsync(string drive, DeletedFileScanOptions options, IProgress<long>? recordsRead = null, CancellationToken ct = default)
    {
        var root = NormalizeDrive(drive);
        if (root == null)
        {
            return new DeletedFileScan(drive, Array.Empty<DeletedFile>(), 0, false, 0, $"{drive}: choose a drive such as C:\\");
        }

        var request = JsonSerializer.Serialize(new
        {
            begun = true,
            root,
            query = options.Query ?? string.Empty,
            limit = Math.Max(1, options.Limit),
            includeOverwritten = options.IncludeOverwritten,
            since = options.DeletedSince is { } since ? new DateTimeOffset(since.ToUniversalTime()).ToUnixTimeSeconds() : (long?)null,
            myFilesOnly = options.MyFilesOnly,
        });

        if (!options.Background)
        {
            using (await Gate.EnterAsync(ct).ConfigureAwait(false))
            {
                return await ScanHoldingGateAsync(root, request, recordsRead, ct).ConfigureAwait(false);
            }
        }

        // A background check never waits: it runs only when nothing else does, and stops when the user starts a scan
        // or recovery.
        using var lease = Gate.TryEnterBackground();
        if (lease == null)
        {
            return Busy(root);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, lease.Yield);
        try
        {
            return await ScanHoldingGateAsync(root, request, recordsRead, stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lease.Yield.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            log?.Log(LogLevel.Info, $"The automatic check of {root} gave way to a deleted-file scan or recovery");
            return Busy(root);
        }
    }

    private static DeletedFileScan Busy(string root) =>
        new(root, Array.Empty<DeletedFile>(), 0, false, 0, BusyMessage) { Busy = true };

    private async Task<DeletedFileScan> ScanHoldingGateAsync(string root, string request, IProgress<long>? recordsRead, CancellationToken ct)
    {
        try
        {
            // The engine's cancel control for this operation is installed before the callback is registered, so a
            // cancel at any moment from here on reaches this operation (and only this one).
            Native.nexus_undelete_begin();
            using var cancel = ct.Register(Native.nexus_undelete_cancel);
            ct.ThrowIfCancellationRequested();
            // DisposeAsync waits for running callbacks, so none reads the counter after the gate is released
            await using var poll = recordsRead == null
                ? null
                : new Timer(_ => ReportProgress(recordsRead), null, 250, 250);
            var json = await Task.Run(() => Call(Native.nexus_undelete_scan(request)), CancellationToken.None).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return ParseScan(root, json);
        }
        catch (DllNotFoundException ex)
        {
            log?.Log(LogLevel.Error, "nexus_core.dll is missing", ex);
            return new DeletedFileScan(root, Array.Empty<DeletedFile>(), 0, false, 0, "The search engine (nexus_core.dll) is missing");
        }
        catch (EntryPointNotFoundException ex)
        {
            log?.Log(LogLevel.Error, "nexus_core.dll is too old for deleted-file scans", ex);
            return new DeletedFileScan(root, Array.Empty<DeletedFile>(), 0, false, 0, "The search engine (nexus_core.dll) is out of date");
        }
    }

    /// <summary>Timer callback: runs on a thread-pool thread, so a missing or old engine must not escape from it.</summary>
    private void ReportProgress(IProgress<long> recordsRead)
    {
        try
        {
            recordsRead.Report((long)Native.nexus_undelete_progress());
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // the scan itself reports the missing or out-of-date engine
            log?.Log(LogLevel.Warning, "Deleted-file scan progress is unavailable", ex);
        }
    }

    public async Task<DeletedFileRecovery> RecoverAsync(string drive, DeletedFile file, string destinationFolder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        var root = NormalizeDrive(drive);
        if (root == null)
        {
            return Failed(file, $"{drive}: choose a drive such as C:\\");
        }

        if (!file.CanRecover)
        {
            return Failed(file, file.Reason ?? "This file cannot be recovered");
        }

        var request = JsonSerializer.Serialize(new { begun = true, root, record = file.Record, seq = file.Seq, name = file.Name, destination = destinationFolder });
        // A background check holding the gate stops at once and gives way.
        using var held = await Gate.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            // A cancel stops the copy between clusters; the engine then removes the partial file. Its control is
            // installed before the callback is registered, so no cancel is lost while the engine starts.
            Native.nexus_undelete_begin();
            using var cancel = ct.Register(Native.nexus_undelete_cancel);
            ct.ThrowIfCancellationRequested();
            var json = await Task.Run(() => Call(Native.nexus_undelete_recover(request)), CancellationToken.None).ConfigureAwait(false);

            // A file the engine finished saving is reported as saved even if Cancel came too late to stop it;
            // otherwise a retry would save it twice. An unfinished copy is reported as cancelled.
            var result = ParseRecovery(file, json);
            // Exception: when the engine could not remove the incomplete copy, its message (with the path to delete)
            // is returned so the user can find the file.
            if (!result.Success && result.Error?.Contains("could not be removed", StringComparison.Ordinal) != true)
            {
                ct.ThrowIfCancellationRequested();
            }

            return result;
        }
        catch (DllNotFoundException)
        {
            return Failed(file, "The search engine (nexus_core.dll) is missing");
        }
        catch (EntryPointNotFoundException)
        {
            return Failed(file, "The search engine (nexus_core.dll) is out of date");
        }
    }

    public bool IsOnDrive(string folder, string drive)
    {
        var a = VolumeOf(folder);
        var b = VolumeOf(drive);
        return a != null && b != null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    internal static string? NormalizeDrive(string? drive)
    {
        var d = (drive ?? string.Empty).Trim();
        if (d.Length < 2 || d.Length > 3 || !char.IsAsciiLetter(d[0]) || d[1] != ':' || (d.Length == 3 && d[2] != '\\' && d[2] != '/'))
        {
            return null;
        }

        return char.ToUpperInvariant(d[0]) + ":\\";
    }

    internal static DeletedFileScan ParseScan(string root, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            var error = r.TryGetProperty("error", out var e) ? e.GetString() : null;
            if (r.TryGetProperty("cancelled", out var c) && c.GetBoolean())
            {
                throw new OperationCanceledException();
            }

            return new DeletedFileScan(root, Array.Empty<DeletedFile>(), 0, false, 0, error ?? "The scan failed");
        }

        var files = r.GetProperty("files").EnumerateArray().Select(f =>
        {
            var modified = f.GetProperty("modified").GetInt64();
            var deleted = f.TryGetProperty("deleted", out var d) && d.TryGetInt64(out var t) ? LocalTime(t) : null;
            return new DeletedFile(
                f.GetProperty("record").GetInt64(),
                f.GetProperty("name").GetString() ?? string.Empty,
                f.GetProperty("path").GetString() ?? string.Empty,
                f.GetProperty("folderKnown").GetBoolean(),
                f.GetProperty("folderDeleted").GetBoolean(),
                f.GetProperty("size").GetInt64(),
                LocalTime(modified),
                ParseVerdict(f.GetProperty("verdict").GetString()),
                f.TryGetProperty("reason", out var why) ? why.GetString() : null,
                f.GetProperty("reusedClusters").GetInt64(),
                f.GetProperty("totalClusters").GetInt64())
            {
                Seq = f.TryGetProperty("seq", out var seq) && seq.TryGetInt32(out var n) ? n : null,
                Deleted = deleted,
            };
        }).ToList();
        return new DeletedFileScan(
            r.GetProperty("root").GetString() ?? root,
            files,
            r.GetProperty("total").GetInt32(),
            r.GetProperty("truncated").GetBoolean(),
            r.GetProperty("recordsScanned").GetInt64())
        {
            JournalFrom = r.TryGetProperty("journalFrom", out var from) && from.TryGetInt64(out var j) ? LocalTime(j) : null,
        };
    }

    /// <summary>Unix seconds as local time; null for a time no date can hold (an unreadable record).</summary>
    private static DateTime? LocalTime(long unixSeconds) =>
        unixSeconds is > -62135596800 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(unixSeconds).LocalDateTime : null;

    internal static DeletedFileRecovery ParseRecovery(DeletedFile file, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            return Failed(file, r.TryGetProperty("error", out var e) ? e.GetString() ?? "Recovery failed" : "Recovery failed");
        }

        return new DeletedFileRecovery(
            true,
            r.GetProperty("path").GetString(),
            r.GetProperty("bytes").GetInt64(),
            ParseVerdict(r.GetProperty("verdict").GetString()),
            r.GetProperty("reusedClusters").GetInt64(),
            r.GetProperty("blankClusters").GetInt64(),
            null)
        {
            DriveLocked = r.TryGetProperty("driveLocked", out var locked) && locked.GetBoolean(),
        };
    }

    internal static DeletedFileVerdict ParseVerdict(string? text) => text switch
    {
        "recoverable" => DeletedFileVerdict.Recoverable,
        "partial" => DeletedFileVerdict.Partial,
        "overwritten" => DeletedFileVerdict.Overwritten,
        "erased" => DeletedFileVerdict.Erased,
        _ => DeletedFileVerdict.Unsupported,
    };

    private static DeletedFileRecovery Failed(DeletedFile file, string error) =>
        new(false, null, 0, file.Verdict, 0, 0, error);

    private static string? VolumeOf(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var mount = new StringBuilder(1024);
            if (!GetVolumePathName(full, mount, mount.Capacity))
            {
                return null;
            }

            var name = new StringBuilder(128);
            return GetVolumeNameForVolumeMountPoint(mount.ToString(), name, name.Capacity) ? name.ToString() : mount.ToString();
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string Call(IntPtr reply)
    {
        if (reply == IntPtr.Zero)
        {
            return "{\"ok\":false,\"error\":\"No reply from the search engine\"}";
        }

        try
        {
            return Marshal.PtrToStringUTF8(reply) ?? string.Empty;
        }
        finally
        {
            Native.nexus_free_string(reply);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int bufferLength);

    private static class Native
    {
        private const string Dll = "nexus_core";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_undelete_scan([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_undelete_begin();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_undelete_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong nexus_undelete_progress();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_undelete_recover([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_free_string(IntPtr text);
    }
}
