using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>The outcome of cataloguing one drive.</summary>
public sealed record DriveCatalogBuild(DriveCatalog? Catalog, bool Cancelled, string? Error)
{
    public bool Ok => Catalog != null;
}

/// <summary>
/// The drive catalog files (plan Z7) through the Rust engine (<c>nexus_catalog_*</c>): one name index per drive in
/// <see cref="Folder"/>, named after the volume serial. Shared by the app and the MCP server. Also merges catalog hits
/// with the main index's results.
/// </summary>
public sealed class DriveCatalogStore
{
    private readonly ILogService? _log;

    public DriveCatalogStore(ILogService? log = null, string? folder = null)
    {
        _log = log;
        Folder = folder ?? DefaultFolder();
    }

    public string Folder { get; }

    /// <summary><c>%LOCALAPPDATA%\Winhance-FS\catalogs</c>, or the folder in <c>WINHANCE_FS_CATALOGS</c>.</summary>
    public static string DefaultFolder() =>
        Environment.GetEnvironmentVariable("WINHANCE_FS_CATALOGS") is { Length: > 0 } custom
            ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(custom))
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance-FS", "catalogs");

    /// <summary>Gets a value indicating whether the engine has the catalog calls (checked once).</summary>
    public bool IsAvailable => _available ??= Probe();

    private bool? _available;

    private bool Probe()
    {
        try
        {
            Native.nexus_catalog_progress();
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            _log?.Log(LogLevel.Warning, $"Drive catalogs are off: the search engine is missing or out of date ({ex.Message})");
            return false;
        }
    }

    /// <summary>Catalogues <paramref name="volume"/>. Blocks until done; <paramref name="ct"/> cancels it (the previous
    /// catalog of the drive is kept). One build at a time per process.</summary>
    public DriveCatalogBuild Build(RemovableVolume volume, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(volume);
        var request = JsonSerializer.Serialize(new
        {
            begun = true,
            root = volume.Root,
            folder = Folder,
            serial = volume.Serial,
            label = volume.Label,
            fileSystem = volume.FileSystem,
            totalBytes = volume.TotalBytes,
            freeBytes = volume.FreeBytes,
        });
        Native.nexus_catalog_begin();
        using var cancel = ct.Register(Native.nexus_catalog_cancel);
        if (ct.IsCancellationRequested)
        {
            return new DriveCatalogBuild(null, true, "Cancelled");
        }

        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_build(request)));
        var root = doc.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean())
        {
            return new DriveCatalogBuild(Parse(root), false, null);
        }

        var cancelled = root.TryGetProperty("cancelled", out var c) && c.GetBoolean();
        return new DriveCatalogBuild(null, cancelled, root.TryGetProperty("error", out var e) ? e.GetString() : "The drive could not be catalogued");
    }

    /// <summary>Entries found so far by the running build.</summary>
    public long Progress() => (long)Native.nexus_catalog_progress();

    /// <summary>Every catalog, most recently seen first.</summary>
    public IReadOnlyList<DriveCatalog> List()
    {
        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_list(JsonSerializer.Serialize(new { folder = Folder }))));
        var root = doc.RootElement;
        if (!root.TryGetProperty("catalogs", out var list))
        {
            return Array.Empty<DriveCatalog>();
        }

        return list.EnumerateArray().Select(Parse).ToList();
    }

    /// <summary>Records that the drive was seen connected at <paramref name="whenUtc"/>.</summary>
    public bool Touch(string serial, DateTime whenUtc, string? label = null)
    {
        var request = JsonSerializer.Serialize(new { folder = Folder, serial, lastSeen = new DateTimeOffset(DateTime.SpecifyKind(whenUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(), label });
        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_touch(request)));
        var ok = doc.RootElement.TryGetProperty("ok", out var o) && o.GetBoolean();
        if (!ok)
        {
            _log?.Log(LogLevel.Warning, $"Drive catalog {serial}: last-seen time not saved: {Error(doc.RootElement)}");
        }

        return ok;
    }

    /// <summary>Removes the drive's catalog files.</summary>
    public bool Forget(string serial)
    {
        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_forget(JsonSerializer.Serialize(new { folder = Folder, serial }))));
        var root = doc.RootElement;
        if (!(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            throw new IOException(Error(root));
        }

        return root.GetProperty("removed").GetBoolean();
    }

    /// <summary>Searches every catalog except <paramref name="skipSerials"/>. Hits come back as catalogued (paths on the
    /// root the drive had then, marked not connected); <see cref="Mark"/> says which drives are here now.</summary>
    public NexusSearchResult Search(string query, int limit, NexusSort sort, IReadOnlyCollection<string>? skipSerials = null)
    {
        var request = JsonSerializer.Serialize(new
        {
            folder = Folder,
            query = query ?? string.Empty,
            limit,
            sort = sort.ToString().ToLowerInvariant(),
            skipSerials = skipSerials ?? Array.Empty<string>(),
        });
        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_search(request)));
        var root = doc.RootElement;
        if (!(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            throw new InvalidOperationException(Error(root));
        }

        return ParseHits(root);
    }

    private static NexusSearchResult ParseHits(JsonElement root)
    {
        var results = root.GetProperty("results").EnumerateArray().Select(r => new NexusFileEntry
        {
            Path = r.GetProperty("path").GetString() ?? string.Empty,
            Name = r.GetProperty("name").GetString() ?? string.Empty,
            Folder = r.GetProperty("folder").GetString() ?? string.Empty,
            IsDirectory = r.GetProperty("isDir").GetBoolean(),
            Size = r.GetProperty("size").GetInt64(),
            Modified = r.TryGetProperty("modified", out var m) ? DateTimeOffset.FromUnixTimeSeconds(m.GetInt64()).LocalDateTime : null,
            Rank = r.GetProperty("rank").GetUInt64(),
            Catalog = new DriveCatalogSource(
                r.GetProperty("driveSerial").GetString() ?? string.Empty,
                r.GetProperty("driveLabel").GetString() ?? string.Empty,
                DateTimeOffset.FromUnixTimeSeconds(r.GetProperty("lastSeen").GetInt64()).UtcDateTime,
                false)
            {
                CatalogRoot = r.GetProperty("catalogRoot").GetString() ?? string.Empty,
            },
        }).ToList();
        return new NexusSearchResult(root.GetProperty("total").GetInt64(), root.GetProperty("ms").GetInt64(), results);
    }

    /// <summary>Imports an exported catalog file (plan H8) into <see cref="Folder"/>; the file is only read.</summary>
    public DriveCatalog Import(string file)
    {
        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_import(JsonSerializer.Serialize(new { file, folder = Folder }))));
        var root = doc.RootElement;
        if (!(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            throw new InvalidOperationException(Error(root));
        }

        return Parse(root);
    }

    /// <summary>Searches an exported catalog file read-only (plan H8). Hits are marked as on its drive, not
    /// connected; an empty query sorted by relevance only reads the catalog's description.</summary>
    public (DriveCatalog Catalog, NexusSearchResult Result) SearchFile(string file, string query, int limit, NexusSort sort)
    {
        var request = JsonSerializer.Serialize(new { file, query = query ?? string.Empty, limit, sort = sort.ToString().ToLowerInvariant() });
        using var doc = JsonDocument.Parse(Call(Native.nexus_catalog_search_file(request)));
        var root = doc.RootElement;
        if (!(root.TryGetProperty("ok", out var ok) && ok.GetBoolean()))
        {
            throw new InvalidOperationException(Error(root));
        }

        return (Parse(root.GetProperty("catalog")), ParseHits(root));
    }

    /// <summary>
    /// Marks catalog hits: a hit on a drive connected now (serial → current root in <paramref name="connected"/>) gets
    /// its current path and opens normally (<see cref="NexusFileEntry.Missing"/> when it is no longer there); a hit on
    /// a drive that is away is marked not connected.
    /// </summary>
    public static IReadOnlyList<NexusFileEntry> Mark(IEnumerable<NexusFileEntry> hits, IReadOnlyDictionary<string, string> connected, Func<string, bool>? exists = null)
    {
        exists ??= p => File.Exists(p) || Directory.Exists(p);
        var bySerial = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (serial, root) in connected)
        {
            bySerial.TryAdd(serial, root);
        }

        var output = new List<NexusFileEntry>();
        foreach (var hit in hits)
        {
            if (hit.Catalog is not { } source)
            {
                output.Add(hit);
                continue;
            }

            if (!bySerial.TryGetValue(source.Serial, out var now))
            {
                output.Add(Copy(hit, hit.Path, hit.Folder, missing: false, source with { Connected = false }));
                continue;
            }

            var path = Rebase(hit.Path, source.CatalogRoot, now);
            output.Add(Copy(hit, path, Rebase(hit.Folder, source.CatalogRoot, now), missing: !exists(path), source with { Connected = true }));
        }

        return output;
    }

    /// <summary>Merges main-index results with catalog results by rank (main first on equal rank, and when a rank is
    /// unknown), keeping <paramref name="limit"/>. Totals add up.</summary>
    public static NexusSearchResult Merge(NexusSearchResult main, NexusSearchResult catalogs, int limit)
    {
        if (catalogs.Results.Count == 0 && catalogs.Total == 0)
        {
            return main;
        }

        var merged = main.Results.Select((e, i) => (e, group: 0, i))
            .Concat(catalogs.Results.Select((e, i) => (e, group: 1, i)))
            .OrderBy(x => x.e.Rank ?? (x.group == 0 ? 0UL : ulong.MaxValue))
            .ThenBy(x => x.group)
            .ThenBy(x => x.i)
            .Take(Math.Max(1, limit))
            .Select(x => x.e)
            .ToList();
        return new NexusSearchResult(main.Total + catalogs.Total, Math.Max(main.Milliseconds, catalogs.Milliseconds), merged);
    }

    /// <summary>A catalogued path on the root the drive has now (it may come back under another letter).</summary>
    internal static string Rebase(string path, string then, string now)
    {
        var from = then.TrimEnd('\\');
        var to = now.TrimEnd('\\');
        if (from.Length == 0 || string.Equals(from, to, StringComparison.OrdinalIgnoreCase)
            || !path.StartsWith(from, StringComparison.OrdinalIgnoreCase)
            || (path.Length > from.Length && path[from.Length] != '\\'))
        {
            return path;
        }

        return to + path[from.Length..];
    }

    private static NexusFileEntry Copy(NexusFileEntry e, string path, string folder, bool missing, DriveCatalogSource source) => new()
    {
        Path = path,
        Name = e.Name,
        Folder = folder,
        IsDirectory = e.IsDirectory,
        Size = e.Size,
        Modified = e.Modified,
        Missing = missing,
        Rank = e.Rank,
        Catalog = source,
    };

    internal static DriveCatalog Parse(JsonElement r) => new(
        r.GetProperty("serial").GetString() ?? string.Empty,
        r.TryGetProperty("label", out var l) ? l.GetString() ?? string.Empty : string.Empty,
        r.TryGetProperty("root", out var root) ? root.GetString() ?? string.Empty : string.Empty,
        r.TryGetProperty("fileSystem", out var fs) ? fs.GetString() ?? string.Empty : string.Empty,
        r.TryGetProperty("totalBytes", out var t) ? (long)t.GetUInt64() : 0,
        r.TryGetProperty("freeBytes", out var f) ? (long)f.GetUInt64() : 0,
        r.TryGetProperty("files", out var files) ? (long)files.GetUInt64() : 0,
        r.TryGetProperty("folders", out var folders) ? (long)folders.GetUInt64() : 0,
        DateTimeOffset.FromUnixTimeSeconds(r.TryGetProperty("built", out var b) ? b.GetInt64() : 0).UtcDateTime,
        DateTimeOffset.FromUnixTimeSeconds(r.TryGetProperty("lastSeen", out var s) ? s.GetInt64() : 0).UtcDateTime,
        r.TryGetProperty("method", out var method) ? method.GetString() ?? string.Empty : string.Empty);

    private static string Error(JsonElement root) =>
        root.TryGetProperty("error", out var e) ? e.GetString() ?? "Unknown error" : "Unknown error";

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
        public static extern void nexus_catalog_begin();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_catalog_cancel();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern ulong nexus_catalog_progress();

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_build([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_list([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_search([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_touch([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_forget([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_import([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern IntPtr nexus_catalog_search_file([MarshalAs(UnmanagedType.LPUTF8Str)] string request);

        [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
        public static extern void nexus_free_string(IntPtr text);
    }
}
