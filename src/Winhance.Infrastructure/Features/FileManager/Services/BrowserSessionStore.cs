using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>
/// Keeps the File Browser's tabs in <c>%LOCALAPPDATA%\Winhance\browser-session.json</c> (next to the favorites).
/// Writes go to a temporary file that then replaces the old one, so a crash never leaves a half-written session.
/// </summary>
public sealed class BrowserSessionStore : IBrowserSessionStore
{
    /// <summary>More tabs than this per pane are not restored.</summary>
    public const int MaxTabsPerPane = 30;

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Initializes a new instance of the <see cref="BrowserSessionStore"/> class.</summary>
    /// <param name="path">The session file; defaults to the per-user Winhance folder.</param>
    public BrowserSessionStore(string? path = null)
    {
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "browser-session.json");
    }

    /// <inheritdoc />
    public async Task<BrowserSession?> LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return null;
            }

            await using var stream = File.OpenRead(_path);
            var session = await JsonSerializer.DeserializeAsync<BrowserSession>(stream, Json, cancellationToken).ConfigureAwait(false);
            return session == null ? null : Clean(session);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null; // unreadable or from another version: start fresh
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(BrowserSession session, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(stream, Clean(session), Json, cancellationToken).ConfigureAwait(false);
            }

            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static BrowserSession Clean(BrowserSession session) =>
        new(Clean(session.Left), Clean(session.Right), session.LeftActive);

    private static PaneSession Clean(PaneSession? pane)
    {
        var tabs = (pane?.Tabs ?? Array.Empty<string>())
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Take(MaxTabsPerPane)
            .ToList();
        var selected = tabs.Count == 0 ? 0 : Math.Clamp(pane?.Selected ?? 0, 0, tabs.Count - 1);
        return new PaneSession(tabs, selected);
    }
}
