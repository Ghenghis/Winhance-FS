using Winhance.Core.Features.Common.Helpers;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Plan C12: notices for work that finished, one switch per kind, remembered in
/// <c>%LOCALAPPDATA%\Winhance\notices.json</c>. Every kind is on until the user turns it off.
/// </summary>
public sealed class NoticeService : INoticeService
{
    private readonly string _file;
    private readonly HashSet<NoticeKind> _off;
    private readonly object _gate = new();
    private readonly NoticeLog? _log;

    /// <param name="log">Where every posted notice is noted, shown or not (the weekly report reads it).</param>
    /// <summary>Gets <c>notices.json</c> in the app's data folder (which notices are turned off).</summary>
    public static string DefaultFile => Path.Combine(AppDataPaths.Root, "notices.json");

    public NoticeService(string? settingsFile = null, NoticeLog? log = null)
    {
        _log = log;
        _file = settingsFile ?? DefaultFile;
        _off = Load(_file);
    }

    public event EventHandler<Notice>? Posted;

    public IReadOnlyList<NoticeKind> Kinds { get; } = Enum.GetValues<NoticeKind>();

    public bool IsEnabled(NoticeKind kind)
    {
        lock (_gate)
        {
            return !_off.Contains(kind);
        }
    }

    public void SetEnabled(NoticeKind kind, bool enabled)
    {
        lock (_gate)
        {
            if (enabled ? !_off.Remove(kind) : !_off.Add(kind))
            {
                return;
            }

            Save();
        }
    }

    public void Post(Notice notice)
    {
        ArgumentNullException.ThrowIfNull(notice);
        _log?.Add(notice);
        if (IsEnabled(notice.Kind))
        {
            Posted?.Invoke(this, notice);
        }
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(new Settings { Off = _off.Select(k => k.ToString()).OrderBy(k => k).ToList() }));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The choice still holds for this run.
        }
    }

    private static HashSet<NoticeKind> Load(string file)
    {
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Settings>(File.ReadAllText(file)) is { } s)
            {
                return s.Off.Select(k => Enum.TryParse<NoticeKind>(k, out var kind) ? (NoticeKind?)kind : null)
                    .Where(k => k != null).Select(k => k!.Value).ToHashSet();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // A damaged file: every kind is on again.
        }

        return new HashSet<NoticeKind>();
    }

    private sealed class Settings
    {
        public List<string> Off { get; set; } = new();
    }
}
