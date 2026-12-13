using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Plan D14: settings export and import (see <see cref="ISettingsTransferService"/>). The export file is a zip:
/// <c>manifest.json</c> (format, version of the app, when, which items) and <c>items/&lt;id&gt;.json</c>, each the
/// settings file as the app saved it. Only the items listed in <see cref="Items"/> are read from a file; anything else
/// in it is ignored, and an entry that is not JSON or is larger than 8 MB is refused before anything is written.
/// </summary>
public sealed class SettingsTransferService : ISettingsTransferService
{
    public const string Format = "winhance-fs-settings";
    public const int FormatVersion = 1;
    public const string BeforeImportSuffix = ".before-import";
    private const long MaxEntryBytes = 8L * 1024 * 1024;

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    private readonly Func<IReadOnlyList<SettingsItem>> _items;
    private readonly ILogService? _log;

    /// <param name="items">What is carried (tests pass their own files); null for the app's settings files, resolved
    /// each time so the data folder in use (portable, overrides) is followed.</param>
    public SettingsTransferService(IReadOnlyList<SettingsItem>? items = null, ILogService? log = null)
    {
        _items = items == null ? DefaultItems : () => items;
        _log = log;
    }

    public IReadOnlyList<SettingsItem> Items => _items();

    /// <summary>The app's settings files (not indexes, catalogs, history, logs or state that only means something on
    /// this PC).</summary>
    public static IReadOnlyList<SettingsItem> DefaultItems() => new[]
    {
        new SettingsItem("automatic-features", "Automatic features, their pause and the tray icon switch", AutomaticFeatures.DefaultFile),
        new SettingsItem("notices", "Which notices are shown", NoticeService.DefaultFile),
        new SettingsItem("saved-searches", "Saved searches and their alerts", SavedSearchStore.DefaultFile),
        new SettingsItem("watch-rules", "Watch folder rules", WatchFolderService.DefaultFile),
        new SettingsItem("folder-rules", "Folder rules (Smart Organizer)", FolderRulesService.DefaultFile),
        new SettingsItem("search-by-meaning", "Search by meaning switched on or off (not the model)", Path.ChangeExtension(ContentSearchService.DefaultIndexPath(), ".meaning.json")),
        new SettingsItem("autopilot", "Memory Autopilot rules and profiles", AutopilotService.DefaultStateFile()),
        new SettingsItem("content-search", "Search inside files: indexed folders and OCR language", Path.ChangeExtension(ContentSearchService.DefaultIndexPath(), ".settings.json")),
        new SettingsItem("memory-cleaner", "Memory Cleaner settings", AppDataPaths.InFsRoot("memory-cleaner.json")),
        new SettingsItem("foreground-boost", "Hold background work while a game is in front", ForegroundWatchService.DefaultSettingsFile()),
        new SettingsItem("update-check", "Check for updates at start", UpdateCheckSetting.DefaultFile),
    };

    public Task<SettingsTransferResult> ExportAsync(string file, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        var written = new List<object>();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file)) ?? ".");
            var temp = file + ".tmp";
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Create))
            {
                foreach (var item in Items)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!File.Exists(item.Path))
                    {
                        continue; // never changed on this PC: the defaults apply there too
                    }

                    var text = File.ReadAllText(item.Path);
                    var entry = zip.CreateEntry($"items/{item.Id}.json", CompressionLevel.Optimal);
                    using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                    {
                        w.Write(text);
                    }

                    written.Add(new { id = item.Id, name = item.Name });
                }

                var manifest = zip.CreateEntry("manifest.json", CompressionLevel.Optimal);
                using var mw = new StreamWriter(manifest.Open(), new UTF8Encoding(false));
                mw.Write(JsonSerializer.Serialize(new
                {
                    format = Format,
                    version = FormatVersion,
                    app = SettingsFile.AppVersion,
                    exportedUtc = DateTime.UtcNow,
                    items = written,
                }, Indented));
            }

            File.Move(temp, file, overwrite: true);
            return new SettingsTransferResult(true, $"Exported {written.Count} setting item(s) to {file}.", written.Count);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Settings export to {file} failed: {ex.Message}");
            return new SettingsTransferResult(false, $"The settings could not be exported: {ex.Message}", 0);
        }
    }, cancellationToken);

    public Task<SettingsImportPlan> PreviewImportAsync(string file, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        try
        {
            var (exported, version, texts) = Read(file);
            var changes = new List<SettingsChange>();
            foreach (var item in Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!texts.TryGetValue(item.Id, out var imported))
                {
                    continue;
                }

                string? current = File.Exists(item.Path) ? File.ReadAllText(item.Path) : null;
                if (current == null)
                {
                    changes.Add(new SettingsChange(item.Id, item.Name, SettingsChangeKind.Added, Differences(null, imported)));
                }
                else if (SameJson(current, imported))
                {
                    changes.Add(new SettingsChange(item.Id, item.Name, SettingsChangeKind.Unchanged, Array.Empty<string>()));
                }
                else
                {
                    changes.Add(new SettingsChange(item.Id, item.Name, SettingsChangeKind.Replaced, Differences(current, imported)));
                }
            }

            return new SettingsImportPlan(file, exported, version, changes, null) { Texts = texts };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException or FormatException)
        {
            return new SettingsImportPlan(file, null, null, Array.Empty<SettingsChange>(), $"The file cannot be imported: {ex.Message}");
        }
    }, cancellationToken);

    public Task<SettingsTransferResult> ImportAsync(SettingsImportPlan plan, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Error != null)
        {
            return new SettingsTransferResult(false, plan.Error, 0);
        }

        // The texts read for the preview: what was shown is what is written, even if the file changed since.
        var texts = plan.Texts ?? Read(plan.SourceFile).Texts;
        var items = Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
        var done = 0;
        var failed = new List<string>();
        foreach (var change in plan.Changes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (change.Kind == SettingsChangeKind.Unchanged || !items.TryGetValue(change.Id, out var item) || !texts.TryGetValue(change.Id, out var text))
            {
                continue;
            }

            try
            {
                if (File.Exists(item.Path))
                {
                    File.Copy(item.Path, item.Path + BeforeImportSuffix, overwrite: true);
                }

                SettingsFile.Save(item.Path, text);
                done++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failed.Add($"{item.Name}: {ex.Message}");
                _log?.Log(LogLevel.Warning, $"Settings import: {item.Path} could not be written: {ex.Message}");
            }
        }

        var message = failed.Count == 0
            ? $"Imported {done} setting item(s). Restart Winhance-FS to use them."
            : $"Imported {done} setting item(s); {failed.Count} could not be written: {string.Join("; ", failed)}";
        return new SettingsTransferResult(failed.Count == 0, message, done);
    }, cancellationToken);

    /// <summary>Reads and checks an export file: the manifest, then each known item (JSON, not too large).</summary>
    private (DateTime? Exported, string? Version, IReadOnlyDictionary<string, string> Texts) Read(string file)
    {
        using var zip = ZipFile.OpenRead(file);
        var manifestEntry = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("it is not a Winhance-FS settings file (no manifest).");
        using var manifest = JsonDocument.Parse(ReadEntry(manifestEntry));
        var root = manifest.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("format", out var format) || format.GetString() != Format)
        {
            throw new InvalidDataException("it is not a Winhance-FS settings file.");
        }

        if (root.TryGetProperty("version", out var v) && v.TryGetInt32(out var version) && version > FormatVersion)
        {
            throw new InvalidDataException($"it was made by a newer Winhance-FS (format {version}); update this one first.");
        }

        DateTime? exported = root.TryGetProperty("exportedUtc", out var e) && e.ValueKind == JsonValueKind.String && e.TryGetDateTime(out var when) ? when : null;
        var app = root.TryGetProperty("app", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in Items)
        {
            var entry = zip.GetEntry($"items/{item.Id}.json");
            if (entry == null)
            {
                continue;
            }

            var text = ReadEntry(entry);
            try
            {
                using var _ = JsonDocument.Parse(text);
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"its \"{item.Name}\" is damaged ({ex.Message}).");
            }

            texts[item.Id] = text;
        }

        return (exported, app, texts);
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxEntryBytes)
        {
            throw new InvalidDataException($"{entry.FullName} is larger than settings ever are.");
        }

        using var r = new StreamReader(entry.Open(), Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static bool SameJson(string a, string b)
    {
        try
        {
            return JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b));
        }
        catch (JsonException)
        {
            return string.Equals(a, b, StringComparison.Ordinal);
        }
    }

    /// <summary>The top-level settings that differ, in words.</summary>
    internal static IReadOnlyList<string> Differences(string? current, string imported)
    {
        JsonObject? now;
        JsonObject? next;
        try
        {
            now = current == null ? new JsonObject() : JsonNode.Parse(current) as JsonObject;
            next = JsonNode.Parse(imported) as JsonObject;
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }

        if (now == null || next == null)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>();
        foreach (var (key, value) in next)
        {
            now.TryGetPropertyValue(key, out var old);
            if (!JsonNode.DeepEquals(old, value))
            {
                list.Add($"{key}: {Short(value)}");
            }
        }

        foreach (var (key, _) in now)
        {
            if (!next.ContainsKey(key))
            {
                list.Add($"{key}: removed");
            }
        }

        return list;
    }

    private static string Short(JsonNode? value)
    {
        var text = value switch
        {
            null => "none",
            JsonArray arr when arr.All(n => n is JsonValue) => string.Join(", ", arr.Select(n => n?.ToString())),
            JsonArray arr => $"{arr.Count} item(s)",
            JsonObject obj => $"{obj.Count} setting(s)",
            _ => value.ToString(),
        };
        return text.Length > 60 ? text[..57] + "..." : text;
    }
}
