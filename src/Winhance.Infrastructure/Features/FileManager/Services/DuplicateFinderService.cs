using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.FileManager.Services
{
    /// <summary>
    /// High-performance duplicate file finder.
    /// Uses multi-stage detection: size → quick hash → full hash → byte comparison.
    /// </summary>
    public partial class DuplicateFinderService : IDuplicateFinderService
    {
        private readonly ILogService _logService;
        private const int QuickSample = 64 * 1024;

        private readonly INexusIndexerService? _nexusIndexer;
        private readonly FileHashMemory? _memory;

        /// <summary>Most same-size groups read from the index in one scan.</summary>
        public const int MaxIndexGroups = 5000;

        /// <summary>Most files of one size taken from the index (more than this are rarely all duplicates).</summary>
        public const int MaxIndexPathsPerGroup = 500;

        public DuplicateFinderService(ILogService logService, INexusIndexerService? nexusIndexer = null, FileHashMemory? memory = null)
        {
            _logService = logService ?? throw new ArgumentNullException(nameof(logService));
            _nexusIndexer = nexusIndexer;
            _memory = memory;
        }

        /// <inheritdoc />
        public async Task<DuplicateScanResult> ScanIndexAsync(
            IReadOnlyList<string>? folders,
            DuplicateScanOptions options,
            IProgress<DuplicateScanProgress>? progress = null,
            CancellationToken ct = default)
        {
            ValidateOptions(options);
            if (_nexusIndexer is not { IsAvailable: true })
            {
                throw new InvalidOperationException(_nexusIndexer?.UnavailableReason ?? "The search engine is not available.");
            }

            if (!_nexusIndexer.HasIndex)
            {
                await _nexusIndexer.LoadSavedIndexAsync(ct);
            }

            if (!_nexusIndexer.HasIndex)
            {
                throw new InvalidOperationException("There is no search index yet: build it first (File Manager → Search → Build Index).");
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var roots = (folders ?? Array.Empty<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f))
                .Select(f => Path.GetFullPath(f).TrimEnd('\\'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            // Without subfolders only files directly in a listed folder count.
            bool InRoots(string path) => roots.Count == 0 ||
                (options.ScanSubfolders
                    ? roots.Any(r => path.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase))
                    : roots.Any(r => string.Equals(Path.GetDirectoryName(path)?.TrimEnd('\\'), r, StringComparison.OrdinalIgnoreCase)));

            // The index looks only in the listed folders (all of them together, so pairs across them count).
            progress?.Report(new DuplicateScanProgress { Phase = "Reading file sizes from the search index" });
            var report = await _nexusIndexer.GetSizeGroupsAsync(roots, options.MinFileSize, MaxIndexGroups, MaxIndexPathsPerGroup, ct);
            var folder = roots.Count == 0 ? null : string.Join(", ", roots);

            // The index can be older than the disk: keep only files that still exist with that size, are not links,
            // and pass the options' filters.
            var sizeGroups = new List<List<FileInfo>>();
            long files = 0;
            _onlineOnly = 0;
            foreach (var group in report.Groups)
            {
                ct.ThrowIfCancellationRequested();
                if (group.Size > options.MaxFileSize)
                {
                    continue;
                }

                var current = new List<FileInfo>();
                foreach (var path in group.Paths)
                {
                    try
                    {
                        var file = new FileInfo(ExactPath.For(path));
                        if (file.Exists && ExactPath.IsOnlineOnly(file.Attributes))
                        {
                            _onlineOnly++;
                        }
                        else if (InRoots(ExactPath.Normal(file.FullName)) && file.Exists && file.Length == group.Size && Accepts(file, options))
                        {
                            current.Add(file);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        // Unreadable: not a candidate.
                    }
                }

                files += current.Count;
                if (current.Count > 1)
                {
                    sizeGroups.Add(current);
                }
            }

            var result = new DuplicateScanResult
            {
                TotalFilesScanned = files,
                TotalBytesScanned = sizeGroups.Sum(g => g.Sum(f => f.Length)),
            };

            // Say what the scan did not cover, instead of presenting a partial result as complete.
            if (report.Missing.Count > 0)
            {
                result.Notes.Add($"Not in the search index, so not searched: {string.Join(", ", report.Missing)}. Rebuild the index with these folders, or untick \"Use the search index\".");
            }

            if (report.TotalGroups > report.Groups.Count)
            {
                result.Notes.Add($"Only the {report.Groups.Count:N0} of {report.TotalGroups:N0} sizes that could waste the most space were checked; raise the minimum size or list fewer folders to check the rest.");
            }

            var capped = report.Groups.Count(g => g.Count > g.Paths.Count);
            if (capped > 0)
            {
                result.Notes.Add($"{capped:N0} size(s) are shared by more than {MaxIndexPathsPerGroup:N0} files; only the first {MaxIndexPathsPerGroup:N0} of each were compared.");
            }

            if (!report.Complete)
            {
                result.Notes.Add("Some file sizes are not in the search index (it was built without administrator rights), so those files were not compared.");
            }

            NoteOnlineOnly(result);

            await HashSizeGroupsAsync(sizeGroups, options, progress, result, ct);
            sw.Stop();
            result.ScanDuration = sw.Elapsed;
            _logService.Log(
                LogLevel.Info,
                $"Index duplicate scan of {folder ?? "all indexed drives"}: {report.TotalGroups} same-size groups in the index, {result.Groups.Count} duplicate groups, {result.FormattedWastedSpace} wasted");
            return result;
        }

        /// <summary>The same filters a folder scan applies (hidden, system, links, extensions, excluded paths).</summary>
        /// <summary>Online-only (cloud) files left out of the current scan: reading them would download them.</summary>
        private int _onlineOnly;

        private void NoteOnlineOnly(DuplicateScanResult result)
        {
            if (_onlineOnly > 0)
            {
                result.Notes.Add($"{_onlineOnly:N0} online-only (cloud) file(s) were left out: comparing them would download them first. Make them available offline to include them.");
            }
        }

        private static bool Accepts(FileInfo file, DuplicateScanOptions options)
        {
            var attributes = file.Attributes;
            if (ExactPath.IsOnlineOnly(attributes))
            {
                return false; // counted by the caller
            }

            if (attributes.HasFlag(FileAttributes.ReparsePoint) ||
                (!options.IncludeHiddenFiles && attributes.HasFlag(FileAttributes.Hidden)) ||
                (!options.IncludeSystemFiles && attributes.HasFlag(FileAttributes.System)))
            {
                return false;
            }

            var extension = file.Extension.TrimStart('.').ToLowerInvariant(); // as a folder scan compares them
            if ((options.IncludeExtensions != null && !options.IncludeExtensions.Contains(extension)) ||
                (options.ExcludeExtensions != null && options.ExcludeExtensions.Contains(extension)))
            {
                return false;
            }

            return options.ExcludePaths == null ||
                   !options.ExcludePaths.Any(p => file.FullName.StartsWith(p.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) ||
                                                  string.Equals(file.FullName, p, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>
        /// Validates a path for safe file operations.
        /// </summary>
        private string ValidatePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                throw new ArgumentException("Path cannot be null or empty", nameof(path));
            }

            // Normalize the path
            var fullPath = Path.GetFullPath(path);

            // Check for path traversal (a ".." part; "report..pdf" is an ordinary name, often a download)
            if (path.Split('\\', '/').Any(part => part == ".."))
            {
                throw new ArgumentException("Path traversal patterns are not allowed", nameof(path));
            }

            return fullPath;
        }

        /// <summary>
        /// Validates options to prevent resource exhaustion attacks.
        /// </summary>
        private void ValidateOptions(DuplicateScanOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            // Prevent scanning extremely small files which could cause memory issues
            if (options.MinFileSize < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MinFileSize cannot be negative");
            }

            // Prevent unreasonably large max file size that could cause integer overflow
            if (options.MaxFileSize < options.MinFileSize)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MaxFileSize must be >= MinFileSize");
            }
        }

        public async Task<DuplicateScanResult> ScanForDuplicatesAsync(
            IEnumerable<string> paths,
            DuplicateScanOptions options,
            IProgress<DuplicateScanProgress>? progress = null,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(paths);
            ValidateOptions(options);

            var result = new DuplicateScanResult();
            var sw = System.Diagnostics.Stopwatch.StartNew();

            // Validate and collect paths
            var validatedPaths = new List<string>();
            foreach (var path in paths)
            {
                try
                {
                    validatedPaths.Add(ValidatePath(path));
                }
                catch (ArgumentException ex)
                {
                    _logService.Log(LogLevel.Warning, $"Skipping invalid path: {path} - {ex.Message}");
                }
            }

            if (validatedPaths.Count == 0)
            {
                _logService.Log(LogLevel.Warning, "No valid paths provided for duplicate scan");
                return result;
            }

            // Phase 1: Collect all files
            progress?.Report(new DuplicateScanProgress { Phase = "Scanning directories" });
            var allFiles = new List<FileInfo>();
            _onlineOnly = 0;
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // overlapping roots list a file once

            foreach (var path in validatedPaths)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                CollectFiles(path, allFiles, options, seenPaths);
            }

            result.TotalFilesScanned = allFiles.Count;
            result.TotalBytesScanned = allFiles.Sum(f => f.Length);
            NoteOnlineOnly(result);

            // Phase 2: Group by size (quick filter)
            progress?.Report(new DuplicateScanProgress { Phase = "Grouping by size", TotalFiles = allFiles.Count });
            var sizeGroups = allFiles
                .Where(f => f.Length >= options.MinFileSize && f.Length <= options.MaxFileSize)
                .GroupBy(f => f.Length)
                .Where(g => g.Count() > 1)
                .ToList();

            await HashSizeGroupsAsync(sizeGroups.Select(g => g.ToList()).ToList(), options, progress, result, ct);

            sw.Stop();
            result.ScanDuration = sw.Elapsed;

            _logService.Log(
                LogLevel.Info,
                $"Duplicate scan complete: {result.Groups.Count} groups, {result.DuplicateCount} duplicates, {result.FormattedWastedSpace} wasted");

            return result;
        }

        /// <summary>Hashes each same-size group (sample first, then full) and fills the result's groups and totals.</summary>
        private async Task HashSizeGroupsAsync(List<List<FileInfo>> sizeGroups, DuplicateScanOptions options, IProgress<DuplicateScanProgress>? progress, DuplicateScanResult result, CancellationToken ct)
        {
            var filesToHash = sizeGroups.Sum(g => g.Count);

            // The bar counts bytes: a sample of every file, and all of a file whose sample has a match. Files that need no
            // second look are ticked off with their whole size, so the bar only ever moves on and ends at 100.
            long SampleOf(FileInfo f) => Math.Min(f.Length, QuickSample * 2);
            var bytesToRead = sizeGroups.Sum(g => g.Sum(f => SampleOf(f) + (options.VerifyWithFullHash ? f.Length : 0)));
            long bytesDone = 0;
            var unchanged = 0;

            // Sample hash per size group, then a full (streamed) hash for matching samples.
            var duplicateGroups = new ConcurrentBag<DuplicateFileGroup>();
            long filesProcessed = 0;
            var lastReport = 0L;
            void Tell(string phase, string file, bool always)
            {
                if (progress == null || (!always && System.Diagnostics.Stopwatch.GetElapsedTime(lastReport).TotalMilliseconds < 100))
                {
                    return;
                }

                lastReport = System.Diagnostics.Stopwatch.GetTimestamp();
                progress.Report(new DuplicateScanProgress
                {
                    Phase = phase,
                    FilesProcessed = filesProcessed,
                    TotalFiles = filesToHash,
                    BytesProcessed = bytesDone,
                    TotalBytes = bytesToRead,
                    CurrentFile = file,
                    DuplicateGroupsFound = duplicateGroups.Count,
                });
            }

            foreach (var sizeGroup in sizeGroups)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var hashGroups = new Dictionary<string, List<FileInfo>>();

                foreach (var file in sizeGroup)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    filesProcessed++;
                    Tell("Hashing files", file.Name, filesProcessed == 1 || filesProcessed == filesToHash);

                    try
                    {
                        var (hash, known) = await RememberedAsync(file.FullName, false, null, ct);
                        unchanged += known ? 1 : 0;
                        if (!hashGroups.ContainsKey(hash))
                        {
                            hashGroups[hash] = new List<FileInfo>();
                        }

                        hashGroups[hash].Add(file);
                    }
                    catch (Exception ex)
                    {
                        _logService.Log(LogLevel.Warning, $"Failed to hash {file.FullName}: {ex.Message}");
                    }

                    bytesDone += SampleOf(file);
                }

                if (options.VerifyWithFullHash)
                {
                    bytesDone += sizeGroup.Sum(f => f.Length) - hashGroups.Values.Where(g => g.Count > 1).Sum(g => g.Sum(f => f.Length));
                }

                // Create duplicate groups from hash matches
                foreach (var hashGroup in hashGroups.Where(g => g.Value.Count > 1))
                {
                    // Optionally verify with full hash
                    if (options.VerifyWithFullHash)
                    {
                        var verifiedGroups = await VerifyWithFullHashAsync(
                            hashGroup.Value,
                            (file, read) =>
                            {
                                bytesDone += read;
                                Tell("Comparing whole files", file.Name, false);
                            },
                            ct);
                        foreach (var vg in verifiedGroups)
                        {
                            duplicateGroups.Add(vg);
                        }
                    }
                    else
                    {
                        var group = CreateDuplicateGroup(hashGroup.Key, hashGroup.Value);
                        if (group != null)
                        {
                            duplicateGroups.Add(group);
                        }
                    }
                }
            }

            result.Groups = duplicateGroups.OrderByDescending(g => g.WastedBytes).ThenBy(g => g.Files[0].Path, StringComparer.OrdinalIgnoreCase).ToList();
            result.DuplicateCount = result.Groups.Sum(g => g.Count - 1);
            result.WastedBytes = result.Groups.Sum(g => g.WastedBytes);
            if (unchanged > 0)
            {
                result.Notes.Add($"{unchanged:N0} of {filesProcessed:N0} files had not changed since they were last read, so they were not read again.");
            }

            _memory?.Save();
        }

        /// <summary>The hash of a file: the remembered one when nothing about the file changed, else read now.</summary>
        private async Task<(string Hash, bool Known)> RememberedAsync(string path, bool full, Action<long>? read, CancellationToken ct)
        {
            if (_memory == null)
            {
                return (full ? await ComputeFullHashAsync(path, ct, read) : await ComputeQuickHashAsync(path, ct), false);
            }

            var before = StampOf(path);
            if (before is { } stamp && _memory.Find(stamp, full) is { } known)
            {
                read?.Invoke(stamp.Size);
                return (known, true);
            }

            var hash = full ? await ComputeFullHashAsync(path, ct, read) : await ComputeQuickHashAsync(path, ct);

            // Remembered only when nobody wrote to it in the meantime.
            if (before is { } same && StampOf(path) == same)
            {
                _memory.Keep(same, full, hash);
            }

            return (hash, false);
        }

        private static FileHashMemory.Stamp? StampOf(string path)
        {
            using var handle = File.OpenHandle(ExactPath.For(path), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FileHashMemory.Of(handle);
        }

        private void CollectFiles(string path, List<FileInfo> files, DuplicateScanOptions options, HashSet<string> seenPaths)
        {
            try
            {
                if (File.Exists(path))
                {
                    var fi = new FileInfo(path);
                    if (ShouldIncludeFile(fi, options) && seenPaths.Add(fi.FullName))
                    {
                        files.Add(fi);
                    }

                    return;
                }

                if (!Directory.Exists(path))
                {
                    return;
                }

                // Never follow junctions or symbolic links: reaching the same file by two routes would make it look
                // like its own duplicate, and "deleting the duplicate" would delete the only copy. Inaccessible
                // folders are skipped instead of aborting the whole scan.
                var skip = FileAttributes.ReparsePoint;
                if (!options.IncludeHiddenFiles)
                {
                    skip |= FileAttributes.Hidden;
                }

                if (!options.IncludeSystemFiles)
                {
                    skip |= FileAttributes.System;
                }

                var enumeration = new EnumerationOptions
                {
                    RecurseSubdirectories = options.ScanSubfolders,
                    IgnoreInaccessible = true,
                    AttributesToSkip = skip,
                    ReturnSpecialDirectories = false,
                };

                // FileInfo from the listing keeps names ending in a dot or a space (new FileInfo(path) would strip them).
                foreach (var fi in new DirectoryInfo(path).EnumerateFiles("*", enumeration))
                {
                    try
                    {
                        if (options.ExcludePaths?.Any(ep => fi.FullName.StartsWith(ep, StringComparison.OrdinalIgnoreCase)) == true)
                        {
                            continue;
                        }

                        if (ShouldIncludeFile(fi, options) && seenPaths.Add(fi.FullName))
                        {
                            files.Add(fi);
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Skip inaccessible file: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                _logService.Log(LogLevel.Warning, $"Error scanning {path}: {ex.Message}");
            }
        }

        private bool ShouldIncludeFile(FileInfo fi, DuplicateScanOptions options)
        {
            if (ExactPath.IsOnlineOnly(fi.Attributes))
            {
                _onlineOnly++;
                return false;
            }

            if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                return false; // symbolic links point at another file; that file is scanned on its own
            }

            if (fi.Length < options.MinFileSize || fi.Length > options.MaxFileSize)
            {
                return false;
            }

            if (!options.IncludeHiddenFiles && fi.Attributes.HasFlag(FileAttributes.Hidden))
            {
                return false;
            }

            if (!options.IncludeSystemFiles && fi.Attributes.HasFlag(FileAttributes.System))
            {
                return false;
            }

            var ext = fi.Extension.TrimStart('.').ToLowerInvariant();
            if (options.IncludeExtensions != null && !options.IncludeExtensions.Contains(ext))
            {
                return false;
            }

            if (options.ExcludeExtensions?.Contains(ext) == true)
            {
                return false;
            }

            return true;
        }

        private async Task<string> ComputeQuickHashAsync(string path, CancellationToken ct)
        {
            // Use xxHash-style quick hash (read first/last 64KB + size)
            const int sampleSize = QuickSample;
            var fileInfo = new FileInfo(ExactPath.For(path));

            using var md5 = MD5.Create();
            await using var stream = ReadPace.Open(ExactPath.For(path), FileShare.Read, 4096, FileOptions.Asynchronous);

            var buffer = new byte[(sampleSize * 2) + 8];
            var pos = 0;

            // Add file size
            BitConverter.GetBytes(fileInfo.Length).CopyTo(buffer, pos);
            pos += 8;

            // Read first chunk
            var firstRead = await stream.ReadAsync(buffer.AsMemory(pos, (int)Math.Min(sampleSize, fileInfo.Length)), ct);
            pos += firstRead;

            // Read last chunk if file is large enough
            if (fileInfo.Length > sampleSize * 2)
            {
                stream.Seek(-sampleSize, SeekOrigin.End);
                var lastRead = await stream.ReadAsync(buffer.AsMemory(pos, sampleSize), ct);
                pos += lastRead;
            }

            var hash = md5.ComputeHash(buffer, 0, pos);
            return BitConverter.ToString(hash).Replace("-", string.Empty, StringComparison.Ordinal);
        }

        private async Task<string> ComputeFullHashAsync(string path, CancellationToken ct, Action<long>? read = null)
        {
            using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var stream = ReadPace.Open(ExactPath.For(path), FileShare.Read, 81920, FileOptions.Asynchronous);
            var buffer = new byte[256 * 1024];
            int count;
            while ((count = await stream.ReadAsync(buffer, ct)) > 0)
            {
                sha256.AppendData(buffer, 0, count);
                read?.Invoke(count);
            }

            return BitConverter.ToString(sha256.GetHashAndReset()).Replace("-", string.Empty, StringComparison.Ordinal);
        }

        private async Task<List<DuplicateFileGroup>> VerifyWithFullHashAsync(List<FileInfo> files, Action<FileInfo, long> read, CancellationToken ct)
        {
            var fullHashGroups = new Dictionary<string, List<FileInfo>>();

            foreach (var file in files)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    var (fullHash, _) = await RememberedAsync(file.FullName, true, n => read(file, n), ct);
                    if (!fullHashGroups.ContainsKey(fullHash))
                    {
                        fullHashGroups[fullHash] = new List<FileInfo>();
                    }

                    fullHashGroups[fullHash].Add(file);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Skip file that can't be hashed: {ex.Message}");
                }
            }

            return fullHashGroups
                .Where(g => g.Value.Count > 1)
                .Select(g => CreateDuplicateGroup(g.Key, g.Value))
                .OfType<DuplicateFileGroup>()
                .ToList();
        }

        private static DuplicateFileGroup? CreateDuplicateGroup(string hash, List<FileInfo> files)
        {
            // Hard links are one file with several names: deleting a name frees nothing and is not a duplicate.
            files = files
                .GroupBy(f => FileIdentity.TryGet(ExactPath.For(f.FullName)) ?? f.FullName, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .ToList();
            if (files.Count < 2)
            {
                return null;
            }

            var group = new DuplicateFileGroup
            {
                Hash = hash,
                FileSize = files.First().Length,
            };

            var oldest = files.OrderBy(f => f.CreationTime).First();

            foreach (var file in files)
            {
                group.Files.Add(new DuplicateFileEntry
                {
                    Path = ExactPath.Normal(file.FullName),
                    Name = file.Name,
                    Directory = file.DirectoryName ?? string.Empty,
                    ModifiedTime = file.LastWriteTime,
                    CreatedTime = file.CreationTime,
                    IsOriginal = file.FullName == oldest.FullName,
                });
            }

            return group;
        }

        public async Task<bool> AreFilesIdenticalAsync(string path1, string path2, CancellationToken ct = default)
        {
            var validatedPath1 = ValidatePath(path1);
            var validatedPath2 = ValidatePath(path2);

            var fi1 = new FileInfo(validatedPath1);
            var fi2 = new FileInfo(validatedPath2);

            if (fi1.Length != fi2.Length)
            {
                return false;
            }

            const int bufferSize = 64 * 1024;
            var buffer1 = new byte[bufferSize];
            var buffer2 = new byte[bufferSize];

            await using var stream1 = new FileStream(ExactPath.For(path1), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, true);
            await using var stream2 = new FileStream(ExactPath.For(path2), FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize, true);

            while (true)
            {
                if (ct.IsCancellationRequested)
                {
                    return false;
                }

                // Fill the buffers: a read may return fewer bytes than asked without being at the end.
                var read1 = await stream1.ReadAtLeastAsync(buffer1, bufferSize, throwOnEndOfStream: false, ct);
                var read2 = await stream2.ReadAtLeastAsync(buffer2, bufferSize, throwOnEndOfStream: false, ct);

                if (read1 != read2)
                {
                    return false;
                }

                if (read1 == 0)
                {
                    return true;
                }

                if (!buffer1.AsSpan(0, read1).SequenceEqual(buffer2.AsSpan(0, read2)))
                {
                    return false;
                }
            }
        }

        public async Task<string> GetFileHashAsync(string path, HashType type = HashType.Quick, CancellationToken ct = default)
        {
            var validatedPath = ValidatePath(path);

            return type switch
            {
                HashType.Quick => await ComputeQuickHashAsync(validatedPath, ct),
                HashType.Full => await ComputeFullHashAsync(validatedPath, ct),
                HashType.Both => $"{await ComputeQuickHashAsync(validatedPath, ct)}:{await ComputeFullHashAsync(validatedPath, ct)}",
                _ => await ComputeQuickHashAsync(validatedPath, ct),
            };
        }

        public async Task<IEnumerable<SimilarFile>> FindSimilarFilesAsync(
            string sourcePath,
            IEnumerable<string> searchPaths, SimilarityOptions options, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(searchPaths);
            ArgumentNullException.ThrowIfNull(options);

            var validatedSourcePath = ValidatePath(sourcePath);
            var results = new List<SimilarFile>();
            var sourceInfo = new FileInfo(validatedSourcePath);
            var sourceName = Path.GetFileNameWithoutExtension(validatedSourcePath).ToLowerInvariant();

            // Validate search paths
            var validatedSearchPaths = new List<string>();
            foreach (var path in searchPaths)
            {
                try
                {
                    validatedSearchPaths.Add(ValidatePath(path));
                }
                catch (ArgumentException ex)
                {
                    _logService.Log(LogLevel.Warning, $"Skipping invalid search path: {path} - {ex.Message}");
                }
            }

            foreach (var searchPath in validatedSearchPaths)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var searchOption = SearchOption.AllDirectories;
                foreach (var file in Directory.EnumerateFiles(searchPath, "*", searchOption))
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    if (file.Equals(sourcePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        var fi = new FileInfo(file);
                        var similarity = 0.0;
                        var type = SimilarityType.SameExtension;

                        // Check size match
                        if (options.MatchBySize && fi.Length == sourceInfo.Length)
                        {
                            similarity = 100;
                            type = SimilarityType.SameSize;

                            // Verify if identical
                            if (await AreFilesIdenticalAsync(sourcePath, file, ct))
                            {
                                type = SimilarityType.Identical;
                            }
                        }

                        // Check name match
                        if (options.MatchByName)
                        {
                            var targetName = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();
                            if (targetName == sourceName)
                            {
                                similarity = Math.Max(similarity, 90);
                                type = type == SimilarityType.SameSize ? SimilarityType.Identical : SimilarityType.SameName;
                            }
                            else if (options.FuzzyNameMatch)
                            {
                                var nameSimilarity = CalculateStringSimilarity(sourceName, targetName) * 100;
                                if (nameSimilarity >= options.MinSimilarityPercent)
                                {
                                    similarity = Math.Max(similarity, nameSimilarity);
                                    if (type == SimilarityType.SameExtension)
                                    {
                                        type = SimilarityType.SimilarName;
                                    }
                                }
                            }
                        }

                        if (similarity >= options.MinSimilarityPercent)
                        {
                            results.Add(new SimilarFile
                            {
                                Path = file,
                                SimilarityPercent = similarity,
                                Type = type,
                            });
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"Skip inaccessible file: {ex.Message}");
                    }
                }
            }

            return results.OrderByDescending(r => r.SimilarityPercent);
        }

        private double CalculateStringSimilarity(string s1, string s2)
        {
            if (string.IsNullOrEmpty(s1) || string.IsNullOrEmpty(s2))
            {
                return 0;
            }

            var longer = s1.Length > s2.Length ? s1 : s2;
            var shorter = s1.Length > s2.Length ? s2 : s1;

            if (longer.Length == 0)
            {
                return 1.0;
            }

            return (longer.Length - LevenshteinDistance(longer, shorter)) / (double)longer.Length;
        }

        private int LevenshteinDistance(string s1, string s2)
        {
            var costs = new int[s2.Length + 1];
            for (int i = 0; i <= s1.Length; i++)
            {
                int lastValue = i;
                for (int j = 0; j <= s2.Length; j++)
                {
                    if (i == 0)
                    {
                        costs[j] = j;
                    }
                    else if (j > 0)
                    {
                        int newValue = costs[j - 1];
                        if (s1[i - 1] != s2[j - 1])
                        {
                            newValue = Math.Min(Math.Min(newValue, lastValue), costs[j]) + 1;
                        }

                        costs[j - 1] = lastValue;
                        lastValue = newValue;
                    }
                }

                if (i > 0)
                {
                    costs[s2.Length] = lastValue;
                }
            }

            return costs[s2.Length];
        }

        public Task<DuplicateDeleteResult> DeleteDuplicatesAsync(
            IEnumerable<DuplicateFileGroup> groups,
            DuplicateKeepStrategy strategy,
            bool useRecycleBin = true,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(groups);
            var list = groups.ToList();
            foreach (var group in list.Where(g => g.Files.Count > 1))
            {
                var toKeep = SelectFileToKeep(group, strategy);
                foreach (var file in group.Files)
                {
                    file.MarkedForDeletion = !string.Equals(file.Path, toKeep.Path, StringComparison.OrdinalIgnoreCase);
                }
            }

            return DeleteMarkedAsync(list, useRecycleBin, ct);
        }

        public async Task<DuplicateDeleteResult> DeleteMarkedAsync(
            IEnumerable<DuplicateFileGroup> groups,
            bool useRecycleBin = true,
            CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(groups);
            var result = new DuplicateDeleteResult();

            foreach (var group in groups)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                var marked = group.Files.Where(f => f.MarkedForDeletion).ToList();
                if (marked.Count == 0)
                {
                    continue;
                }

                if (group.IsSimilarPictures)
                {
                    DeleteSimilar(group, marked, useRecycleBin, result, ct);
                    continue;
                }

                // Every group must keep at least one copy that still exists and still has the same content.
                var keepers = group.Files.Where(f => !f.MarkedForDeletion && File.Exists(f.Path)).ToList();
                if (keepers.Count == 0)
                {
                    result.SkippedCount += marked.Count;
                    result.Errors.Add($"Skipped {marked.Count} file(s) of '{group.Files[0].Name}': no copy would be kept.");
                    continue;
                }

                var keeper = keepers[0];
                string keeperHash;
                long keeperLength;
                try
                {
                    keeperLength = new FileInfo(keeper.Path).Length;
                    keeperHash = await ComputeFullHashAsync(keeper.Path, ct);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    result.SkippedCount += marked.Count;
                    result.Errors.Add($"Skipped '{group.Files[0].Name}': the copy to keep can't be read ({ex.Message}).");
                    continue;
                }

                var keeperId = FileIdentity.TryGet(keeper.Path);

                foreach (var file in marked)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        if (!File.Exists(file.Path))
                        {
                            result.SkippedCount++;
                            result.Errors.Add($"Skipped {file.Path}: it no longer exists.");
                            continue;
                        }

                        // Re-verify at delete time: the file may have changed since the scan, or be the same file as
                        // the keeper under another name (hard link) - deleting that name would free nothing.
                        var id = FileIdentity.TryGet(file.Path);
                        if (id != null && string.Equals(id, keeperId, StringComparison.OrdinalIgnoreCase))
                        {
                            result.SkippedCount++;
                            result.Errors.Add($"Skipped {file.Path}: it is the same file as the copy being kept (hard link).");
                            continue;
                        }

                        var length = new FileInfo(file.Path).Length;
                        if (length != keeperLength || await ComputeFullHashAsync(file.Path, ct) != keeperHash)
                        {
                            result.SkippedCount++;
                            result.Errors.Add($"Skipped {file.Path}: its content no longer matches the copy being kept.");
                            continue;
                        }

                        if (useRecycleBin && !RecycleBinInfo.Available(file.Path))
                        {
                            // The shell would delete it for good there, without asking.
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
                        result.BytesRecovered += length;
                        result.DeletedPaths.Add(file.Path);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        result.FailedCount++;
                        result.Errors.Add($"Failed to delete {file.Path}: {ex.Message}");
                    }
                }
            }

            _logService.Log(
                LogLevel.Info,
                $"Deleted {result.DeletedCount} duplicates, recovered {FormatBytes(result.BytesRecovered)}, skipped {result.SkippedCount}, failed {result.FailedCount}");

            return result;
        }

        private DuplicateFileEntry SelectFileToKeep(DuplicateFileGroup group, DuplicateKeepStrategy strategy)
        {
            return strategy switch
            {
                DuplicateKeepStrategy.KeepFirst => group.Files.First(),
                DuplicateKeepStrategy.KeepLast => group.Files.Last(),
                DuplicateKeepStrategy.KeepOldest => group.Files.OrderBy(f => f.ModifiedTime).First(),
                DuplicateKeepStrategy.KeepNewest => group.Files.OrderByDescending(f => f.ModifiedTime).First(),
                DuplicateKeepStrategy.KeepShortestPath => group.Files.OrderBy(f => f.Path.Length).First(),
                DuplicateKeepStrategy.KeepLongestPath => group.Files.OrderByDescending(f => f.Path.Length).First(),
                DuplicateKeepStrategy.KeepSelected => group.Files.FirstOrDefault(f => f.IsSelected) ?? group.Files.First(),
                DuplicateKeepStrategy.KeepLargestPicture => group.Files.OrderByDescending(f => (long)f.Width * f.Height).ThenByDescending(f => f.Size).First(),
                _ => group.Files.FirstOrDefault(f => f.IsOriginal) ?? group.Files.First(),
            };
        }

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
}
