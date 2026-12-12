using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>A startup item the watch has seen (its name only: its command, which may hold secrets, is not kept).</summary>
/// <param name="Notified">Its "new startup item" notice was posted (or it was there at the first look, so it never gets one).</param>
public sealed class SeenStartupItem
{
    public string Name { get; set; } = string.Empty;

    public DateTime FirstSeenUtc { get; set; }

    public DateTime LastSeenUtc { get; set; }

    public bool Notified { get; set; }
}

/// <summary>
/// What the startup watch keeps (plan Z12), in <c>%LOCALAPPDATA%\Winhance\startup-watch.json</c> (or
/// <c>WINHANCE_STARTUP_WATCH_FILE</c>), saved through <see cref="SettingsFile"/>: every item seen and whether its notice
/// went out, the last <see cref="MaxBoots"/> boots with each item's cost, and the log of turn-offs, turn-ons and reverts.
/// Not thread-safe: the service holds its lock around every use.
/// </summary>
public sealed class StartupWatchState
{
    /// <summary>Boots kept.</summary>
    public const int MaxBoots = 10;

    /// <summary>Changes kept in the log.</summary>
    public const int MaxChanges = 200;

    /// <summary>An item gone this long is forgotten (and would be new again).</summary>
    public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(365);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    /// <summary>The text last saved or loaded: an unchanged state is not written again (no disk activity for nothing).</summary>
    private string? _saved;

    public int Version { get; set; } = 1;

    /// <summary>When the watch first listed the items: what was there then is not "new".</summary>
    public DateTime? FirstLookUtc { get; set; }

    public Dictionary<string, SeenStartupItem> Seen { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Oldest first.</summary>
    public List<StartupBoot> Boots { get; set; } = new();

    /// <summary>Oldest first.</summary>
    public List<StartupChange> Changes { get; set; } = new();

    /// <summary>Gets <c>WINHANCE_STARTUP_WATCH_FILE</c>, or the file under %LOCALAPPDATA%\Winhance.</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("WINHANCE_STARTUP_WATCH_FILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "startup-watch.json");

    /// <summary>The saved state, or an empty one (no file, or a damaged file with no good copy).</summary>
    public static StartupWatchState Load(string path, ILogService? log = null)
    {
        var state = SettingsFile.Load(path, text => JsonSerializer.Deserialize<StartupWatchState>(text, Json), log) ?? new StartupWatchState();
        state.Seen = new Dictionary<string, SeenStartupItem>(state.Seen ?? new(), StringComparer.OrdinalIgnoreCase);

        // Item keys compare without case everywhere (the file's dictionaries come back case-sensitive).
        state.Boots = (state.Boots ?? new())
            .Where(b => b?.Costs != null)
            .Select(b => b with
            {
                Costs = new Dictionary<string, StartupCost>(b.Costs, StringComparer.OrdinalIgnoreCase),
                Use = b.Use == null ? null : new Dictionary<string, StartupUse>(b.Use, StringComparer.OrdinalIgnoreCase),
            })
            .OrderBy(b => b.SignInUtc)
            .ToList();
        state.Changes ??= new();

        // Counted as saved only when the file holds it: a good copy restored from the backup over a damaged file that
        // could not be replaced is written at the next save.
        var text = JsonSerializer.Serialize(state, Json);
        try
        {
            state._saved = File.Exists(path) && File.ReadAllText(path) == text ? text : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            state._saved = null;
        }

        return state;
    }

    /// <summary>Saves the state when it changed since it was last saved or loaded; throws on failure (the caller reports it).</summary>
    public void Save(string path)
    {
        // What is written is trimmed; the state in memory is trimmed only once that is saved (a failed save drops
        // no undo record).
        var boots = Boots.Skip(Math.Max(0, Boots.Count - MaxBoots)).ToList();
        var changes = Changes.Skip(Math.Max(0, Changes.Count - MaxChanges)).ToList();
        var copy = new StartupWatchState { Version = Version, FirstLookUtc = FirstLookUtc, Seen = Seen, Boots = boots, Changes = changes };
        var text = JsonSerializer.Serialize(copy, Json);
        if (text == _saved && File.Exists(path))
        {
            return;
        }

        SettingsFile.Save(path, text);
        _saved = text;
        if (boots.Count != Boots.Count)
        {
            Boots = boots;
        }

        if (changes.Count != Changes.Count)
        {
            Changes = changes;
        }
    }

    /// <summary>Forgets items not seen for a year.</summary>
    public void Prune(DateTime utcNow)
    {
        foreach (var key in Seen.Where(kv => utcNow - kv.Value.LastSeenUtc > ForgetAfter).Select(kv => kv.Key).ToList())
        {
            Seen.Remove(key);
        }
    }

    /// <summary>The boot that signed in at <paramref name="signInUtc"/> (within a few seconds), if measured.</summary>
    public StartupBoot? BootAt(DateTime signInUtc) =>
        Boots.LastOrDefault(b => (b.SignInUtc - signInUtc).Duration() < TimeSpan.FromSeconds(5));
}
