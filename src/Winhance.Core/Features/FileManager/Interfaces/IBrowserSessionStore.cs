using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>Saves and restores the File Browser's open tabs, so the browser reopens where it was left.</summary>
public interface IBrowserSessionStore
{
    /// <summary>Loads the last saved session, or null when there is none or it cannot be read.</summary>
    Task<BrowserSession?> LoadAsync(CancellationToken cancellationToken = default);

    /// <summary>Saves the session (replacing the previous one atomically).</summary>
    Task SaveAsync(BrowserSession session, CancellationToken cancellationToken = default);
}

/// <summary>The open tabs of both panes.</summary>
public sealed record BrowserSession(PaneSession Left, PaneSession Right, bool LeftActive);

/// <summary>The open tabs of one pane: their folders and which one is selected.</summary>
public sealed record PaneSession(IReadOnlyList<string> Tabs, int Selected);
