using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>One kind of Winhance-FS setting that export and import carry (one settings file of the app).</summary>
/// <param name="Id">Stable id inside the export file ("automatic-features").</param>
/// <param name="Name">What it is, for people ("Automatic features and the tray icon switch").</param>
/// <param name="Path">Where the app keeps it on this PC now (it may not exist yet).</param>
public sealed record SettingsItem(string Id, string Name, string Path);

public enum SettingsChangeKind
{
    /// <summary>This PC has none yet: the imported one is added.</summary>
    Added,

    /// <summary>This PC has a different one: it is replaced (the old one is kept as a .before-import copy).</summary>
    Replaced,

    /// <summary>The same as on this PC: nothing changes.</summary>
    Unchanged,
}

/// <summary>What importing one item would change.</summary>
/// <param name="Details">The settings inside that differ, in words ("folders: C:\Work, D:\Photos").</param>
public sealed record SettingsChange(string Id, string Name, SettingsChangeKind Kind, IReadOnlyList<string> Details);

/// <summary>What an import would do, read before anything is written, so the app can show it and ask first.</summary>
public sealed record SettingsImportPlan(
    string SourceFile,
    DateTime? ExportedUtc,
    string? ExportedByVersion,
    IReadOnlyList<SettingsChange> Changes,
    string? Error)
{
    public bool HasChanges => Error == null && Changes.Any(c => c.Kind != SettingsChangeKind.Unchanged);

    /// <summary>Gets the settings as read for the preview, by item id: the import writes exactly what was shown.</summary>
    public IReadOnlyDictionary<string, string>? Texts { get; init; }

    /// <summary>The changes in words, one line per item that changes, for the question asked before importing.</summary>
    public string Describe()
    {
        if (Error != null)
        {
            return Error;
        }

        var lines = new List<string>();
        foreach (var c in Changes)
        {
            if (c.Kind == SettingsChangeKind.Unchanged)
            {
                continue;
            }

            lines.Add($"• {c.Name}: {(c.Kind == SettingsChangeKind.Added ? "added" : "replaced")}" +
                      (c.Details.Count > 0 ? $" ({string.Join("; ", c.Details.Take(4))}{(c.Details.Count > 4 ? $"; {c.Details.Count - 4} more" : string.Empty)})" : string.Empty));
        }

        var same = Changes.Count(c => c.Kind == SettingsChangeKind.Unchanged);
        if (same > 0)
        {
            lines.Add($"{same} other item(s) are the same as on this PC.");
        }

        return lines.Count == 0 ? "Nothing in the file differs from this PC's settings." : string.Join("\n", lines);
    }
}

public sealed record SettingsTransferResult(bool Ok, string Message, int Items);

/// <summary>
/// Plan D14: exports Winhance-FS's settings to one <c>.winhance-fs-settings</c> file (a zip with a manifest and one
/// entry per settings file) and imports them on another PC or into a portable copy. Indexes, catalogs, history and
/// logs are never part of it. Import is two steps: <see cref="PreviewImportAsync"/> reads the file and says what would
/// change without writing anything; <see cref="ImportAsync"/> writes exactly that, keeping each replaced file as
/// <c>&lt;file&gt;.before-import</c>. Settings take effect when the app starts again.
/// </summary>
public interface ISettingsTransferService
{
    /// <summary>The extension of export files.</summary>
    const string Extension = ".winhance-fs-settings";

    /// <summary>Gets what export and import carry, with where each lives on this PC.</summary>
    IReadOnlyList<SettingsItem> Items { get; }

    Task<SettingsTransferResult> ExportAsync(string file, CancellationToken cancellationToken = default);

    /// <summary>Reads <paramref name="file"/> and compares it with this PC's settings. Writes nothing.</summary>
    Task<SettingsImportPlan> PreviewImportAsync(string file, CancellationToken cancellationToken = default);

    /// <summary>Writes the settings of a plan made by <see cref="PreviewImportAsync"/> (only the items that change).</summary>
    Task<SettingsTransferResult> ImportAsync(SettingsImportPlan plan, CancellationToken cancellationToken = default);
}
