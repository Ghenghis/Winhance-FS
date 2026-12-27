using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Mcp;

/// <summary>Shared JSON output and argument checks for the tools.</summary>
internal static class Out
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // keep paths readable
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>A reply. Hidden characters of names and texts are written out, so that the assistant sees them.</summary>
    public static string Json(object value) => OutsideText.InJson(JsonSerializer.Serialize(value, Options));

    public static JsonNode? Node(object value) => JsonSerializer.SerializeToNode(value, Options);

    public static string Error(string message, string? hint = null) => Json(new { error = message, hint });

    public static string Size(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return $"{size:0.##} {units[unit]}";
    }

    /// <summary>Full path of an existing file or folder, or null.</summary>
    public static string? ExistingPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            var full = Path.GetFullPath(Environment.ExpandEnvironmentVariables(path.Trim().Trim('"')));
            return File.Exists(full) || Directory.Exists(full) ? full : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }
}

/// <summary>Loads the app's saved search index on first use and reloads it when the app saves a newer one.</summary>
public sealed class SearchIndexHolder(INexusIndexerService engine)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private DateTime _loadedFileTime;

    public INexusIndexerService Engine => engine;

    public async Task<bool> EnsureAsync(CancellationToken ct)
    {
        if (!engine.IsAvailable)
        {
            return false;
        }

        var file = engine.IndexFilePath;
        var fileTime = File.Exists(file) ? File.GetLastWriteTimeUtc(file) : DateTime.MinValue;
        if (engine.HasIndex && (fileTime == DateTime.MinValue || fileTime <= _loadedFileTime))
        {
            return true;
        }

        await _lock.WaitAsync(ct);
        try
        {
            if (fileTime > _loadedFileTime && await engine.LoadSavedIndexAsync(ct) != null)
            {
                _loadedFileTime = fileTime;
            }

            return engine.HasIndex;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Returns the roots of the existing index that would no longer be covered by <paramref name="requested"/>
    /// (a root is covered when it equals, or lies inside, one of the requested roots).
    /// </summary>
    public static List<string> RootsNotCovered(IEnumerable<string> existing, IEnumerable<string> requested)
    {
        static string Norm(string p) => NormalizeRoot(p).TrimEnd('\\') + "\\";

        var wanted = requested.Where(r => !string.IsNullOrWhiteSpace(r)).Select(Norm).ToList();
        return existing
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Where(e => !wanted.Any(w => Norm(e).StartsWith(w, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    /// <summary>
    /// The one form of a root used for both the coverage check and the build: environment variables expanded,
    /// <c>..</c> resolved, <c>C:</c> as <c>C:\</c>, folders without a trailing backslash.
    /// </summary>
    public static string NormalizeRoot(string root)
    {
        var p = Environment.ExpandEnvironmentVariables(root.Trim().Trim('"'));
        if (p.Length == 2 && p[1] == ':')
        {
            p += "\\"; // "C:" means the drive, not the current folder on it
        }

        try
        {
            p = Path.GetFullPath(p);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }

        return p.Length > 3 ? p.TrimEnd('\\', '/') : p;
    }

    /// <summary>
    /// After a build that could not be saved: the next check reloads the saved (shared) index instead of trusting
    /// the unsaved one in memory, so a later non-replacing build is checked against what is really on disk.
    /// </summary>
    public void MarkUnsaved() => _loadedFileTime = DateTime.MinValue;

    public void MarkBuilt() => _loadedFileTime = File.Exists(engine.IndexFilePath) ? File.GetLastWriteTimeUtc(engine.IndexFilePath) : DateTime.UtcNow;

    public string NoIndex() => engine.IsAvailable
        ? Out.Error(
            "No search index yet.",
            "Open Winhance-FS > File Manager > Search and click Build Index (whole NTFS drives take seconds as Administrator), or call build_search_index.")
        : Out.Error(engine.UnavailableReason ?? "The search engine (nexus_core.dll) is not available.");
}

[McpServerToolType]
public sealed class SearchTools(SearchIndexHolder index, IDriveCatalogService? catalogs = null)
{
    private static object Entry(NexusFileEntry e) => new
    {
        path = e.Path,
        type = e.IsDirectory ? "folder" : "file",
        size = Out.Size(e.Size), // folders: everything inside
        bytes = e.Size,
        modified = e.Modified?.ToString("yyyy-MM-dd HH:mm"),
        missing = e.Missing ? true : (bool?)null,
        // 2.1 (plan Z7): found in the catalog of a USB disk, SD card or external drive
        drive = e.Catalog is { } c ? (c.Label.Length > 0 ? c.Label : c.Serial) : null,
        notConnected = e.NotConnected ? true : (bool?)null,
        driveLastSeen = e.NotConnected ? e.Catalog!.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : null,
    };

    [McpServerTool(Name = "search_files", Title = "Search files by name", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds files and folders by name on every drive or folder in the Winhance-FS index, in milliseconds. " +
                 "Query rules (case-insensitive): all words must appear in the name ('tax 2024'); \"quoted text\" is one term; " +
                 "* and ? match the whole name ('*.iso', 'IMG_????.jpg'); a term containing \\ matches the full path " +
                 "('projects\\ readme', 'C:\\Users\\Me\\Documents\\ report'); !word or NOT word excludes; 'invoice OR receipt' needs one " +
                 "of the words; ext:pdf;docx keeps those types; file: or folder: keeps only files or folders; " +
                 "folder:C:\\Projects keeps only items below that folder; size:>1gb, size:<10kb, size:10mb..2gb filter by size " +
                 "(folders by their total size); dm:today, dm:7d (last 7 days), dm:>30d (older than 30 days), dm:2024-03, " +
                 "dm:2024-01..2024-06 filter by modified date; regex:^IMG_\\d+\\.jpe?g$ matches the name with a regular " +
                 "expression (!regex: excludes). Results include size and modified date. Results also include files on " +
                 "USB disks, SD cards and external drives the app catalogued when they were plugged in: those carry 'drive' " +
                 "(its label), and 'notConnected' with 'driveLastSeen' when the drive is unplugged now. kind:pictures (or " +
                 "photos, video, music, documents, archives, code, apps, disk-images, data, fonts, system, other) keeps files of " +
                 "that kind. With catalogFile, searches an exported catalog file (.wfscatalog, made in Winhance-FS Drive Atlas " +
                 "on this PC or another) instead, read-only.")]
    public async Task<string> SearchFiles(
        [Description("What to look for, using the rules above. May be empty when sort is 'size' or 'modified'.")] string query,
        [Description("'relevance' (best name match, default), 'size' (largest first) or 'modified' (newest first).")] string sort = "relevance",
        [Description("Maximum results to return, 1-500 (default 50).")] int limit = 50,
        [Description("Optional: path of an exported catalog file (.wfscatalog) to search instead of the index. It is only read.")] string? catalogFile = null,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(catalogFile))
        {
            return await SearchCatalogFileAsync(catalogFile, query, sort, limit, cancellationToken);
        }

        // Drive catalogs answer even before the main index exists (the main part of the result is then empty).
        if (!await index.EnsureAsync(cancellationToken)
            && !(catalogs is { IsAvailable: true } && (await catalogs.RefreshListAsync(cancellationToken)).Count > 0))
        {
            return index.NoIndex();
        }

        var order = sort?.Trim().ToLowerInvariant() switch
        {
            "size" or "largest" => NexusSort.Size,
            "modified" or "newest" or "date" => NexusSort.Modified,
            _ => NexusSort.Relevance,
        };
        if (string.IsNullOrWhiteSpace(query) && order == NexusSort.Relevance)
        {
            return Out.Error("Give a query, or sort by 'size' or 'modified' to list everything.");
        }

        NexusSearchResult result;
        try
        {
            result = await index.Engine.SearchAsync(query ?? string.Empty, Math.Clamp(limit, 1, 500), cancellationToken, order);
            if (catalogs != null)
            {
                result = await catalogs.AddCatalogHitsAsync(result, query ?? string.Empty, Math.Clamp(limit, 1, 500), order, cancellationToken);
            }
        }
        catch (InvalidOperationException ex)
        {
            return Out.Error(ex.Message, "Check the query rules in this tool's description.");
        }

        return Out.Json(new
        {
            totalMatches = result.Total,
            shown = result.Results.Count,
            milliseconds = result.Milliseconds,
            results = result.Results.Select(Entry),
        });
    }

    /// <summary>Plan H8: an exported catalog file searched in place (nothing imported or written).</summary>
    private async Task<string> SearchCatalogFileAsync(string catalogFile, string? query, string? sort, int limit, CancellationToken cancellationToken)
    {
        if (catalogs is not { IsAvailable: true })
        {
            return Out.Error("Exported catalogs cannot be read: the search engine (nexus_core.dll) is missing or out of date.");
        }

        var file = Out.ExistingPath(catalogFile);
        if (file == null || !File.Exists(file))
        {
            return Out.Error($"Catalog file not found: {catalogFile}", "Give the full path of a .wfscatalog file exported from Winhance-FS (Drive Atlas > Export catalog).");
        }

        var order = SearchSort(sort);
        try
        {
            var (catalog, result) = await catalogs.SearchExportedAsync(file, query ?? string.Empty, Math.Clamp(limit, 1, 500), order, cancellationToken);
            return Out.Json(new
            {
                catalog = new
                {
                    drive = catalog.Label.Length > 0 ? catalog.Label : catalog.Serial,
                    root = catalog.Root,
                    files = catalog.Files,
                    folders = catalog.Folders,
                    lastSeen = catalog.LastSeenUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                },
                totalMatches = result.Total,
                shown = result.Results.Count,
                milliseconds = result.Milliseconds,
                results = result.Results.Select(Entry),
            });
        }
        catch (InvalidOperationException ex)
        {
            return Out.Error(ex.Message, "Check the query rules in this tool's description, and that the file is a .wfscatalog export.");
        }
    }

    internal static NexusSort SearchSort(string? sort) => sort?.Trim().ToLowerInvariant() switch
    {
        "size" or "largest" => NexusSort.Size,
        "modified" or "newest" or "date" => NexusSort.Modified,
        _ => NexusSort.Relevance,
    };

    [McpServerTool(Name = "recent_changes", Title = "What changed recently", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists files created, changed, renamed, moved or deleted recently on the drives the Winhance-FS app keeps " +
                 "live (whole NTFS drives indexed as Administrator), newest first, from the activity the app records. " +
                 "Windows, program, app-data and temporary files are hidden unless myFilesOnly is false. Answers questions " +
                 "like 'where did the file I just downloaded go?' or 'what did I change today?'. Kept for 30 days.")]
    public async Task<string> RecentChanges(
        [Description("How far back: 'hour', 'today' (default), 'week' or 'month', or a number of hours such as '6'.")] string period = "today",
        [Description("Only these kinds, comma-separated: created, modified, renamed, moved, deleted (default: all).")] string? kinds = null,
        [Description("Only changes whose path (or old path) contains this text (optional).")] string? filter = null,
        [Description("Hide Windows, program and temporary files (default true).")] bool myFilesOnly = true,
        [Description("Maximum changes to list, 1-500 (default 50).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var now = DateTime.Now;
        DateTime? since = period?.Trim().ToLowerInvariant() switch
        {
            "hour" or "last hour" => now.AddHours(-1),
            "week" or "7d" or "last 7 days" => now.Date.AddDays(-6),
            "month" or "30d" or "last 30 days" => now.Date.AddDays(-29),
            "all" => null,
            // bounded to the 30 days of history that is kept, so a huge number (or "Infinity") cannot overflow the date
            var h when double.TryParse(h, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var hours) && hours > 0
                => now.AddHours(-Math.Min(hours, 30 * 24)),
            _ => now.Date,
        };
        var wanted = new List<NexusActivityKind>();
        foreach (var k in (kinds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<NexusActivityKind>(k, true, out var kind))
            {
                return Out.Error($"Unknown kind '{k}'.", "Use created, modified, renamed, moved or deleted.");
            }

            wanted.Add(kind);
        }

        if (!index.Engine.IsAvailable)
        {
            return index.NoIndex();
        }

        var report = await index.Engine.GetActivityAsync(
            new NexusActivityQuery { Since = since, Kinds = wanted, Text = filter?.Trim() ?? string.Empty, MyFilesOnly = myFilesOnly, Limit = Math.Clamp(limit, 1, 500) },
            cancellationToken);
        return Out.Json(new
        {
            total = report.Total,
            shown = report.Events.Count,
            recordedSince = report.Oldest?.ToString("yyyy-MM-dd HH:mm"),
            note = report.Oldest == null
                ? "No activity recorded yet: the Winhance-FS app records it while it keeps a whole NTFS drive's search index live (Search tab, as Administrator)."
                : null,
            changes = report.Events.Select(e => new
            {
                when = e.Time.ToString("yyyy-MM-dd HH:mm:ss"),
                what = e.Kind.ToString().ToLowerInvariant(),
                e.Path,
                was = e.OldPath,
                type = e.IsFolder ? "folder" : "file",
                size = e.IsFolder || e.Kind == NexusActivityKind.Deleted && e.Size == 0 ? null : Out.Size(e.Size),
            }),
        });
    }

    [McpServerTool(Name = "largest_files", Title = "Largest files", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the largest files on all indexed drives, or under one folder, to see what uses disk space. " +
                 "Optionally only some file types. Uses the search index, so it answers in milliseconds.")]
    public async Task<string> LargestFiles(
        [Description("Folder to look in, e.g. C:\\Users\\Me\\Downloads. Empty = everything indexed.")] string? folder = null,
        [Description("Only these extensions, e.g. 'mp4;mkv' or 'iso'. Empty = all types.")] string? extensions = null,
        [Description("How many files to return, 1-200 (default 25).")] int count = 25,
        CancellationToken cancellationToken = default)
    {
        if (!await index.EnsureAsync(cancellationToken))
        {
            return index.NoIndex();
        }

        var query = "file:";
        if (!string.IsNullOrWhiteSpace(folder))
        {
            var full = Out.ExistingPath(folder);
            if (full == null || !Directory.Exists(full))
            {
                return Out.Error($"Folder not found: {folder}");
            }

            var covered = index.Engine.Current!.Roots.Any(r =>
                full.StartsWith(r.Path, StringComparison.OrdinalIgnoreCase) &&
                (full.Length == r.Path.Length || r.Path.EndsWith('\\') || full[r.Path.Length] == '\\'));
            if (!covered)
            {
                return Out.Error(
                    $"{full} is not in the search index.",
                    $"Indexed: {string.Join(", ", index.Engine.Current.Roots.Select(r => r.Path))}. Add it in Winhance-FS > Search, or call build_search_index.");
            }

            query += $" \"{full.TrimEnd('\\')}\\\"";
        }

        if (!string.IsNullOrWhiteSpace(extensions))
        {
            query += " ext:" + extensions.Replace(" ", string.Empty).Replace(',', ';');
        }

        var result = await index.Engine.SearchAsync(query, Math.Clamp(count, 1, 200), cancellationToken, NexusSort.Size);
        return Out.Json(new
        {
            filesMatched = result.Total,
            totalOfShown = Out.Size(result.Results.Sum(r => r.Size)),
            files = result.Results.Select(Entry),
        });
    }

    [McpServerTool(Name = "folder_sizes", Title = "Folder sizes", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Shows what takes the space in a folder or drive: its subfolders and files with their total sizes, " +
                 "largest first (like WizTree or TreeSize). With largest=true, lists the largest folders anywhere below " +
                 "it instead. Uses the search index, so it answers in milliseconds without scanning the disk; files " +
                 "with several names (hard links) count once per name.")]
    public async Task<string> FolderSizes(
        [Description("Folder or drive, e.g. C:\\ or C:\\Users\\Me. Empty = the indexed drives and folders.")] string? folder = null,
        [Description("false (default): what is directly inside. true: the largest folders anywhere below.")] bool largest = false,
        [Description("How many rows to return, 1-200 (default 25).")] int count = 25,
        CancellationToken cancellationToken = default)
    {
        if (!await index.EnsureAsync(cancellationToken))
        {
            return index.NoIndex();
        }

        NexusFolderReport report;
        try
        {
            report = await index.Engine.GetFolderSizesAsync(
                string.IsNullOrWhiteSpace(folder) ? null : folder.Trim().Trim('"'),
                largest,
                Math.Clamp(count, 1, 200),
                cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Out.Error(
                ex.Message,
                $"Indexed: {string.Join(", ", index.Engine.Current!.Roots.Select(r => r.Path))}. Add it in Winhance-FS > Search, or call build_search_index.");
        }

        return Out.Json(new
        {
            folder = report.Folder ?? "all indexed drives and folders",
            totalSize = Out.Size(report.Size),
            totalBytes = report.Size,
            files = report.Files,
            complete = report.Complete ? (bool?)null : false,
            note = report.Complete ? null : "Some file sizes were not in the index (it was built without reading the file table); totals are low.",
            items = report.Results.Select(r => new
            {
                path = r.Path,
                type = r.IsDirectory ? "folder" : "file",
                size = Out.Size(r.Size),
                bytes = r.Size,
                files = r.IsDirectory ? r.Files : (long?)null,
                share = report.Size > 0 ? $"{100.0 * r.Size / report.Size:0.#}%" : null,
            }),
        });
    }

    [McpServerTool(Name = "search_index_status", Title = "Search index status", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Shows which drives and folders the search index covers, how many items it holds and when it was built.")]
    public async Task<string> Status(CancellationToken cancellationToken = default)
    {
        if (!await index.EnsureAsync(cancellationToken))
        {
            return index.NoIndex();
        }

        var info = index.Engine.Current!;
        return Out.Json(new
        {
            files = info.Files,
            folders = info.Folders,
            builtUtc = info.BuiltUtc.ToString("u"),
            buildSeconds = info.BuildMilliseconds / 1000.0,
            roots = info.Roots.Select(r => new { r.Path, method = r.Method == "mft" ? "NTFS file table" : "folder scan", items = r.Entries, note = r.Note }),
            indexFile = index.Engine.IndexFilePath,
            engine = index.Engine.EngineVersion,
        });
    }

    [McpServerTool(Name = "build_search_index", Title = "Build the search index", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Builds (or rebuilds) the search index for drives like 'C:\\' or folders, and saves it for the Winhance-FS app too. " +
                 "It replaces the shared index file; no user file is changed. " +
                 "Whole NTFS drives are read from the file table in seconds when this server runs as Administrator; otherwise folders " +
                 "are scanned, which can take minutes for a whole drive. If the current index covers drives or folders that are not " +
                 "in 'roots', the build is refused unless replace=true, so the app's index is not narrowed by accident.")]
    public async Task<string> Build(
        [Description("Drives and folders to index, e.g. [\"C:\\\\\", \"D:\\\\Projects\"]. Replaces the previous index.")] string[] roots,
        [Description("Set to true to replace an index that covers drives or folders not listed in 'roots'.")] bool replace = false,
        CancellationToken cancellationToken = default)
    {
        if (!index.Engine.IsAvailable)
        {
            return index.NoIndex();
        }

        // Normalize once: the coverage check and the engine must see exactly the same roots.
        var normalized = (roots ?? Array.Empty<string>())
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(SearchIndexHolder.NormalizeRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalized.Length == 0)
        {
            return Out.Error("Give at least one drive or folder.");
        }

        if (!replace && await index.EnsureAsync(cancellationToken) && index.Engine.Current is { } current)
        {
            var dropped = SearchIndexHolder.RootsNotCovered(current.Roots.Select(r => r.Path), normalized);
            if (dropped.Count > 0)
            {
                return Out.Error(
                    "The current index also covers " + string.Join(", ", dropped) + ", which this build would remove.",
                    "Include those roots in 'roots', or call again with replace=true to narrow the index on purpose.");
            }
        }

        try
        {
            var info = await index.Engine.BuildIndexAsync(normalized, null, cancellationToken);
            if (info.SaveError != null)
            {
                index.MarkUnsaved();
                return Out.Error(
                    $"The index was built but could not be saved ({info.SaveError}). The shared index was not updated.",
                    $"Check that {index.Engine.IndexFilePath} is writable, then build again.");
            }

            index.MarkBuilt();
            return Out.Json(new
            {
                indexed = info.Files + info.Folders,
                files = info.Files,
                folders = info.Folders,
                seconds = info.BuildMilliseconds / 1000.0,
                roots = info.Roots.Select(r => new { r.Path, method = r.Method == "mft" ? "NTFS file table" : "folder scan", items = r.Entries, note = r.Note }),
            });
        }
        catch (OperationCanceledException)
        {
            return Out.Error("Cancelled; the previous index is unchanged.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return Out.Error(ex.Message);
        }
    }
}

/// <summary>Plan H9: questions about what the index holds ("what uses this drive", "largest videos", "photos from 2019").</summary>
[McpServerToolType]
public sealed class CatalogTools(SearchIndexHolder index)
{
    private static readonly string[] KindNames =
    {
        "documents", "pictures", "video", "music", "archives", "code", "apps", "disk images", "data", "fonts", "system", "other",
    };

    /// <summary>The index's folder for <paramref name="folder"/> as a path term (<c>"D:\Photos\"</c>), or an error.</summary>
    private string? FolderTerm(string? folder, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(folder))
        {
            return null;
        }

        var full = SearchIndexHolder.NormalizeRoot(folder);
        var roots = index.Engine.Current!.Roots;
        var covered = roots.Any(r =>
            full.StartsWith(r.Path, StringComparison.OrdinalIgnoreCase) &&
            (full.Length == r.Path.Length || r.Path.EndsWith('\\') || full[r.Path.Length] == '\\'));
        if (!covered)
        {
            error = Out.Error(
                $"{full} is not in the search index.",
                $"Indexed: {string.Join(", ", roots.Select(r => r.Path))}. Add it in Winhance-FS > Search, or call build_search_index.");
            return null;
        }

        return $" \"{full.TrimEnd('\\')}\\\"";
    }

    private static string? KindError(string kind) =>
        string.IsNullOrWhiteSpace(kind)
            ? Out.Error("Give a kind of file.", "Use one of: " + string.Join(", ", KindNames) + " (or photos, movies, audio).")
            : null;

    [McpServerTool(Name = "file_kinds", Title = "What kinds of file use a drive", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Shows what kinds of file take the space on each indexed drive, or in one folder: documents, pictures, video, " +
                 "music, archives, code, apps, disk images, data, fonts, system and other, with their size, file count and share, " +
                 "plus the file types (extensions) that take the most space with their largest file. Answers 'what is using my " +
                 "D: drive?' from the search index in milliseconds, without scanning the disk.")]
    public async Task<string> FileKinds(
        [Description("Drive or folder, e.g. D:\\ or C:\\Users\\Me. Empty = every indexed drive and folder.")] string? folder = null,
        [Description("How many file types to list per drive or folder, 0-100 (default 10).")] int types = 10,
        CancellationToken cancellationToken = default)
    {
        if (!await index.EnsureAsync(cancellationToken))
        {
            return index.NoIndex();
        }

        NexusKindReport report;
        try
        {
            report = await index.Engine.GetKindsAsync(
                string.IsNullOrWhiteSpace(folder) ? null : SearchIndexHolder.NormalizeRoot(folder),
                Math.Clamp(types, 1, 100),
                cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Out.Error(
                ex.Message,
                $"Indexed: {string.Join(", ", index.Engine.Current!.Roots.Select(r => r.Path))}. Add it in Winhance-FS > Search, or call build_search_index.");
        }

        return Out.Json(new
        {
            complete = report.Complete ? (bool?)null : false,
            note = report.Complete ? null : "Some file sizes were not in the index (it was built without reading the file table); totals are low.",
            places = report.Scopes.Select(s => new
            {
                path = s.Path,
                totalSize = Out.Size(s.Size),
                totalBytes = s.Size,
                files = s.Files,
                kinds = s.Kinds.Where(k => k.Files > 0).OrderByDescending(k => k.Size).Select(k => new
                {
                    kind = k.Kind,
                    size = Out.Size(k.Size),
                    bytes = k.Size,
                    files = k.Files,
                    share = s.Size > 0 ? $"{100.0 * k.Size / s.Size:0.#}%" : null,
                }),
                fileTypes = s.TypeCount,
                topTypes = s.Types.Take(Math.Clamp(types, 0, 100)).Select(t => new
                {
                    extension = t.Extension.Length == 0 ? "(none)" : "." + t.Extension,
                    kind = t.Kind,
                    size = Out.Size(t.Size),
                    bytes = t.Size,
                    files = t.Files,
                    largest = Out.Size(t.Largest),
                    largestFile = t.LargestPath,
                }),
            }),
        });
    }

    [McpServerTool(Name = "largest_of_kind", Title = "Largest files of a kind", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists the largest files of one kind (video, pictures, music, documents, archives, code, apps, disk images, data, " +
                 "fonts, system or other; also photos, movies, audio) on all indexed drives or under one folder, largest first. " +
                 "The kind comes from the extension, as Drive Atlas in Winhance-FS counts it. Answers 'what are my biggest " +
                 "videos?' from the search index in milliseconds.")]
    public async Task<string> LargestOfKind(
        [Description("The kind, e.g. 'video', 'pictures', 'disk images' or 'archives'.")] string kind,
        [Description("Folder or drive to look in, e.g. D:\\ or C:\\Users\\Me\\Downloads. Empty = everything indexed.")] string? folder = null,
        [Description("How many files to return, 1-200 (default 25).")] int count = 25,
        CancellationToken cancellationToken = default)
    {
        if (KindError(kind) is { } bad)
        {
            return bad;
        }

        if (!await index.EnsureAsync(cancellationToken))
        {
            return index.NoIndex();
        }

        var term = FolderTerm(folder, out var error);
        if (error != null)
        {
            return error;
        }

        var query = $"file: kind:{kind.Trim().Replace(' ', '-')}{term}";
        NexusSearchResult result;
        try
        {
            result = await index.Engine.SearchAsync(query, Math.Clamp(count, 1, 200), cancellationToken, NexusSort.Size);
        }
        catch (InvalidOperationException ex)
        {
            return Out.Error(ex.Message, "Use one of: " + string.Join(", ", KindNames) + ".");
        }

        return Out.Json(new
        {
            kind = kind.Trim().ToLowerInvariant(),
            filesOfKind = result.Total,
            totalOfShown = Out.Size(result.Results.Sum(r => r.Size)),
            files = result.Results.Select(e => new
            {
                path = e.Path,
                size = Out.Size(e.Size),
                bytes = e.Size,
                modified = e.Modified?.ToString("yyyy-MM-dd HH:mm"),
                missing = e.Missing ? true : (bool?)null,
            }),
        });
    }

    [McpServerTool(Name = "photos_by_year", Title = "Photos by year", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Answers 'where are my photos from 2019?'. Without a year: how many pictures (or another kind) there are per year, " +
                 "newest year first, with their size and the largest one. With a year: the pictures of that year with their " +
                 "paths, newest first, and the folders that hold most of them. The year is the file's modified time (cameras and " +
                 "phones keep it when photos are copied); the photo's own EXIF date is not read. From the search index; no " +
                 "file is opened.")]
    public async Task<string> PhotosByYear(
        [Description("Optional year, e.g. 2019. Empty = a count per year.")] int? year = null,
        [Description("Folder or drive to look in, e.g. D:\\ or C:\\Users\\Me\\Pictures. Empty = everything indexed.")] string? folder = null,
        [Description("Kind of file (default 'pictures'; also video, music, documents...).")] string kind = "pictures",
        [Description("With a year: how many files to list, 1-500 (default 50).")] int count = 50,
        CancellationToken cancellationToken = default)
    {
        if (KindError(kind) is { } bad)
        {
            return bad;
        }

        if (year is < 1970 or > 2200)
        {
            return Out.Error($"Not a year: {year}", "Give a year such as 2019, or leave it out for a count per year.");
        }

        if (!await index.EnsureAsync(cancellationToken))
        {
            return index.NoIndex();
        }

        var term = FolderTerm(folder, out var error);
        if (error != null)
        {
            return error;
        }

        var kinds = kind.Trim().Replace(' ', '-');
        NexusYearReport report;
        try
        {
            report = await index.Engine.GetYearsAsync(string.IsNullOrWhiteSpace(folder) ? null : SearchIndexHolder.NormalizeRoot(folder), kinds, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return Out.Error(ex.Message, "Use one of: " + string.Join(", ", KindNames) + ".");
        }

        if (year == null)
        {
            return Out.Json(new
            {
                kind = string.Join(", ", report.Kinds),
                files = report.Files,
                totalSize = Out.Size(report.Size),
                undated = report.Undated > 0 ? report.Undated : (long?)null,
                dateUsed = "modified time",
                years = report.Years.Select(y => new
                {
                    year = y.Year,
                    files = y.Files,
                    size = Out.Size(y.Size),
                    bytes = y.Size,
                    largestFile = y.LargestPath,
                }),
            });
        }

        var result = await index.Engine.SearchAsync($"file: kind:{kinds} dm:{year}{term}", Math.Clamp(count, 1, 500), cancellationToken, NexusSort.Modified);
        var summary = report.Years.FirstOrDefault(y => y.Year == year);
        return Out.Json(new
        {
            year,
            kind = string.Join(", ", report.Kinds),
            files = result.Total,
            totalSize = summary == null ? Out.Size(0) : Out.Size(summary.Size),
            dateUsed = "modified time",
            note = result.Total == 0
                ? $"No {string.Join(", ", report.Kinds)} modified in {year}. Years that have some: {string.Join(", ", report.Years.Select(y => y.Year))}."
                : null,
            mainFolders = result.Results
                .GroupBy(e => e.Folder, StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(g => g.Count())
                .Take(10)
                .Select(g => new { folder = g.Key, shown = g.Count() }),
            shown = result.Results.Count,
            photos = result.Results.Select(e => new
            {
                path = e.Path,
                size = Out.Size(e.Size),
                modified = e.Modified?.ToString("yyyy-MM-dd HH:mm"),
                missing = e.Missing ? true : (bool?)null,
            }),
        });
    }
}

[McpServerToolType]
public sealed class InspectionTools(IDuplicateFinderService duplicates, IForensicsService forensics, IDeletedFileService deletedFiles)
{
    [McpServerTool(Name = "find_duplicates", Title = "Find duplicate files", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds files with identical content (size, quick hash, then SHA-256) in one or more folders and reports the space " +
                 "they waste, largest sets first. Junctions and links are not followed and hard links are not counted. Read-only: " +
                 "to remove copies, use the Duplicates tab in Winhance-FS, which re-checks every file and uses the Recycle Bin.")]
    public async Task<string> FindDuplicates(
        [Description("Folders to compare, e.g. [\"C:\\\\Users\\\\Me\\\\Pictures\", \"D:\\\\Backup\"].")] string[] folders,
        [Description("Ignore files smaller than this many megabytes (default 1).")] double minSizeMb = 1,
        [Description("Maximum duplicate sets to list (default 20).")] int maxSets = 20,
        CancellationToken cancellationToken = default)
    {
        var paths = (folders ?? Array.Empty<string>()).Select(Out.ExistingPath).ToList();
        if (paths.Count == 0 || paths.Any(p => p == null || !Directory.Exists(p)))
        {
            return Out.Error("Give one or more existing folders.");
        }

        var options = new DuplicateScanOptions { MinFileSize = Math.Max(1, (long)(minSizeMb * 1024 * 1024)) };
        var result = await duplicates.ScanForDuplicatesAsync(paths!, options, null, cancellationToken);
        var shown = result.Groups.Take(Math.Clamp(maxSets, 1, 200)).ToList();
        var most = Math.Max(2, 1000 / Math.Max(shown.Count, 1)); // one set can have thousands of copies (licences, icons)
        return Out.Json(new
        {
            filesScanned = result.TotalFilesScanned,
            duplicateSets = result.Groups.Count,
            extraCopies = result.DuplicateCount,
            wastedSpace = Out.Size(result.WastedBytes),
            seconds = Math.Round(result.ScanDuration.TotalSeconds, 1),
            sets = shown.Select(g => new
            {
                size = Out.Size(g.FileSize),
                wasted = Out.Size(g.WastedBytes),
                sha256 = g.Hash,
                files = g.Files.Take(most).Select(f => new { f.Path, modified = f.ModifiedTime.ToString("yyyy-MM-dd HH:mm") }),
                moreFiles = g.Files.Count > most ? g.Files.Count - most : (int?)null,
            }),
        });
    }

    [McpServerTool(Name = "hidden_streams", Title = "Find hidden NTFS streams", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists NTFS alternate data streams, which Explorer never shows: download markers (Zone.Identifier, with the website " +
                 "a file came from), metadata from Windows and sync apps, unrecognized hidden data, and Windows programs hidden " +
                 "inside a stream (a malware technique). Most worrying first.")]
    public async Task<string> HiddenStreams(
        [Description("File or folder to check.")] string path,
        [Description("Include subfolders (default true).")] bool recursive = true,
        CancellationToken cancellationToken = default)
    {
        var full = Out.ExistingPath(path);
        if (full == null)
        {
            return Out.Error($"Not found: {path}");
        }

        var result = await forensics.ScanStreamsAsync(full, recursive, null, cancellationToken);
        if (!result.VolumeSupportsStreams)
        {
            return Out.Error(result.Error ?? "This drive does not support NTFS streams.");
        }

        return Out.Json(new
        {
            itemsScanned = result.ItemsScanned,
            streams = result.Streams.Count,
            hiddenPrograms = result.Streams.Count(s => s.Kind == StreamKind.HiddenExecutable),
            hiddenData = result.Streams.Count(s => s.Kind == StreamKind.HiddenData),
            downloadMarkers = result.Streams.Count(s => s.Kind == StreamKind.MarkOfTheWeb),
            list = result.Streams.OrderByDescending(s => s.Kind).Take(300).Select(s => new
            {
                stream = s.StreamPath,
                kind = s.Kind switch
                {
                    StreamKind.HiddenExecutable => "hidden program",
                    StreamKind.HiddenData => "hidden data",
                    StreamKind.MarkOfTheWeb => "download marker",
                    _ => "metadata",
                },
                size = Out.Size(s.Size),
                s.Description,
            }),
            error = result.Error,
        });
    }

    [McpServerTool(Name = "check_file_contents", Title = "Check for disguised or encrypted files", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Reads each file's header and measures its entropy to flag programs disguised as documents (a .jpg that is really " +
                 "an .exe), files that look encrypted (random content with no valid header, or a known ransomware extension), " +
                 "and wrong extensions. Only suspicious files are listed.")]
    public async Task<string> CheckFileContents(
        [Description("File or folder to check.")] string path,
        [Description("Include subfolders (default true).")] bool recursive = true,
        CancellationToken cancellationToken = default)
    {
        var full = Out.ExistingPath(path);
        if (full == null)
        {
            return Out.Error($"Not found: {path}");
        }

        var result = await forensics.ScanEntropyAsync(full, new EntropyScanOptions { Recursive = recursive, OnlySuspicious = true }, null, cancellationToken);
        return Out.Json(new
        {
            filesScanned = result.FilesScanned,
            filesSkipped = result.FilesSkipped,
            suspicious = result.Files.Count,
            files = result.Files.Take(300).Select(f => new
            {
                f.Path,
                verdict = f.Verdict switch
                {
                    FileVerdict.DisguisedExecutable => "disguised program",
                    FileVerdict.LikelyEncrypted => "likely encrypted",
                    FileVerdict.ExtensionMismatch => "wrong extension",
                    _ => f.Verdict.ToString(),
                },
                f.Reason,
                actualType = f.DetectedType,
                entropy = Math.Round(f.Entropy, 2),
                size = Out.Size(f.Size),
            }),
            error = result.Error,
        });
    }

    [McpServerTool(Name = "previous_versions", Title = "Previous versions from Windows snapshots", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists earlier copies of a file or folder kept in Windows snapshots (Volume Shadow Copies from System Restore " +
                 "and backups), compared with the current file. To restore one, use the Forensics tab in Winhance-FS.")]
    public async Task<string> PreviousVersions(
        [Description("File or folder path. It may already be deleted.")] string path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Out.Error("Give a path.");
        }

        try
        {
            var full = Path.GetFullPath(path.Trim().Trim('"'));
            var versions = await forensics.GetPreviousVersionsAsync(full, cancellationToken);
            if (versions.Count == 0)
            {
                var protection = await forensics.GetVolumeProtectionAsync(cancellationToken);
                return Out.Json(new
                {
                    versions = 0,
                    note = "No earlier versions found.",
                    snapshotsPerDrive = protection.Select(p => new { drive = p.VolumeRoot, snapshots = p.SnapshotCount, newest = p.Newest?.ToString("yyyy-MM-dd HH:mm") }),
                });
            }

            return Out.Json(new
            {
                versions = versions.Count,
                list = versions.Select(v => new
                {
                    snapshot = v.Snapshot.Created.ToString("yyyy-MM-dd HH:mm"),
                    v.SnapshotPath,
                    size = Out.Size(v.Size),
                    modified = v.Modified.ToString("yyyy-MM-dd HH:mm"),
                    state = v.State switch
                    {
                        VersionState.DeletedNow => "deleted now",
                        VersionState.SameAsCurrent => "same as current",
                        _ => "different from current",
                    },
                }),
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or ArgumentException)
        {
            return Out.Error(ex.Message, "Reading snapshots usually needs Administrator rights.");
        }
    }

    [McpServerTool(Name = "recycle_bin", Title = "List the Recycle Bin", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists deleted items in the current user's Recycle Bin on every drive, newest first, with original location, " +
                 "deletion date and size. To restore, use the Forensics tab in Winhance-FS.")]
    public async Task<string> RecycleBin(
        [Description("Only items whose original path contains this text (optional).")] string? filter = null,
        [Description("Maximum items (default 50).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var items = await forensics.ListRecycleBinAsync(cancellationToken);
        var matching = items
            .Where(i => string.IsNullOrWhiteSpace(filter) || i.OriginalPath.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(i => i.Deleted)
            .ToList();
        return Out.Json(new
        {
            total = items.Count,
            matching = matching.Count,
            totalSize = Out.Size(matching.Sum(i => i.Size)),
            items = matching.Take(Math.Clamp(limit, 1, 500)).Select(i => new
            {
                i.Name,
                i.OriginalPath,
                deleted = i.Deleted.ToString("yyyy-MM-dd HH:mm"),
                size = Out.Size(i.Size),
                type = i.IsFolder ? "folder" : "file",
            }),
        });
    }

    [McpServerTool(Name = "deleted_files", Title = "Deleted files still on a drive", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Lists files deleted from an NTFS, FAT32 or exFAT drive (also emptied from the Recycle Bin or Shift+Deleted) " +
                 "whose entries are still in the drive's file table or folders (or in a FAT32/exFAT disk image file), newest first, with their old path, size, date and whether they can be " +
                 "recovered: 'recoverable', 'partial' (some space reused or blank), 'erased' (an SSD wiped the freed space, " +
                 "common within seconds on SSDs), 'overwritten' or 'unsupported'. Reads the drive directly: needs " +
                 "Administrator rights. Read-only: to recover, use Forensics > Deleted files in Winhance-FS, which saves to " +
                 "another drive.")]
    public async Task<string> DeletedFiles(
        [Description("Drive to read, e.g. \"C:\\\\\" or \"E:\", or the full path of a FAT32/exFAT disk image file.")] string drive,
        [Description("Only files whose name or old path contains this text (optional).")] string? filter = null,
        [Description("Also list files whose space was entirely reused (default false).")] bool includeOverwritten = false,
        [Description("Maximum files (default 50).")] int limit = 50,
        CancellationToken cancellationToken = default)
    {
        var scan = await deletedFiles.ScanAsync(
            drive,
            new DeletedFileScanOptions { Query = filter?.Trim() ?? string.Empty, Limit = Math.Clamp(limit, 1, 1000), IncludeOverwritten = includeOverwritten },
            null,
            cancellationToken);
        if (!scan.Success)
        {
            return Out.Error(scan.Error!, "Reading a drive's file table needs Administrator rights and an NTFS, FAT32 or exFAT drive.");
        }

        return Out.Json(new
        {
            drive = scan.Drive,
            matching = scan.Total,
            shown = scan.Files.Count,
            recordsRead = scan.RecordsScanned,
            files = scan.Files.Select(f => new
            {
                f.Name,
                f.Path,
                deleted = f.FolderDeleted ? "with its folder" : null,
                modified = f.Modified?.ToString("yyyy-MM-dd HH:mm"),
                size = Out.Size(f.Size),
                recovery = f.Verdict.ToString().ToLowerInvariant(),
                why = f.Reason,
            }),
        });
    }
}

/// <summary>Search inside files: reads the content index the Winhance-FS app builds. Never builds it.</summary>
[McpServerToolType]
public sealed class ContentTools(IContentSearchService content)
{
    [McpServerTool(Name = "search_file_contents", Title = "Search inside files", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Finds files by the words inside them: documents (Word, Excel, PowerPoint, old and new, OpenDocument, PDF, " +
                 "RTF, HTML, EPUB), text, notes and code, mail (.eml, Outlook .msg), the file names inside zip archives, " +
                 "photo details (camera, date taken, title), music and video tags, and pictures or scanned PDFs read with " +
                 "Windows' on-device OCR. Searches the " +
                 "folders the user indexed in the Winhance-FS app (File Manager > Search > Inside files); it does not build " +
                 "or change the index. All words must appear (in the file or its name); put \"exact phrases\" in quotes; a word " +
                 "of 3+ letters also matches longer words starting with it. The search_files syntax works here too: " +
                 "'invoice OR receipt', !word or NOT word, ext:pdf, folder:C:\\Docs, size:<1mb, dm:7d. Returns paths with a " +
                 "snippet around the match.")]
    public async Task<string> SearchFileContents(
        [Description("Words to find, e.g. 'invoice acme' or '\"rental agreement\" 2026'.")] string query,
        [Description("Only these kinds, comma-separated: text, html, rtf, office, pdf, image, mail, archive, media (default: all).")] string? kinds = null,
        [Description("Only files below this folder (optional).")] string? folder = null,
        [Description("Maximum files to list, 1-200 (default 25).")] int limit = 25,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Out.Error("Give some words to look for.");
        }

        var wanted = new List<ContentKind>();
        foreach (var k in (kinds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Enum.TryParse<ContentKind>(k, true, out var kind))
            {
                return Out.Error($"Unknown kind '{k}'.", "Use text, html, rtf, office, pdf, image, mail, archive or media.");
            }

            wanted.Add(kind);
        }

        var result = await content.SearchAsync(
            new ContentSearchQuery(query) { Kinds = wanted, Folder = folder, Limit = Math.Clamp(limit, 1, 200) },
            cancellationToken);
        if (result.EngineUnavailable)
        {
            return Out.Error(result.Error ?? "The search engine (nexus_core.dll) could not be loaded.");
        }

        if (!result.HasIndex)
        {
            return Out.Error(
                "There is no index of file contents yet.",
                "In the Winhance-FS app, open File Manager > Search > Inside files, add folders and click Build.");
        }

        if (result.Error != null)
        {
            return Out.Error(result.Error);
        }

        var status = await content.GetStatusAsync(false, cancellationToken);
        return Out.Json(new
        {
            total = result.Total,
            shown = result.Hits.Count,
            indexedFolders = status.Folders,
            indexedFiles = status.Files,
            indexBuilt = status.Built?.ToString("yyyy-MM-dd HH:mm"),
            files = result.Hits.Select(h => new
            {
                h.Path,
                kind = h.Kind.ToString().ToLowerInvariant(),
                size = Out.Size(h.Size),
                modified = h.Modified.ToString("yyyy-MM-dd HH:mm"),
                snippet = h.Snippet,
                note = h.Note,
            }),
        });
    }
}

[McpServerToolType]
public sealed class SystemTools(IMemoryCleanerService memory)
{
    [McpServerTool(Name = "memory_status", Title = "Memory use, hung programs and stuck services", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("How the PC's memory is used (in use, modified, standby cache, free, compressed, committed), the programs " +
                 "using the most memory, programs that are not responding or suspended, services stuck starting or stopping, " +
                 "programs, handle counts or kernel pools that grew steadily over the last 6 hours (leaks found by measurement " +
                 "in the history the app records), " +
                 "and what the Winhance-FS Memory Cleaner suggests cleaning with the memory each would release. Read-only: " +
                 "nothing is ended, trimmed or purged; the user does that in Advanced Tools > Memory Cleaner.")]
    public async Task<string> MemoryStatus(
        [Description("How many of the programs using the most memory to list (default 15).")] int top = 15,
        CancellationToken cancellationToken = default)
    {
        var processesTask = memory.GetProcessesAsync(TimeSpan.FromSeconds(1), cancellationToken);
        var servicesTask = memory.GetServicesAsync(cancellationToken);
        var processes = await processesTask;
        var services = await servicesTask;
        var s = memory.GetSnapshot();
        var suggestions = memory.Suggest(s, processes, services);
        // Leaks are judged from the history the app records (read only here; the MCP server records nothing).
        var to = DateTime.Now;
        var history = MemoryHistoryStore.Read(MemoryHistoryStore.DefaultFolder, to.AddHours(-6), to);
        var leaks = LeakDetector.Find(history);
        string Size(ulong b) => MemoryAdvisor.Format(b);
        return Out.Json(new
        {
            memory = new
            {
                total = Size(s.TotalPhysical),
                inUse = Size(s.InUse),
                loadPercent = Math.Round(s.LoadPercent),
                available = Size(s.AvailablePhysical),
                modified = s.Lists == null ? null : Size(s.Lists.Modified),
                standbyCache = s.Lists == null ? null : Size(s.Lists.Standby),
                free = s.Lists == null ? null : Size(s.Lists.Free + s.Lists.Zero),
                compressed = s.Compressed == 0 ? "off" : Size(s.Compressed),
                committed = $"{Size(s.CommitTotal)} of {Size(s.CommitLimit)}",
                fileCache = Size(s.SystemCache),
                processes = s.ProcessCount,
                pageListsReadable = s.Lists != null,
            },
            topByMemory = processes.OrderByDescending(p => p.PrivateBytes).Take(Math.Clamp(top, 1, 100)).Select(p => new
            {
                name = p.Name,
                pid = p.Id,
                description = p.Description,
                memory = Size(p.PrivateBytes),
                inRam = Size(p.WorkingSet),
                cpuPercent = p.CpuPercent,
                window = p.WindowTitle,
                services = p.Services.Count == 0 ? null : p.Services,
            }),
            notResponding = processes.Where(p => p.NotResponding).Select(p => new { name = p.Name, pid = p.Id, window = p.WindowTitle, memory = Size(p.PrivateBytes) }),
            suspended = processes.Where(p => p.Suspended && p.SessionId > 0).Select(p => new { name = p.Name, pid = p.Id, memory = Size(p.PrivateBytes) }),
            stuckServices = services.Where(x => x.Stuck).Select(x => new { x.Name, x.DisplayName, state = x.State.ToString() }),
            startingOrStopping = services.Where(x => x.Pending && !x.Stuck).Select(x => new { x.Name, x.DisplayName, state = x.State.ToString() }),
            suggestions = suggestions.Select(x => new { kind = x.Kind.ToString(), x.Title, x.Detail, releases = Size(x.Bytes) }),
            leakSuspects = leaks.Select(l => new
            {
                kind = l.Kind.ToString(),
                l.Title,
                l.Detail,
                growthPerHour = l.Kind == LeakKind.Handles ? $"{l.GrowthPerHour:N0} handles" : Size((ulong)Math.Max(0, l.GrowthPerHour)),
                since = l.Since.ToString("yyyy-MM-dd HH:mm"),
                steadiness = l.Steadiness,
            }),
            history = history.System.Count == 0
                ? "No memory history recorded yet (the Winhance-FS app records it in the background while it is open)."
                : $"{history.System.Count} samples over the last 6 hours were checked for leaks.",
        });
    }
}
