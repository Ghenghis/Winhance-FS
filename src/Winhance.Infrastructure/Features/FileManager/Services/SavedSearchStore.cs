using Winhance.Core.Features.Common.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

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
    private bool _readFailed;

    /// <summary>Gets <c>saved-searches.json</c> in the app's data folder (saved searches and their alerts).</summary>
    public static string DefaultFile => Path.Combine(AppDataPaths.Root, "saved-searches.json");

    /// <summary>Initializes a new instance of the <see cref="SavedSearchStore"/> class.</summary>
    /// <param name="path">The file; defaults to the per-user Winhance folder.</param>
    /// <param name="log">Optional log.</param>
    public SavedSearchStore(string? path = null, ILogService? log = null)
    {
        _path = path ?? DefaultFile;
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
            if (_readFailed)
            {
                return false; // never replace a file that could not be read
            }

            if (list.Any(s => Key(s.Query) == Key(text)))
            {
                return true; // already saved
            }

            if (list.Count >= MaxSearches)
            {
                return false;
            }

            var candidate = new List<SavedSearch>(list) { new SavedSearch(string.IsNullOrWhiteSpace(name) ? text : name.Trim(), text) };
            if (!Persist(candidate))
            {
                return false;
            }

            _searches = candidate;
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
            if (_readFailed)
            {
                return false;
            }

            var candidate = list.Where(s => Key(s.Query) != key).ToList();
            if (candidate.Count == list.Count || !Persist(candidate))
            {
                return false;
            }

            _searches = candidate;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <inheritdoc />
    public bool SetAlert(string query, bool alert)
    {
        var key = Key(query);
        lock (_lock)
        {
            var list = Loaded();
            if (_readFailed)
            {
                return false;
            }

            var at = list.FindIndex(s => Key(s.Query) == key);
            if (at < 0)
            {
                return false;
            }

            if (list[at].Alert == alert)
            {
                return true;
            }

            var candidate = new List<SavedSearch>(list);
            candidate[at] = candidate[at] with { Alert = alert };
            if (!Persist(candidate))
            {
                return false;
            }

            _searches = candidate;
        }

        _log?.Log(LogLevel.Info, alert ? "Saved search alert turned on" : "Saved search alert turned off");
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    private static string Key(string? query) => (query ?? string.Empty).Trim().ToUpperInvariant();

    /// <summary>
    /// The saved searches, read on first use. A file that exists but cannot be read is not taken as empty: the
    /// read is tried again next time, and changes are refused until it works.
    /// </summary>
    private List<SavedSearch> Loaded()
    {
        if (_searches != null)
        {
            return _searches;
        }

        var loaded = new List<SavedSearch>();
        try
        {
            if (File.Exists(_path))
            {
                var stored = SettingsFile.Load(_path, j => JsonSerializer.Deserialize<List<SavedSearch>>(j, Json), _log) ?? new List<SavedSearch>();
                foreach (var search in stored.Where(s => s != null && !string.IsNullOrWhiteSpace(s.Query) && s.Query.Length <= MaxQueryLength))
                {
                    if (loaded.Count < MaxSearches && !loaded.Any(s => Key(s.Query) == Key(search.Query)))
                    {
                        loaded.Add(new SavedSearch(string.IsNullOrWhiteSpace(search.Name) ? search.Query.Trim() : search.Name, search.Query.Trim()) { Alert = search.Alert });
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Saved searches could not be read from {_path}: {ex.Message}");
            _readFailed = true;
            return loaded; // not cached: tried again next time
        }

        _readFailed = false;
        _searches = loaded;
        return _searches;
    }

    private bool Persist(List<SavedSearch> list)
    {
        try
        {
            SettingsFile.Save(_path, JsonSerializer.Serialize(list, Json));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Saved searches could not be written to {_path}: {ex.Message}");
            return false;
        }
    }
}
