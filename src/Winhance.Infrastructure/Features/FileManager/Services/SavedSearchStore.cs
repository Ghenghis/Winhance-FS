using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Keeps saved searches in <c>%LOCALAPPDATA%\Winhance\saved-searches.json</c> (next to the favorites and the
/// browser session). The file is small, so it is read once and rewritten on every change, through a temporary file
/// that then replaces the old one.
/// </summary>
public sealed class SavedSearchStore : ISavedSearchStore
{
    /// <summary>More saved searches than this are not kept.</summary>
    public const int MaxSearches = 50;

    /// <summary>Longer queries are not saved.</summary>
    public const int MaxQueryLength = 500;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly ILogService? _log;
    private readonly object _lock = new();
    private List<SavedSearch>? _searches;

    /// <summary>Initializes a new instance of the <see cref="SavedSearchStore"/> class.</summary>
    /// <param name="path">The file; defaults to the per-user Winhance folder.</param>
    /// <param name="log">Optional log.</param>
    public SavedSearchStore(string? path = null, ILogService? log = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "saved-searches.json");
        _log = log;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <inheritdoc />
    public IReadOnlyList<SavedSearch> All
    {
        get
        {
            lock (_lock)
            {
                return Loaded().ToList();
            }
        }
    }

    /// <inheritdoc />
    public bool Contains(string query)
    {
        var key = Key(query);
        lock (_lock)
        {
            return key.Length > 0 && Loaded().Any(s => Key(s.Query) == key);
        }
    }

    /// <inheritdoc />
    public bool Add(string query, string? name = null)
    {
        var text = (query ?? string.Empty).Trim();
        if (text.Length == 0 || text.Length > MaxQueryLength)
        {
            return false;
        }

        lock (_lock)
        {
            var list = Loaded();
            if (list.Any(s => Key(s.Query) == Key(text)))
            {
                return true; // already saved
            }

            if (list.Count >= MaxSearches)
            {
                return false;
            }

            list.Add(new SavedSearch(string.IsNullOrWhiteSpace(name) ? text : name.Trim(), text));
            Persist(list);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <inheritdoc />
    public bool Remove(string query)
    {
        var key = Key(query);
        lock (_lock)
        {
            var list = Loaded();
            if (list.RemoveAll(s => Key(s.Query) == key) == 0)
            {
                return false;
            }

            Persist(list);
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static string Key(string? query) => (query ?? string.Empty).Trim().ToUpperInvariant();

    private List<SavedSearch> Loaded()
    {
        if (_searches != null)
        {
            return _searches;
        }

        _searches = new List<SavedSearch>();
        try
        {
            if (File.Exists(_path))
            {
                var stored = JsonSerializer.Deserialize<List<SavedSearch>>(File.ReadAllText(_path), Json) ?? new List<SavedSearch>();
                foreach (var search in stored.Where(s => s != null && !string.IsNullOrWhiteSpace(s.Query) && s.Query.Length <= MaxQueryLength))
                {
                    if (_searches.Count < MaxSearches && !_searches.Any(s => Key(s.Query) == Key(search.Query)))
                    {
                        _searches.Add(new SavedSearch(string.IsNullOrWhiteSpace(search.Name) ? search.Query.Trim() : search.Name, search.Query.Trim()));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            _log?.Log(LogLevel.Warning, $"Saved searches could not be read from {_path}: {ex.Message}");
        }

        return _searches;
    }

    private void Persist(List<SavedSearch> list)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(list, Json));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Saved searches could not be written to {_path}: {ex.Message}");
        }
    }
}
