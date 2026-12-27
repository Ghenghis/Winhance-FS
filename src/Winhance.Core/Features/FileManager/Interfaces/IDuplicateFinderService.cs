using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces
{
    /// <summary>
    /// High-performance duplicate file finder using Rust xxHash3 + SHA-256.
    /// Multi-stage detection: size → quick hash → full hash → byte comparison.
    /// </summary>
    public interface IDuplicateFinderService
    {
        /// <summary>
        /// Scan directories for duplicate files.
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        Task<DuplicateScanResult> ScanForDuplicatesAsync(
            IEnumerable<string> paths,
            DuplicateScanOptions options,
            IProgress<DuplicateScanProgress>? progress = null,
            CancellationToken ct = default);

        /// <summary>
        /// Finds duplicates on whole indexed drives (or only under <paramref name="folders"/>) without walking the disk:
        /// the search index gives every file's size, only files that share a size are read, first a sample of each
        /// and then, for matching samples, the whole file (streamed). Throws
        /// <see cref="InvalidOperationException"/> when there is no search index.
        /// </summary>
        Task<DuplicateScanResult> ScanIndexAsync(
            IReadOnlyList<string>? folders,
            DuplicateScanOptions options,
            IProgress<DuplicateScanProgress>? progress = null,
            CancellationToken ct = default);

        /// <summary>
        /// Plan D10: finds pictures that look the same although their bytes differ (resized, saved again at another
        /// quality or in another format). Every picture under <paramref name="paths"/> (JPEG, PNG, GIF, BMP, TIFF,
        /// WebP, HEIC, ...; <see cref="DuplicateScanOptions.IncludeExtensions"/> narrows them) is decoded by Windows
        /// and fingerprinted (perceptual hashes); pictures whose fingerprints differ in only a few bits and whose
        /// shapes match form one group (<see cref="DuplicateFileGroup.IsSimilarPictures"/>). Each entry carries its own
        /// <see cref="DuplicateFileEntry.Size"/>, <see cref="DuplicateFileEntry.Width"/> and
        /// <see cref="DuplicateFileEntry.Height"/>; the largest picture comes first and is marked
        /// <see cref="DuplicateFileEntry.IsOriginal"/> (the suggested one to keep).
        /// </summary>
        Task<DuplicateScanResult> ScanSimilarPicturesAsync(
            IEnumerable<string> paths,
            DuplicateScanOptions options,
            IProgress<DuplicateScanProgress>? progress = null,
            CancellationToken ct = default);

        /// <summary>
        /// Verify if two files are identical (byte-level comparison).
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        Task<bool> AreFilesIdenticalAsync(string path1, string path2, CancellationToken ct = default);

        /// <summary>
        /// Get file hash (quick xxHash3 or full SHA-256).
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        Task<string> GetFileHashAsync(string path, HashType type = HashType.Quick, CancellationToken ct = default);

        /// <summary>
        /// Find files similar to a given file.
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        Task<IEnumerable<SimilarFile>> FindSimilarFilesAsync(
            string sourcePath,
            IEnumerable<string> searchPaths, SimilarityOptions options, CancellationToken ct = default);

        /// <summary>
        /// Delete the files marked <see cref="DuplicateFileEntry.MarkedForDeletion"/>. Each group always keeps at least
        /// one unmarked copy; every marked file is re-checked (exists, same size and SHA-256 as the kept copy, not a
        /// hard link to it) right before it is deleted, and skipped otherwise. In a group of similar pictures
        /// (<see cref="DuplicateFileGroup.IsSimilarPictures"/>) the copies differ by design, so a marked picture is
        /// instead re-checked to be unchanged since the scan (same size and modified time) and not a hard link to a
        /// kept one, and a kept picture must still exist.
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        Task<DuplicateDeleteResult> DeleteMarkedAsync(
            IEnumerable<DuplicateFileGroup> groups,
            bool useRecycleBin = true,
            CancellationToken ct = default);

        /// <summary>
        /// Delete duplicates keeping specified strategy.
        /// </summary>
        /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
        Task<DuplicateDeleteResult> DeleteDuplicatesAsync(
            IEnumerable<DuplicateFileGroup> groups,
            DuplicateKeepStrategy strategy,
            bool useRecycleBin = true,
            CancellationToken ct = default);
    }

    public class DuplicateScanOptions
    {
        public long MinFileSize { get; set; } = 1; // 1 byte minimum

        public long MaxFileSize { get; set; } = long.MaxValue;

        public bool IncludeHiddenFiles { get; set; } = false;

        public bool IncludeSystemFiles { get; set; } = false;

        public bool ScanSubfolders { get; set; } = true;

        public HashSet<string>? IncludeExtensions { get; set; } // null = all

        public HashSet<string>? ExcludeExtensions { get; set; }

        public HashSet<string>? ExcludePaths { get; set; }

        public bool VerifyWithFullHash { get; set; } = true;

        public bool VerifyWithByteComparison { get; set; } = false;

        public int MaxParallelism { get; set; } = Environment.ProcessorCount;
    }

    public class DuplicateScanResult
    {
        public List<DuplicateFileGroup> Groups { get; set; } = new();

        /// <summary>Gets what the scan could not cover (for example limits of an index scan), for the user.</summary>
        public List<string> Notes { get; } = new();

        public long TotalFilesScanned { get; set; }

        public long TotalBytesScanned { get; set; }

        public long DuplicateCount { get; set; }

        public long WastedBytes { get; set; }

        public TimeSpan ScanDuration { get; set; }

        public string FormattedWastedSpace => FormatBytes(WastedBytes);

        private static string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }

            return $"{size:0.##} {sizes[order]}";
        }
    }

    public class DuplicateFileGroup
    {
        public string Hash { get; set; } = string.Empty;

        /// <summary>Gets or sets whether this is a group of similar pictures (plan D10), not of identical files: the
        /// files differ, each has its own <see cref="DuplicateFileEntry.Size"/>, and <see cref="FileSize"/> is the
        /// largest of them.</summary>
        public bool IsSimilarPictures { get; set; }

        public long FileSize { get; set; }

        public List<DuplicateFileEntry> Files { get; set; } = new();

        public int Count => Files.Count;

        public long WastedBytes => FileSize * (Count - 1);

        public string FormattedSize => FormatBytes(FileSize);

        public string FormattedWasted => FormatBytes(WastedBytes);

        private static string FormatBytes(long bytes)
        {
            string[] sizes = { "B", "KB", "MB", "GB", "TB" };
            int order = 0;
            double size = bytes;
            while (size >= 1024 && order < sizes.Length - 1)
            {
                order++;
                size /= 1024;
            }

            return $"{size:0.##} {sizes[order]}";
        }
    }

    public class DuplicateFileEntry
    {
        public string Path { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public string Directory { get; set; } = string.Empty;

        public DateTime ModifiedTime { get; set; }

        public DateTime CreatedTime { get; set; }

        /// <summary>Gets or sets the file's size in bytes when it was scanned (set for similar pictures).</summary>
        public long Size { get; set; }

        /// <summary>Gets or sets the picture's width in pixels as shown (similar pictures only; 0 otherwise).</summary>
        public int Width { get; set; }

        /// <summary>Gets or sets the picture's height in pixels as shown (similar pictures only; 0 otherwise).</summary>
        public int Height { get; set; }

        public bool IsSelected { get; set; }

        public bool IsOriginal { get; set; }

        /// <summary>Set by the user or a keep rule; <see cref="IDuplicateFinderService.DeleteMarkedAsync"/> deletes these.</summary>
        public bool MarkedForDeletion { get; set; }
    }

    public class DuplicateScanProgress
    {
        public string Phase { get; set; } = string.Empty; // Scanning, Hashing, Verifying

        public long FilesProcessed { get; set; }

        public long TotalFiles { get; set; }

        public long BytesProcessed { get; set; }

        public string CurrentFile { get; set; } = string.Empty;

        public int DuplicateGroupsFound { get; set; }

        /// <summary>Gets or sets the bytes to read in all, when known: then the percentage counts bytes, not files.</summary>
        public long TotalBytes { get; set; }

        public double PercentComplete => TotalBytes > 0 ? System.Math.Clamp((double)BytesProcessed / TotalBytes * 100, 0, 100) : TotalFiles > 0 ? (double)FilesProcessed / TotalFiles * 100 : 0;
    }

    public enum HashType
    {
        Quick,  // xxHash3 - very fast
        Full,   // SHA-256 - cryptographic
        Both,    // Quick first, then full for verification,
    }

    public class SimilarFile
    {
        public string Path { get; set; } = string.Empty;

        public double SimilarityPercent { get; set; }

        public SimilarityType Type { get; set; }
    }

    public enum SimilarityType
    {
        Identical,
        SameSize,
        SameName,
        SimilarName,
        SameExtension,
    }

    public class SimilarityOptions
    {
        public bool MatchBySize { get; set; } = true;

        public bool MatchByName { get; set; } = true;

        public bool FuzzyNameMatch { get; set; } = true;

        public double MinSimilarityPercent { get; set; } = 80;
    }

    public enum DuplicateKeepStrategy
    {
        KeepFirst,
        KeepLast,
        KeepOldest,
        KeepNewest,
        KeepShortestPath,
        KeepLongestPath,
        KeepInFolder,
        KeepSelected,

        /// <summary>Plan D10: keep the picture with the most pixels (then the largest file); the suggestion for
        /// similar pictures.</summary>
        KeepLargestPicture,
    }

    public class DuplicateDeleteResult
    {
        public int DeletedCount { get; set; }

        public long BytesRecovered { get; set; }

        public int FailedCount { get; set; }

        /// <summary>Marked files left alone by the safety checks (changed since the scan, gone, hard link, no copy kept).</summary>
        public int SkippedCount { get; set; }

        public List<string> DeletedPaths { get; set; } = new();

        public List<string> Errors { get; set; } = new();
    }
}
