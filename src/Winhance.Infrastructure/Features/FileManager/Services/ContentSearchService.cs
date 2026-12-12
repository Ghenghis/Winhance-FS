using Winhance.Core.Features.Common.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Search inside files through the Rust engine (<c>nexus_content_*</c>).</summary>
public sealed class ContentSearchService : IContentSearchService
{
    private static readonly SemaphoreSlim OneBuild = new(1, 1);

    /// <summary>One native search at a time; it is released when the native call ends, not when its caller stops waiting.</summary>
    private static readonly SemaphoreSlim OneSearch = new(1, 1);

    /// <summary>Number of the newest search-as-you-type request (<see cref="ContentSearchQuery.ReplacesPending"/>); such a
    /// request that is not the newest when its turn comes is dropped. Other requests (MCP tools) always run.</summary>
    private static long _latestSearch;
    private readonly ILogService? _log;
    private readonly object _settingsLock = new();
    private volatile bool _building;
    private volatile string? _repairNote;
    private bool _settingsRead;
    private string? _ocrLanguage;
    private IReadOnlyList<string> _savedFolders = Array.Empty<string>();

    public ContentSearchService(ILogService? log = null, string? indexFilePath = null)
    {
        _log = log;
        IndexFilePath = indexFilePath ?? DefaultIndexPath();
    }

    public string IndexFilePath { get; }

    public bool IsBuilding => _building;

    /// <summary>Gets where the settings of the index are kept: beside it (content-index.settings.json), so a test or
    /// UI check with its own index never shares the user's settings.</summary>
    public string SettingsFilePath => Path.ChangeExtension(IndexFilePath, ".settings.json");

    /// <inheritdoc />
    public string? OcrLanguage
    {
        get
        {
            lock (_settingsLock)
            {
                EnsureSettingsRead();
                return _ocrLanguage;
            }
        }
    }

    /// <summary>Gets the folders of the last successful build (plan D14: kept in the settings beside the index, so
    /// an exported and imported setup knows what to index even before an index exists).</summary>
    public IReadOnlyList<string> SavedFolders
    {
        get
        {
            lock (_settingsLock)
            {
                EnsureSettingsRead();
                return _savedFolders;
            }
        }
    }

    /// <inheritdoc />
    public void SetOcrLanguage(string? language)
    {
        var value = string.IsNullOrWhiteSpace(language) ? null : language.Trim();
        lock (_settingsLock)
        {
            EnsureSettingsRead();
            _ocrLanguage = value;
        }

        SaveSettings();
    }

    /// <summary>Remembers the indexed folders (saved only when they changed).</summary>
    internal void SetSavedFolders(IReadOnlyList<string> folders)
    {
        lock (_settingsLock)
        {
            EnsureSettingsRead();
            if (_savedFolders.SequenceEqual(folders, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            _savedFolders = folders.ToArray();
        }

        SaveSettings();
    }

    private void EnsureSettingsRead()
    {
        if (!_settingsRead)
        {
            _settingsRead = true;
            (_ocrLanguage, _savedFolders) = ReadSettings();
        }
    }

    private void SaveSettings()
    {
        string? language;
        IReadOnlyList<string> folders;
        lock (_settingsLock)
        {
            language = _ocrLanguage;
            folders = _savedFolders;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(SettingsFilePath) ?? ".");
            var temp = SettingsFilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(new { ocrLanguage = language, folders }));
            File.Move(temp, SettingsFilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The choice still holds for this session.
            _log?.Log(LogLevel.Warning, $"The content search settings could not be saved to {SettingsFilePath}: {ex.Message}");
        }
    }

    private (string? Language, IReadOnlyList<string> Folders) ReadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return (null, Array.Empty<string>());
            }

            using var doc = JsonDocument.Parse(File.ReadAllText(SettingsFilePath));
            var language = Str(doc.RootElement, "ocrLanguage") is { Length: > 0 } l ? l.Trim() : null;
            var folders = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("folders", out var f) && f.ValueKind == JsonValueKind.Array
                ? f.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).Where(x => x.Length > 0).ToArray()
                : Array.Empty<string>();
            return (language, folders);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _log?.Log(LogLevel.Warning, $"The content search settings could not be read from {SettingsFilePath}: {ex.Message}");
            return (null, Array.Empty<string>());
        }
    }

    /// <summary>The engine's build request (plan D1: with the OCR language picked, when there is one).</summary>
    internal static string BuildRequest(string indexFile, IReadOnlyList<string> folders, bool ocr, string? ocrLanguage) =>
        JsonSerializer.Serialize(new { indexFile, folders, ocr, ocrLanguage, begun = true });

    /// <summary>%LOCALAPPDATA%\Winhance-FS\content-index.bin, or WINHANCE_CONTENT_INDEX (UI tests use their own index).</summary>
    public static string DefaultIndexPath() =>
        Environment.GetEnvironmentVariable("WINHANCE_CONTENT_INDEX") is { Length: > 0 } path
            ? path
            : Path.Combine(AppDataPaths.FsRoot, "content-index.bin");

    public async Task<ContentIndexStatus> GetStatusAsync(bool checkOcr = false, CancellationToken ct = default)
    {
        var request = JsonSerializer.Serialize(new { indexFile = IndexFilePath, checkOcr });
        try
        {
            var json = await Task.Run(() => Call(Native.nexus_content_status(request)), ct).ConfigureAwait(false);
            var status = ParseStatus(json);
            return !status.Exists && _repairNote is { } note ? status with { Error = note } : status;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log?.Log(LogLevel.Error, "nexus_core.dll is missing or out of date for content search", ex);
            return ContentIndexStatus.None(EngineMissing(ex));
        }
    }

    public async Task<ContentBuildResult> BuildAsync(IReadOnlyList<string> folders, bool ocr, IProgress<ContentBuildProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folders);
        var request = BuildRequest(IndexFilePath, folders, ocr, OcrLanguage);
        await OneBuild.WaitAsync(ct).ConfigureAwait(false);
        _building = true;
        try
        {
            // The engine's cancel control is in place before the callback is registered, so a cancel that comes
            // before the build starts is kept, and one from an earlier build cannot reach this one.
            Native.nexus_content_begin();
            using var cancel = ct.Register(Native.nexus_content_cancel);
            using var poll = progress == null
                ? null
                : new Timer(_ => ReportProgress(progress), null, 250, 250);
            var json = await Task.Run(() => Call(Native.nexus_content_build(request)), CancellationToken.None).ConfigureAwait(false);
            var result = ParseBuild(json);
            if (result.Ok)
            {
                _repairNote = null;
                SetSavedFolders(folders);
            }

            if (!result.Ok && !result.Cancelled)
            {
                _log?.Log(LogLevel.Warning, $"Content index build failed: {result.Error}");
            }

            return result;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log?.Log(LogLevel.Error, "nexus_core.dll is missing or out of date for content search", ex);
            return new ContentBuildResult(false, false, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), EngineMissing(ex));
        }
        finally
        {
            _building = false;
            OneBuild.Release();
        }
    }

    public async Task<ContentIndexCheck> CheckIndexAsync(bool setAside, CancellationToken ct = default)
    {
        var request = JsonSerializer.Serialize(new { indexFile = IndexFilePath, setAside });
        try
        {
            var json = await Task.Run(() => Call(Native.nexus_content_check(request)), ct).ConfigureAwait(false);
            var check = ParseCheck(json);
            if (check.MovedTo != null)
            {
                _repairNote = check.Folders.Count > 0
                    ? "The content index was damaged. It was set aside and is being built again from its folders."
                    : "The content index was damaged and was set aside. Choose folders and build it again.";
            }

            return check;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return ContentIndexCheck.Unchecked with { Error = EngineMissing(ex) };
        }
    }

    internal static ContentIndexCheck ParseCheck(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!Bool(r, "ok"))
            {
                return ContentIndexCheck.Unchecked with { Error = Str(r, "error") ?? "The content index could not be checked" };
            }

            return new ContentIndexCheck(
                Str(r, "state") ?? "unchecked",
                Strings(r, "folders"),
                !r.TryGetProperty("ocr", out var o) || o.ValueKind != JsonValueKind.False,
                Long(r, "tempBytesRemoved"),
                Str(r, "movedTo"),
                Str(r, "error"))
            {
                Upgrade = Str(r, "upgrade"),
            };
        }
        catch (JsonException)
        {
            return ContentIndexCheck.Unchecked with { Error = "Unexpected reply from the search engine" };
        }
    }

    private static void ReportProgress(IProgress<ContentBuildProgress> progress)
    {
        try
        {
            using var doc = JsonDocument.Parse(Call(Native.nexus_content_progress()));
            var r = doc.RootElement;
            progress.Report(new ContentBuildProgress(Int(r, "phase"), Long(r, "total"), Long(r, "done")));
        }
        catch (Exception ex) when (ex is JsonException or DllNotFoundException or EntryPointNotFoundException)
        {
            // progress is best effort
        }
    }

    public async Task<ContentSearchResult> SearchAsync(ContentSearchQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            return new ContentSearchResult(Array.Empty<ContentHit>(), 0, Array.Empty<string>(), File.Exists(IndexFilePath), null);
        }

        var request = JsonSerializer.Serialize(new
        {
            indexFile = IndexFilePath,
            query = query.Text,
            kinds = (query.Kinds ?? Array.Empty<ContentKind>()).Select(k => k.ToString().ToLowerInvariant()).ToArray(),
            folder = string.IsNullOrWhiteSpace(query.Folder) ? null : query.Folder,
            limit = Math.Clamp(query.Limit, 1, 5000),
            begun = true,
        });
        var ticket = query.ReplacesPending ? Interlocked.Increment(ref _latestSearch) : 0;
        try
        {
            // Only one native search runs at a time, and of the requests waiting for it only the newest starts:
            // typing does not pile up searches for words already replaced. A cancelled caller also stops the engine.
            await OneSearch.WaitAsync(ct).ConfigureAwait(false);
            if (query.ReplacesPending && ticket != Interlocked.Read(ref _latestSearch))
            {
                OneSearch.Release();
                throw new OperationCanceledException("A newer search replaced this one");
            }

            var work = Task.Run(() =>
            {
                try
                {
                    // The stop flag is fresh before the callback is registered, and the callback is gone before
                    // the next search may begin: a cancel reaches this search only.
                    Native.nexus_content_search_begin();
                    using var stop = ct.Register(Native.nexus_content_search_cancel);
                    return Call(Native.nexus_content_search(request));
                }
                finally
                {
                    OneSearch.Release();
                }
            });

            // A cancelled caller stops waiting; the worker still finishes, frees the reply and lets the next search in.
            var json = await work.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return ParseSearch(json);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _log?.Log(LogLevel.Error, "nexus_core.dll is missing or out of date for content search", ex);
            return ContentSearchResult.Failed(EngineMissing(ex), hasIndex: false) with { EngineUnavailable = true };
        }
    }

    private static string EngineMissing(Exception ex) => ex is DllNotFoundException
        ? "The search engine (nexus_core.dll) is missing"
        : "The search engine (nexus_core.dll) is out of date";

    internal static ContentIndexStatus ParseStatus(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!Bool(r, "ok"))
            {
                return ContentIndexStatus.None(Str(r, "error") ?? "The content index could not be read");
            }

            bool? ocrAvailable = r.TryGetProperty("ocrAvailable", out var oa) && oa.ValueKind is JsonValueKind.True or JsonValueKind.False ? oa.GetBoolean() : null;
            return new ContentIndexStatus(
                Bool(r, "exists"),
                Strings(r, "folders"),
                Int(r, "files"),
                Time(Long(r, "built")),
                !r.TryGetProperty("ocr", out var o) || o.ValueKind != JsonValueKind.False,
                Int(r, "readWithOcr"),
                Int(r, "unreadable"),
                Long(r, "bytes"),
                ocrAvailable,
                Strings(r, "ocrLanguages"),
                Str(r, "damaged") is { } damaged ? damaged : null)
            {
                OcrDefaultLanguage = Str(r, "ocrDefaultLanguage"),
                OcrEngine = Str(r, "ocrEngine"),
                OcrEngineNote = Str(r, "ocrEngineNote"),
            };
        }
        catch (JsonException)
        {
            return ContentIndexStatus.None("Unexpected reply from the search engine");
        }
    }

    internal static ContentBuildResult ParseBuild(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            return new ContentBuildResult(
                Bool(r, "ok"),
                Bool(r, "cancelled"),
                Long(r, "files"),
                Long(r, "read"),
                Long(r, "reused"),
                Long(r, "removed"),
                Long(r, "failed"),
                Long(r, "onlineOnly"),
                Long(r, "ocrRead"),
                r.TryGetProperty("seconds", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 0,
                Strings(r, "problems"),
                Bool(r, "ok") ? null : Str(r, "error") ?? "The index could not be built")
            {
                TooLarge = Long(r, "tooLarge"),
                NoOcrLanguage = Long(r, "noOcrLanguage"),
                Upgraded = Long(r, "upgraded"),
            };
        }
        catch (JsonException)
        {
            return new ContentBuildResult(false, false, 0, 0, 0, 0, 0, 0, 0, 0, Array.Empty<string>(), "Unexpected reply from the search engine");
        }
    }

    /// <inheritdoc />
    public async Task<ContentPreview?> PreviewAsync(string path, string query, int max = 5, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(query))
        {
            return null;
        }

        var request = JsonSerializer.Serialize(new { indexFile = IndexFilePath, path, query, max = Math.Clamp(max, 1, 50) });
        try
        {
            // Reads the one file again (a few milliseconds; a large PDF longer), off the UI thread.
            var json = await Task.Run(() => Call(Native.nexus_content_preview(request)), ct).ConfigureAwait(false);
            return ParsePreview(json);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static ContentPreview? ParsePreview(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!Bool(r, "ok"))
            {
                return null;
            }

            var places = new List<ContentPlace>();
            if (r.TryGetProperty("places", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in list.EnumerateArray())
                {
                    places.Add(new ContentPlace(Str(p, "text") ?? string.Empty, Page(p)));
                }
            }

            return new ContentPreview(places, Int(r, "matches"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static int? Page(JsonElement e) =>
        e.TryGetProperty("page", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) && n > 0 ? n : null;

    internal static ContentSearchResult ParseSearch(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (!Bool(r, "ok"))
            {
                return ContentSearchResult.Failed(Str(r, "error") ?? "The search failed", hasIndex: !Bool(r, "noIndex"));
            }

            var hits = new List<ContentHit>();
            if (r.TryGetProperty("hits", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var h in list.EnumerateArray())
                {
                    hits.Add(new ContentHit(
                        Str(h, "path") ?? string.Empty,
                        Str(h, "name") ?? string.Empty,
                        Long(h, "size"),
                        Modified(h),
                        Enum.TryParse<ContentKind>(Str(h, "kind"), true, out var kind) ? kind : ContentKind.Text,
                        h.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetDouble() : 0,
                        Str(h, "snippet") ?? string.Empty,
                        Str(h, "note"))
                    {
                        Page = Page(h),
                    });
                }
            }

            return new ContentSearchResult(hits, Int(r, "total"), Strings(r, "words"), true, null);
        }
        catch (JsonException)
        {
            return ContentSearchResult.Failed("Unexpected reply from the search engine");
        }
    }

    /// <summary>Signed Unix seconds (negative = before 1970); null, missing or out of range = unknown.</summary>
    private static DateTime Modified(JsonElement hit) =>
        hit.TryGetProperty("modified", out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var unix)
            && unix is >= -62135596800 and <= 253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime
            : DateTime.MinValue;

    private static DateTime? Time(long unix) => unix > 0 ? DateTimeOffset.FromUnixTimeSeconds(unix).LocalDateTime : null;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static long Long(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static int Int(JsonElement e, string name) => (int)Math.Clamp(Long(e, name), int.MinValue, int.MaxValue);

    private static string? Str(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IReadOnlyList<string> Strings(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
            : Array.Empty<string>();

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
        public static extern IntPtr nexus_content_build([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_content_progress();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_content_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_content_begin();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_content_search_begin();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_content_search_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_content_search([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_content_preview([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_content_status([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_content_check([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_free_string(IntPtr text);
    }
}
