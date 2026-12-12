using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Plan D10: similar pictures (perceptual hashes made by the engine, see <c>search/picture.rs</c>).</summary>
public partial class DuplicateFinderService
{
    /// <summary>The kinds of picture looked at when the scan names no types.</summary>
    public static readonly IReadOnlySet<string> PictureExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "jpg", "jpeg", "jpe", "jfif", "png", "gif", "bmp", "dib", "tif", "tiff", "webp", "heic", "heif", "jxr", "wdp", "ico",
    };

    /// <summary>Most bits two pHashes may differ in for the pictures to count as the same.</summary>
    internal const int MaxPHashDistance = 10;

    /// <summary>Most bits two dHashes may differ in for the pictures to count as the same. Wider than the pHash limit:
    /// on flat areas (a clear sky) neighbouring cells are nearly equal, so re-encoding flips some dHash bits; unrelated
    /// pictures differ in about half of them (32).</summary>
    internal const int MaxDHashDistance = 20;

    /// <summary>Most a picture's width-to-height ratio may differ (as a share) from another's in the same group.</summary>
    internal const double MaxShapeDifference = 0.05;

    /// <summary>Pictures sent to the engine in one call (cancelling waits at most for one batch).</summary>
    private const int PictureBatch = 48;

    /// <summary>Most pictures compared in one scan (every pair is compared).</summary>
    public const int MaxSimilarPictures = 60_000;

    /// <summary>Gets or sets how pictures are fingerprinted; null asks the engine (tests may replace it).</summary>
    internal Func<IReadOnlyList<string>, IReadOnlyList<PictureFingerprint>>? FingerprintPictures { get; set; }

    /// <inheritdoc />
    public async Task<DuplicateScanResult> ScanSimilarPicturesAsync(
        IEnumerable<string> paths,
        DuplicateScanOptions options,
        IProgress<DuplicateScanProgress>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ValidateOptions(options);
        var sw = Stopwatch.StartNew();
        var result = new DuplicateScanResult();

        // Only pictures: the types asked for that are pictures, or every picture type.
        var types = options.IncludeExtensions is { Count: > 0 } asked
            ? asked.Where(PictureExtensions.Contains).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : PictureExtensions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pictureOptions = new DuplicateScanOptions
        {
            MinFileSize = options.MinFileSize,
            MaxFileSize = options.MaxFileSize,
            IncludeHiddenFiles = options.IncludeHiddenFiles,
            IncludeSystemFiles = options.IncludeSystemFiles,
            ScanSubfolders = options.ScanSubfolders,
            IncludeExtensions = types,
            ExcludeExtensions = options.ExcludeExtensions,
            ExcludePaths = options.ExcludePaths,
        };

        progress?.Report(new DuplicateScanProgress { Phase = "Listing pictures" });
        var files = new List<FileInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        _onlineOnly = 0;
        foreach (var path in paths)
        {
            ct.ThrowIfCancellationRequested();
            string root;
            try
            {
                root = ValidatePath(path);
            }
            catch (ArgumentException ex)
            {
                _logService.Log(LogLevel.Warning, $"Similar pictures: skipping {path}: {ex.Message}");
                continue;
            }

            CollectFiles(root, files, pictureOptions, seen);
        }

        files = files.Where(f => f.Length >= options.MinFileSize && f.Length <= options.MaxFileSize).ToList();
        NoteOnlineOnly(result);
        if (files.Count > MaxSimilarPictures)
        {
            result.Notes.Add($"Only the first {MaxSimilarPictures:N0} of {files.Count:N0} pictures were compared; choose fewer folders to compare the rest.");
            files = files.Take(MaxSimilarPictures).ToList();
        }

        result.TotalFilesScanned = files.Count;
        result.TotalBytesScanned = files.Sum(f => f.Length);

        // Fingerprints, a batch at a time (the engine reads a batch in parallel).
        var pictures = new List<(FileInfo File, PictureFingerprint Print)>(files.Count);
        var unreadable = 0;
        for (var start = 0; start < files.Count; start += PictureBatch)
        {
            ct.ThrowIfCancellationRequested();
            var batch = files.Skip(start).Take(PictureBatch).ToList();
            progress?.Report(new DuplicateScanProgress
            {
                Phase = "Reading pictures",
                FilesProcessed = start,
                TotalFiles = files.Count,
                CurrentFile = batch[0].Name,
            });
            var prints = await Task.Run(() => Fingerprint(batch.Select(f => f.FullName).ToList()), ct).ConfigureAwait(false);
            for (var i = 0; i < batch.Count; i++)
            {
                if (i < prints.Count && prints[i].Error == null && prints[i].Width > 0 && prints[i].Height > 0)
                {
                    pictures.Add((batch[i], prints[i]));
                }
                else
                {
                    unreadable++;
                }
            }
        }

        if (unreadable > 0)
        {
            result.Notes.Add($"{unreadable:N0} picture(s) could not be read by Windows and were left out.");
        }

        progress?.Report(new DuplicateScanProgress { Phase = "Comparing pictures", FilesProcessed = files.Count, TotalFiles = files.Count });
        var groups = GroupSimilar(pictures.Select(p => p.Print).ToList(), ct);
        foreach (var members in groups)
        {
            var entries = members
                .Select(i => pictures[i])
                .OrderByDescending(p => (long)p.Print.Width * p.Print.Height)
                .ThenByDescending(p => p.File.Length)
                .ThenBy(p => p.File.FullName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var group = new DuplicateFileGroup
            {
                IsSimilarPictures = true,
                Hash = "similar-" + entries[0].Print.PHash.ToString("x16", CultureInfo.InvariantCulture),
                FileSize = entries.Max(e => e.File.Length),
            };
            foreach (var (file, print) in entries)
            {
                group.Files.Add(new DuplicateFileEntry
                {
                    Path = ExactPath.Normal(file.FullName),
                    Name = file.Name,
                    Directory = file.DirectoryName ?? string.Empty,
                    ModifiedTime = file.LastWriteTime,
                    CreatedTime = file.CreationTime,
                    Size = file.Length,
                    Width = print.Width,
                    Height = print.Height,
                    IsOriginal = group.Files.Count == 0,
                });
            }

            result.Groups.Add(group);
            result.DuplicateCount += group.Files.Count - 1;
            result.WastedBytes += group.Files.Skip(1).Sum(f => f.Size);
        }

        result.Groups = result.Groups.OrderByDescending(g => g.Files.Skip(1).Sum(f => f.Size)).ToList();
        result.ScanDuration = sw.Elapsed;
        _logService.Log(LogLevel.Info, $"Similar pictures: {pictures.Count} picture(s) read, {result.Groups.Count} group(s) in {sw.Elapsed.TotalSeconds:0.0}s");
        return result;
    }

    /// <summary>Whether two fingerprints are of the same picture (same shape, few differing bits in both hashes).</summary>
    internal static bool LookAlike(PictureFingerprint a, PictureFingerprint b)
    {
        double ra = (double)a.Width / a.Height, rb = (double)b.Width / b.Height;
        return Math.Abs(ra - rb) / Math.Max(ra, rb) <= MaxShapeDifference
            && BitOperations.PopCount(a.PHash ^ b.PHash) <= MaxPHashDistance
            && BitOperations.PopCount(a.DHash ^ b.DHash) <= MaxDHashDistance;
    }

    /// <summary>Groups of two or more pictures that look alike (a picture alike to any member joins its group).</summary>
    internal static List<List<int>> GroupSimilar(IReadOnlyList<PictureFingerprint> prints, CancellationToken ct = default)
    {
        var parent = Enumerable.Range(0, prints.Count).ToArray();
        int Find(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }

            return i;
        }

        for (var i = 0; i < prints.Count; i++)
        {
            if ((i & 255) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            for (var j = i + 1; j < prints.Count; j++)
            {
                if (LookAlike(prints[i], prints[j]))
                {
                    var (a, b) = (Find(i), Find(j));
                    if (a != b)
                    {
                        parent[b] = a;
                    }
                }
            }
        }

        return Enumerable.Range(0, prints.Count)
            .GroupBy(Find)
            .Where(g => g.Count() > 1)
            .Select(g => g.ToList())
            .ToList();
    }

    /// <summary>Deletes the marked pictures of a group of similar pictures (see <see cref="IDuplicateFinderService.DeleteMarkedAsync"/>).</summary>
    private void DeleteSimilar(DuplicateFileGroup group, List<DuplicateFileEntry> marked, bool useRecycleBin, DuplicateDeleteResult result, CancellationToken ct)
    {
        var keepers = group.Files.Where(f => !f.MarkedForDeletion && File.Exists(f.Path)).ToList();
        if (keepers.Count == 0)
        {
            result.SkippedCount += marked.Count;
            result.Errors.Add($"Skipped {marked.Count} picture(s) like '{group.Files[0].Name}': no picture of the group would be kept.");
            return;
        }

        var keeperIds = keepers.Select(k => FileIdentity.TryGet(k.Path)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in marked)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            try
            {
                var info = new FileInfo(file.Path);
                if (!info.Exists)
                {
                    result.SkippedCount++;
                    result.Errors.Add($"Skipped {file.Path}: it no longer exists.");
                    continue;
                }

                if (FileIdentity.TryGet(file.Path) is { } id && keeperIds.Contains(id))
                {
                    result.SkippedCount++;
                    result.Errors.Add($"Skipped {file.Path}: it is the same file as a picture being kept (hard link).");
                    continue;
                }

                if (info.Length != file.Size || info.LastWriteTime != file.ModifiedTime)
                {
                    result.SkippedCount++;
                    result.Errors.Add($"Skipped {file.Path}: it changed since the scan.");
                    continue;
                }

                if (useRecycleBin && !RecycleBinInfo.Available(file.Path))
                {
                    result.SkippedCount++;
                    result.Errors.Add($"Skipped {file.Path}: {RecycleBinInfo.NoRecycleBinMessage}.");
                    continue;
                }

                if (useRecycleBin)
                {
                    Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                        file.Path,
                        Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                        Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                }
                else
                {
                    File.Delete(file.Path);
                }

                result.DeletedCount++;
                result.BytesRecovered += info.Length;
                result.DeletedPaths.Add(file.Path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result.FailedCount++;
                result.Errors.Add($"Failed to delete {file.Path}: {ex.Message}");
            }
        }
    }

    private IReadOnlyList<PictureFingerprint> Fingerprint(IReadOnlyList<string> paths) =>
        (FingerprintPictures ?? PictureFingerprints.FromEngine)(paths);
}

/// <summary>A picture's fingerprints from the engine, or why it could not be read.</summary>
internal sealed record PictureFingerprint(string Path, int Width, int Height, ulong DHash, ulong PHash, string? Error = null);

/// <summary>Calls the engine's <c>nexus_picture_hashes</c>.</summary>
internal static class PictureFingerprints
{
    public static IReadOnlyList<PictureFingerprint> FromEngine(IReadOnlyList<string> paths)
    {
        string reply;
        try
        {
            reply = Call(Native.nexus_picture_hashes(JsonSerializer.Serialize(new { paths })));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new InvalidOperationException("The search engine (nexus_core.dll) is not available, so pictures cannot be compared.", ex);
        }

        using var doc = JsonDocument.Parse(reply);
        var root = doc.RootElement;
        if (!root.TryGetProperty("ok", out var ok) || !ok.GetBoolean())
        {
            throw new InvalidOperationException(root.TryGetProperty("error", out var e) ? e.GetString() : "The search engine could not read the pictures.");
        }

        var list = new List<PictureFingerprint>(paths.Count);
        foreach (var p in root.GetProperty("pictures").EnumerateArray())
        {
            var path = p.GetProperty("path").GetString() ?? string.Empty;
            if (p.TryGetProperty("error", out var error))
            {
                list.Add(new PictureFingerprint(path, 0, 0, 0, 0, error.GetString() ?? "unreadable"));
                continue;
            }

            list.Add(new PictureFingerprint(
                path,
                p.GetProperty("width").GetInt32(),
                p.GetProperty("height").GetInt32(),
                ulong.Parse(p.GetProperty("dhash").GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                ulong.Parse(p.GetProperty("phash").GetString()!, NumberStyles.HexNumber, CultureInfo.InvariantCulture)));
        }

        return list;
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

    private static class Native
    {
        private const string Dll = "nexus_core";

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_picture_hashes([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_free_string(IntPtr text);
    }
}
