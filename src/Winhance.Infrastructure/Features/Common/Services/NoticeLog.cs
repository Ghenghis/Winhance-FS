using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>One notice as it was posted (whether or not its kind was turned on).</summary>
public sealed record NoticeLogEntry(DateTime TimeUtc, NoticeKind Kind, string Title, string Message, long? Bytes, int? Items);

/// <summary>
/// Every notice posted in the last 60 days, whether its kind is shown or not, so the weekly report (plan Z14) can
/// count the clean-ups and recoveries of the week and the warnings Space watch gave. Kept in
/// <c>%LOCALAPPDATA%\Winhance\notice-log.json</c> (or the file in <c>WINHANCE_NOTICE_LOG</c>), saved with
/// <see cref="SettingsFile"/>. A few notices a day: the file stays small. Thread-safe.
/// </summary>
public sealed class NoticeLog
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(60);

    /// <summary>At most this many entries are kept (the newest).</summary>
    public const int MaxEntries = 2000;

    private readonly string _path;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _utcNow;
    private readonly object _gate = new();
    private List<NoticeLogEntry>? _entries;

    // Notices added while the file could not be read: kept here (the file is never overwritten without its history).
    private readonly List<NoticeLogEntry> _waiting = new();

    public NoticeLog(string? path = null, ILogService? log = null, Func<DateTime>? utcNow = null)
    {
        _path = path ?? DefaultPath;
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Gets <c>%LOCALAPPDATA%\Winhance\notice-log.json</c>, or the file in <c>WINHANCE_NOTICE_LOG</c>.</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("WINHANCE_NOTICE_LOG") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "notice-log.json");

    /// <summary>Adds a notice and saves the log. A failed save is logged; the entry stays for the next save. When the
    /// file cannot be read (locked), the entry waits in memory and the file is left as it is until it can be.</summary>
    /// <returns>True when the log was saved.</returns>
    public bool Add(Notice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        lock (_gate)
        {
            var now = _utcNow();
            var entry = new NoticeLogEntry(now, notice.Kind, notice.Title, notice.Message, notice.Bytes, notice.Items);
            List<NoticeLogEntry> entries;
            try
            {
                entries = Entries();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _waiting.Add(entry);
                _log?.Log(LogLevel.Warning, $"Notice log: could not read {Path.GetFileName(_path)} ({ex.Message}); the notice is kept until it can be");
                return false;
            }

            entries.AddRange(_waiting);
            _waiting.Clear();
            entries.Add(entry);
            entries.RemoveAll(e => now - e.TimeUtc > Keep);
            if (entries.Count > MaxEntries)
            {
                entries.RemoveRange(0, entries.Count - MaxEntries);
            }

            try
            {
                SettingsFile.Save(_path, JsonSerializer.Serialize(new LogFile { Version = 1, Entries = entries.Select(Stored.From).ToList() }));
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log?.Log(LogLevel.Warning, $"Notice log: could not save {Path.GetFileName(_path)}: {ex.Message}");
                return false;
            }
        }
    }

    /// <summary>The notices posted between two times (UTC), oldest first.</summary>
    public IReadOnlyList<NoticeLogEntry> Between(DateTime fromUtc, DateTime toUtc)
    {
        lock (_gate)
        {
            return Entries().Where(e => e.TimeUtc >= fromUtc && e.TimeUtc <= toUtc).ToList();
        }
    }

    private List<NoticeLogEntry> Entries() =>
        _entries ??= SettingsFile.Load(_path, Parse, _log)?.Entries
            .Select(e => e.ToEntry()).Where(e => e != null).Select(e => e!).OrderBy(e => e.TimeUtc).ToList()
            ?? new List<NoticeLogEntry>();

    private static LogFile? Parse(string text) =>
        JsonSerializer.Deserialize<LogFile>(text) is { Entries: not null } file ? file : null;

    private sealed class LogFile
    {
        public int Version { get; set; }

        public List<Stored> Entries { get; set; } = new();
    }

    /// <summary>An entry as saved: the kind by name (other features add kinds, so numbers would shift; a kind this
    /// version does not know is skipped).</summary>
    private sealed class Stored
    {
        public DateTime TimeUtc { get; set; }

        public string Kind { get; set; } = string.Empty;

        public string Title { get; set; } = string.Empty;

        public string Message { get; set; } = string.Empty;

        public long? Bytes { get; set; }

        public int? Items { get; set; }

        public static Stored From(NoticeLogEntry e) => new()
        {
            TimeUtc = DateTime.SpecifyKind(e.TimeUtc, DateTimeKind.Utc),
            Kind = e.Kind.ToString(),
            Title = e.Title,
            Message = e.Message,
            Bytes = e.Bytes,
            Items = e.Items,
        };

        public NoticeLogEntry? ToEntry() =>
            Enum.TryParse<NoticeKind>(Kind, out var kind) && Enum.IsDefined(kind)
                ? new NoticeLogEntry(DateTime.SpecifyKind(TimeUtc.ToUniversalTime(), DateTimeKind.Utc), kind, Title, Message, Bytes, Items)
                : null;
    }
}
