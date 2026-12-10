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
/// The downloads <see cref="DuplicateWatchService"/> found to be copies (plan Z6), kept in
/// <c>%LOCALAPPDATA%\Winhance\duplicate-downloads.json</c> (or <c>WINHANCE_DUPLICATE_WATCH_FILE</c>) for 30 days.
/// Dismissed entries stay (hidden) until they expire, so the same file is never reported twice. Thread-safe.
/// </summary>
public sealed class DuplicateWatchList
{
    /// <summary>How long an entry is kept.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);

    /// <summary>At most this many entries are kept (the oldest go first).</summary>
    public const int MaxEntries = 500;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _file;
    private readonly ILogService? _log;
    private readonly object _gate = new();
    private readonly List<Entry> _entries;

    public DuplicateWatchList(string? file = null, ILogService? log = null)
    {
        _file = file ?? DefaultFile;
        _log = log;
        _entries = Load(_file, log);
    }

    /// <summary>Gets the default list file: <c>WINHANCE_DUPLICATE_WATCH_FILE</c>, or the one under %LOCALAPPDATA%\Winhance.</summary>
    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("WINHANCE_DUPLICATE_WATCH_FILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "duplicate-downloads.json");

    /// <summary>Gets where the list is saved.</summary>
    public string FilePath => _file;

    /// <summary>Whether this exact file (same path, size and write time) was already recorded, dismissed or not.</summary>
    public bool Knows(string path, long size, DateTime modifiedUtc)
    {
        lock (_gate)
        {
            return _entries.Any(e => Same(e, path, size, modifiedUtc));
        }
    }

    /// <summary>
    /// Records a found copy; false when this exact file is already recorded (so it is never reported twice). An older
    /// entry for the same path (a different file downloaded under the same name) is replaced.
    /// </summary>
    public bool Add(DuplicateDownload found)
    {
        ArgumentNullException.ThrowIfNull(found);
        lock (_gate)
        {
            if (_entries.Any(e => Same(e, found.Path, found.Size, found.ModifiedUtc)))
            {
                return false;
            }

            _entries.RemoveAll(e => string.Equals(e.Path, found.Path, StringComparison.OrdinalIgnoreCase));
            _entries.Add(new Entry
            {
                Path = found.Path,
                Size = found.Size,
                ModifiedUtc = found.ModifiedUtc,
                Copies = found.Copies.ToList(),
                FoundUtc = found.FoundUtc,
            });
            if (_entries.Count > MaxEntries)
            {
                _entries.Sort((a, b) => a.FoundUtc.CompareTo(b.FoundUtc));
                _entries.RemoveRange(0, _entries.Count - MaxEntries);
            }

            return true;
        }
    }

    /// <summary>Hides the entry for <paramref name="path"/>; false when there is none to hide.</summary>
    public bool Dismiss(string path)
    {
        lock (_gate)
        {
            var changed = false;
            foreach (var e in _entries.Where(e => !e.Dismissed && string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase)))
            {
                e.Dismissed = true;
                changed = true;
            }

            return changed;
        }
    }

    /// <summary>The entries not dismissed, newest first.</summary>
    public IReadOnlyList<DuplicateDownload> Visible()
    {
        lock (_gate)
        {
            return _entries.Where(e => !e.Dismissed)
                .OrderByDescending(e => e.FoundUtc)
                .Select(e => new DuplicateDownload(e.Path, e.Size, e.ModifiedUtc, e.Copies.ToList(), e.FoundUtc))
                .ToList();
        }
    }

    /// <summary>
    /// Drops entries older than 30 days and entries whose download is gone; drops copies that are gone, and the entry
    /// when none is left (the download is no longer a copy). True when anything changed.
    /// </summary>
    public bool Prune(DateTime nowUtc, Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        lock (_gate)
        {
            var changed = false;
            foreach (var e in _entries)
            {
                changed |= e.Copies.RemoveAll(c => !exists(c)) > 0;
            }

            changed |= _entries.RemoveAll(e => nowUtc - e.FoundUtc > KeepFor || e.Copies.Count == 0 || !exists(e.Path)) > 0;
            return changed;
        }
    }

    /// <summary>Saves the list safely (atomic replace, last good copy kept); a failure is logged, not thrown.</summary>
    public void Save()
    {
        string text;
        lock (_gate)
        {
            text = JsonSerializer.Serialize(new Stored { Entries = _entries.ToList() }, Json);
        }

        try
        {
            SettingsFile.Save(_file, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Could not save the list of downloads you already have: {ex.Message}");
        }
    }

    private static bool Same(Entry e, string path, long size, DateTime modifiedUtc) =>
        e.Size == size && e.ModifiedUtc == modifiedUtc && string.Equals(e.Path, path, StringComparison.OrdinalIgnoreCase);

    private static List<Entry> Load(string file, ILogService? log)
    {
        try
        {
            var stored = SettingsFile.Load(file, text => JsonSerializer.Deserialize<Stored>(text), log);
            return stored?.Entries?.Where(e => !string.IsNullOrEmpty(e.Path)).Select(e =>
            {
                e.Copies ??= new List<string>();
                return e;
            }).ToList() ?? new List<Entry>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Log(LogLevel.Warning, $"Could not read the list of downloads you already have: {ex.Message}");
            return new List<Entry>();
        }
    }

    private sealed class Stored
    {
        public int Version { get; set; } = 1;

        public List<Entry>? Entries { get; set; }
    }

    private sealed class Entry
    {
        public string Path { get; set; } = string.Empty;

        public long Size { get; set; }

        public DateTime ModifiedUtc { get; set; }

        public List<string> Copies { get; set; } = new();

        public DateTime FoundUtc { get; set; }

        public bool Dismissed { get; set; }
    }
}
