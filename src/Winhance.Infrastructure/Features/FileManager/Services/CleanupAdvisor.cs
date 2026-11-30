using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Cleanup suggestions (see <see cref="ICleanupAdvisor"/>). It never follows junctions or links, never suggests
/// anything inside Windows, Program Files or ProgramData (except the Windows temporary folder and error-report
/// archive), and only recommends (pre-selects) items that are clearly disposable: old temporary items and crash
/// dumps. Installers, package caches and large files are suggested but left for the user to tick.
/// </summary>
public sealed class CleanupAdvisor : ICleanupAdvisor
{
    /// <summary>File types counted as installers or disk images.</summary>
    public static readonly IReadOnlySet<string> InstallerExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".msi", ".msix", ".msixbundle", ".appx", ".appxbundle", ".iso", ".img",
    };

    private const int LargeFileLimit = 500;

    private static readonly EnumerationOptions Direct = new()
    {
        RecurseSubdirectories = false,
        AttributesToSkip = 0,
        IgnoreInaccessible = true,
    };

    private readonly INexusIndexerService? _index;
    private readonly Func<DateTime> _utcNow;

    /// <summary>Initializes a new instance of the <see cref="CleanupAdvisor"/> class.</summary>
    /// <param name="index">The search index (for large untouched files); optional.</param>
    /// <param name="utcNow">The clock (tests).</param>
    public CleanupAdvisor(INexusIndexerService? index = null, Func<DateTime>? utcNow = null)
    {
        _index = index;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>The usual cache and crash-dump folders of this user and machine.</summary>
    public static IReadOnlyList<CleanupLocation> DefaultCacheFolders()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        return new[]
        {
            new CleanupLocation(Path.Combine(local, "CrashDumps"), "Crash dumps", CleanupKind.CrashDump),
            new CleanupLocation(Path.Combine(local, "Microsoft", "Windows", "WER", "ReportArchive"), "Windows error reports", CleanupKind.CrashDump),
            new CleanupLocation(Path.Combine(common, "Microsoft", "Windows", "WER", "ReportArchive"), "Windows error reports (all users)", CleanupKind.CrashDump),
            new CleanupLocation(Path.Combine(local, "D3DSCache"), "DirectX shader cache", CleanupKind.Cache),
            new CleanupLocation(Path.Combine(local, "npm-cache"), "npm cache", CleanupKind.Cache),
            new CleanupLocation(Path.Combine(local, "pip", "Cache"), "pip cache", CleanupKind.Cache),
            new CleanupLocation(Path.Combine(local, "NuGet", "v3-cache"), "NuGet HTTP cache", CleanupKind.Cache),
            new CleanupLocation(Path.Combine(local, "Yarn", "Cache"), "Yarn cache", CleanupKind.Cache),
        };
    }

    /// <summary>The usual temporary folders: the user's and Windows'.</summary>
    public static IReadOnlyList<string> DefaultTempFolders()
    {
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return new[] { Path.GetTempPath(), Path.Combine(windows, "Temp") }
            .Select(p => Path.GetFullPath(p).TrimEnd('\\'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <inheritdoc />
    public Task<CleanupReport> FindAsync(CleanupOptions? options = null, IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        options ??= new CleanupOptions();
        return FindCoreAsync(options, progress, cancellationToken);
    }

    /// <summary>A path inside Windows, Program Files or ProgramData (never suggested from the index).</summary>
    internal static bool IsSystemPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? string.Empty;
        var name = Path.GetFileName(full);
        if (string.Equals(Path.GetDirectoryName(full)?.TrimEnd('\\') + "\\", root, StringComparison.OrdinalIgnoreCase) &&
            name is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys")
        {
            return true;
        }

        var system = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            Path.Combine(root, "$Recycle.Bin"),
            Path.Combine(root, "System Volume Information"),
        };
        return system.Any(s => !string.IsNullOrEmpty(s) &&
                               (string.Equals(full, s, StringComparison.OrdinalIgnoreCase) ||
                                full.StartsWith(s.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)));
    }

    private async Task<CleanupReport> FindCoreAsync(CleanupOptions options, IProgress<string>? progress, CancellationToken ct)
    {
        var found = new List<CleanupCandidate>();
        var skipped = new List<string>();
        var now = _utcNow();

        await Task.Run(
            () =>
            {
                var downloads = options.DownloadsFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                progress?.Report($"Checking {downloads}");
                Installers(downloads, now.AddDays(-options.InstallerAgeDays), found, skipped, ct);

                foreach (var temp in options.TempFolders ?? DefaultTempFolders())
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"Checking {temp}");
                    TempItems(temp, now.AddDays(-options.TempAgeDays), options.TempAgeDays, found, skipped, ct);
                }

                foreach (var cache in options.CacheFolders ?? DefaultCacheFolders())
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report($"Checking {cache.Label}");
                    CacheFolder(cache, now.AddDays(-options.TempAgeDays), found, ct);
                }
            },
            ct).ConfigureAwait(false);

        progress?.Report("Checking the search index for large untouched files");
        await LargeFilesAsync(options, now, found, skipped, ct).ConfigureAwait(false);

        // One suggestion per path (a cache folder can also be inside a temp folder): the first kind found wins.
        var unique = found
            .GroupBy(s => s.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Where(s => !found.Any(o => o != s && o.IsDirectory && s.Path.StartsWith(o.Path.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(s => s.Kind)
            .ThenByDescending(s => s.Size)
            .ToList();
        return new CleanupReport(unique, skipped);
    }

    private static void Installers(string folder, DateTime olderThan, List<CleanupCandidate> found, List<string> skipped, CancellationToken ct)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        try
        {
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", Direct))
            {
                ct.ThrowIfCancellationRequested();
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || !InstallerExtensions.Contains(file.Extension))
                {
                    continue;
                }

                var written = Latest(file.LastWriteTimeUtc, file.CreationTimeUtc);
                if (written < olderThan)
                {
                    found.Add(new CleanupCandidate(
                        CleanupKind.OldInstaller,
                        file.FullName,
                        false,
                        file.Length,
                        written,
                        $"Installer or disk image downloaded {Age(written)} ago",
                        Recommended: false));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add($"{folder}: {ex.Message}");
        }
    }

    private static void TempItems(string folder, DateTime olderThan, int days, List<CleanupCandidate> found, List<string> skipped, CancellationToken ct)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        try
        {
            foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", Direct))
            {
                ct.ThrowIfCancellationRequested();
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    continue;
                }

                var (size, written) = entry is DirectoryInfo dir ? Measure(dir, ct) : (((FileInfo)entry).Length, entry.LastWriteTimeUtc);
                written = Latest(written, entry.CreationTimeUtc);
                if (written < olderThan)
                {
                    found.Add(new CleanupCandidate(
                        CleanupKind.TempFile,
                        entry.FullName,
                        entry is DirectoryInfo,
                        size,
                        written,
                        $"Temporary {(entry is DirectoryInfo ? "folder" : "file")}, nothing written for over {days} days",
                        Recommended: true));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add($"{folder}: {ex.Message}");
        }
    }

    private static void CacheFolder(CleanupLocation cache, DateTime oldBefore, List<CleanupCandidate> found, CancellationToken ct)
    {
        var info = new DirectoryInfo(cache.Path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return;
        }

        var (size, written) = Measure(info, ct);
        if (size == 0)
        {
            return;
        }

        found.Add(new CleanupCandidate(
            cache.Kind,
            info.FullName,
            true,
            size,
            written,
            cache.Kind == CleanupKind.CrashDump
                ? $"{cache.Label}: only needed to report a crash"
                : $"{cache.Label}: rebuilt when needed (things may be downloaded again)",
            Recommended: cache.Kind == CleanupKind.CrashDump && written < oldBefore)); // a fresh crash may still be needed
    }

    private async Task LargeFilesAsync(CleanupOptions options, DateTime now, List<CleanupCandidate> found, List<string> skipped, CancellationToken ct)
    {
        if (_index is not { IsAvailable: true })
        {
            skipped.Add("Large untouched files: the search engine is not available.");
            return;
        }

        if (!_index.HasIndex)
        {
            await _index.LoadSavedIndexAsync(ct).ConfigureAwait(false);
        }

        if (!_index.HasIndex)
        {
            skipped.Add("Large untouched files: build the search index first (File Manager → Search).");
            return;
        }

        var megabytes = Math.Max(1, options.LargeFileBytes >> 20);
        NexusSearchResult result;
        try
        {
            result = await _index.SearchAsync($"file: size:>{megabytes}mb dm:>{options.LargeFileAgeDays}d", LargeFileLimit, ct, NexusSort.Size).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex)
        {
            skipped.Add($"Large untouched files: {ex.Message}");
            return;
        }

        var olderThan = now.AddDays(-options.LargeFileAgeDays);
        foreach (var entry in result.Results)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.IsDirectory || entry.Missing || IsSystemPath(entry.Path))
            {
                continue;
            }

            // The index can be old: check the file as it is now.
            var file = new FileInfo(entry.Path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length < options.LargeFileBytes)
            {
                continue;
            }

            var written = Latest(file.LastWriteTimeUtc, file.CreationTimeUtc);
            if (written < olderThan)
            {
                found.Add(new CleanupCandidate(
                    CleanupKind.LargeUntouched,
                    file.FullName,
                    false,
                    file.Length,
                    written,
                    $"Large file not changed for {Age(written)}",
                    Recommended: false));
            }
        }
    }

    /// <summary>Total size and newest write time of a folder tree (links are not followed).</summary>
    private static (long Size, DateTime Written) Measure(DirectoryInfo dir, CancellationToken ct)
    {
        long size = 0;
        var written = dir.LastWriteTimeUtc;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(dir);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();
            try
            {
                foreach (var entry in current.EnumerateFileSystemInfos("*", Direct))
                {
                    if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    written = Latest(written, entry.LastWriteTimeUtc);
                    if (entry is FileInfo file)
                    {
                        size += file.Length;
                    }
                    else
                    {
                        pending.Push((DirectoryInfo)entry);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Counted as far as readable.
            }
        }

        return (size, written);
    }

    private static DateTime Latest(DateTime a, DateTime b) => a > b ? a : b;

    private static string Age(DateTime utc)
    {
        var days = (int)(DateTime.UtcNow - utc).TotalDays;
        return days >= 730 ? $"{days / 365} years" : days >= 60 ? $"{days / 30} months" : $"{Math.Max(days, 1)} days";
    }
}
