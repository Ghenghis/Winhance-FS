using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// The free-space history of Space watch and when each notice was last posted, kept in
/// <c>%LOCALAPPDATA%\Winhance\space-history.json</c> (30 days, a sample every 30 minutes while the app runs: some
/// 100 KB per drive). Saved with <see cref="SettingsFile"/>: a power cut never leaves half a file, and a damaged file
/// is set aside and the last good copy used.
/// </summary>
public sealed class SpaceHistory
{
    public static readonly TimeSpan Keep = TimeSpan.FromDays(30);

    /// <summary>A notice of one kind for one drive or folder is posted at most this often.</summary>
    public static readonly TimeSpan NoticeEvery = TimeSpan.FromDays(1);

    /// <summary>Samples closer than this are not kept (the app was restarted).</summary>
    public static readonly TimeSpan MinSpacing = TimeSpan.FromMinutes(5);

    /// <summary>Most samples kept per drive (30 days at one every 30 minutes, twice over for safety).</summary>
    public const int MaxSamplesPerDrive = 30 * 48 * 2;

    /// <summary>Gets <c>%LOCALAPPDATA%\Winhance\space-history.json</c>, or the file in <c>WINHANCE_SPACE_HISTORY</c> (UI sweeps
    /// keep their own).</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("WINHANCE_SPACE_HISTORY") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "space-history.json");

    /// <summary>Samples per drive root, oldest first.</summary>
    public Dictionary<string, List<SpaceSample>> Drives { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>When a notice was last posted (UTC), per key ("drive:C:\", "folder:d:\downloads").</summary>
    public Dictionary<string, DateTime> Notified { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Adds a sample, unless the drive already has one from the last few minutes.</summary>
    public bool Add(string root, SpaceSample sample)
    {
        if (!Drives.TryGetValue(root, out var list))
        {
            Drives[root] = list = new List<SpaceSample>();
        }

        if (list.Count > 0 && (sample.Time - list[^1].Time).Duration() < MinSpacing)
        {
            return false;
        }

        list.Add(sample);
        if (list.Count > 1 && list[^2].Time > sample.Time)
        {
            list.Sort((a, b) => a.Time.CompareTo(b.Time)); // the clock was set back
        }

        return true;
    }

    /// <summary>Drops samples older than 30 days, drives without samples and notice times older than two days.</summary>
    public void Prune(DateTime now)
    {
        foreach (var root in Drives.Keys.ToList())
        {
            var list = Drives[root];
            list.RemoveAll(s => now - s.Time > Keep);
            if (list.Count > MaxSamplesPerDrive)
            {
                list.RemoveRange(0, list.Count - MaxSamplesPerDrive);
            }

            if (list.Count == 0)
            {
                Drives.Remove(root);
            }
        }

        foreach (var key in Notified.Where(n => now - n.Value > 2 * NoticeEvery).Select(n => n.Key).ToList())
        {
            Notified.Remove(key);
        }
    }

    /// <summary>Whether a notice for <paramref name="key"/> may be posted now (none in the last day; a notice time in
    /// the future, after the clock was set back, does not block).</summary>
    public bool MayNotify(string key, DateTime now) =>
        !Notified.TryGetValue(key, out var last) || now - last >= NoticeEvery || last - now > TimeSpan.FromHours(1);

    public void MarkNotified(string key, DateTime now) => Notified[key] = now;

    public static string DriveKey(string root) => "drive:" + root.ToUpperInvariant();

    public static string FolderKey(string folder) => "folder:" + folder.TrimEnd('\\').ToLowerInvariant();

    /// <summary>The history in <paramref name="path"/>, the last good copy when it is damaged, or an empty one.</summary>
    public static SpaceHistory Load(string path, ILogService? log = null) =>
        SettingsFile.Load(path, Parse, log) ?? new SpaceHistory();

    public void Save(string path) => SettingsFile.Save(path, ToJson());

    /// <summary>Compact JSON: <c>{"version":1,"drives":{"C:\\":[[unixSeconds,free,total],...]},"notified":{"key":unixSeconds}}</c>.</summary>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject();
            w.WriteNumber("version", 1);
            w.WriteStartObject("drives");
            foreach (var (root, list) in Drives.OrderBy(d => d.Key, StringComparer.OrdinalIgnoreCase))
            {
                w.WriteStartArray(root);
                foreach (var s in list)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(new DateTimeOffset(DateTime.SpecifyKind(s.Time, DateTimeKind.Utc)).ToUnixTimeSeconds());
                    w.WriteNumberValue(s.Free);
                    w.WriteNumberValue(s.Total);
                    w.WriteEndArray();
                }

                w.WriteEndArray();
            }

            w.WriteEndObject();
            w.WriteStartObject("notified");
            foreach (var (key, time) in Notified.OrderBy(n => n.Key, StringComparer.OrdinalIgnoreCase))
            {
                w.WriteNumber(key, new DateTimeOffset(DateTime.SpecifyKind(time, DateTimeKind.Utc)).ToUnixTimeSeconds());
            }

            w.WriteEndObject();
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    /// <summary>Reads <see cref="ToJson"/>'s text; throws on text that is not a space history (the file is damaged).</summary>
    public static SpaceHistory? Parse(string text)
    {
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("drives", out var drives) || drives.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var history = new SpaceHistory();
        foreach (var drive in drives.EnumerateObject())
        {
            var list = new List<SpaceSample>();
            foreach (var s in drive.Value.EnumerateArray())
            {
                list.Add(new SpaceSample(
                    DateTimeOffset.FromUnixTimeSeconds(s[0].GetInt64()).UtcDateTime,
                    s[1].GetInt64(),
                    s[2].GetInt64()));
            }

            list.Sort((a, b) => a.Time.CompareTo(b.Time));
            history.Drives[drive.Name] = list;
        }

        if (root.TryGetProperty("notified", out var notified) && notified.ValueKind == JsonValueKind.Object)
        {
            foreach (var n in notified.EnumerateObject())
            {
                history.Notified[n.Name] = DateTimeOffset.FromUnixTimeSeconds(n.Value.GetInt64()).UtcDateTime;
            }
        }

        return history;
    }
}
