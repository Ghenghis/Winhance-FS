using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>
/// Where a project's models, textures, sounds and animations come from, what licence they have, what was changed and
/// what uses them (WF-45). A file in a cache folder is only called spare when the same content is also elsewhere in the
/// project; one that is used, or whose origin is not known, must be kept.
/// </summary>
internal static class AssetCatalog
{
    private const int MaxAssets = 20_000;

    private static readonly string[] LicenceNames = { "LICENSE", "LICENCE", "CREDITS", "ATTRIBUTION", "COPYING", "NOTICE" };

    public static AssetReport Read(ProjectGraph graph, IReadOnlyList<AssetNote> notes, CancellationToken ct)
    {
        var listing = graph.Listing;
        var assets = listing.Files.Select(f => (File: f, Kind: KindOf(f.Extension))).Where(a => a.Kind != null).OrderBy(a => a.File.Generated).Take(MaxAssets + 1).ToList();
        var problem = graph.Problem ?? listing.Links ?? listing.CacheProblem ?? (assets.Count > MaxAssets ? $"The project has more than {MaxAssets:N0} assets; the rest is not listed." : null);
        var licences = listing.Files.Where(f => !f.InCache && f.Relative.Contains('/') && LicenceNames.Any(n => Path.GetFileNameWithoutExtension(f.Name).StartsWith(n, StringComparison.OrdinalIgnoreCase)))
            .GroupBy(f => FolderOf(f.Relative), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().Relative, StringComparer.OrdinalIgnoreCase);
        var known = notes.GroupBy(n => n.File, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
        var bySize = assets.Where(a => !a.File.InCache).ToLookup(a => a.File.Size, a => a.File);

        // Uncompressed pictures of one resolution all have the same size, so a file can be compared with very many others.
        var read = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        string? Fingerprint(string relative)
        {
            if (!read.TryGetValue(relative, out var print))
            {
                ct.ThrowIfCancellationRequested();
                read[relative] = print = ProjectFiles.Fingerprint(Path.Combine(listing.Root, relative.Replace('/', '\\')));
            }

            return print;
        }

        var report = new List<AssetRecord>();
        foreach (var (file, kind) in assets.Take(MaxAssets))
        {
            ct.ThrowIfCancellationRequested();
            var path = Path.Combine(listing.Root, file.Relative.Replace('/', '\\'));
            var note = known.GetValueOrDefault(file.Relative);
            var (source, licence) = note != null && (note.Source.Length > 0 || note.Licence.Length > 0)
                ? (Null(note.Source), Null(note.Licence))
                : Told(listing.Root, path, graph.File(file.Relative + ".license") != null, graph.File(file.Relative + ".meta") != null);
            var used = graph.UsedBy(file.Relative);
            var (kept, why) = Keep(file, used, note != null, problem != null, bySize, Fingerprint);
            report.Add(new AssetRecord(file.Relative, kind!, file.Size)
            {
                Source = source,
                Licence = licence ?? Nearest(file.Relative, licences),
                Changes = Changes(note, Fingerprint),
                UsedBy = used,
                InCache = file.InCache,
                Protected = kept,
                ProtectedBecause = why,
            });
        }

        return new AssetReport(report, problem == null, problem);
    }

    private static (bool Kept, string Why) Keep(ProjectFile file, IReadOnlyList<string> used, bool noted, bool incomplete, ILookup<long, ProjectFile> bySize, Func<string, string?> fingerprint)
    {
        if (!file.InCache)
        {
            return (true, "It is one of the project's own files.");
        }

        if (used.Count > 0)
        {
            return (true, $"It is in a cache folder, but {used[0]}{(used.Count > 1 ? $" and {used.Count - 1} more use" : " uses")} it.");
        }

        if (noted)
        {
            return (true, "It is in a cache folder, but you recorded where it comes from.");
        }

        if (incomplete)
        {
            return (true, "It is in a cache folder, and not every file could be read for what it uses.");
        }

        var hash = bySize[file.Size].Any() ? fingerprint(file.Relative) : null;
        var twin = hash == null || hash.StartsWith("ends-", StringComparison.Ordinal) ? null
            : bySize[file.Size].FirstOrDefault(f => fingerprint(f.Relative) == hash);
        return twin != null
            ? (false, $"The same file is kept at {twin.Relative}, and nothing uses this copy.")
            : (true, "It is in a cache folder, but nothing proves it can be made again.");
    }

    /// <summary>What the file itself, the note beside it or Unity says about its origin.</summary>
    private static (string? Source, string? Licence) Told(string root, string path, bool hasLicence, bool hasMeta)
    {
        string? source = null, licence = null;
        if (hasLicence)
        {
            licence = ToolLocator.Line(path + ".license", "SPDX-License-Identifier:");
            source = ToolLocator.Line(path + ".license", "SPDX-FileCopyrightText:") is { Length: > 0 } by ? "Copyright " + by : null;
        }

        if (hasMeta && source == null && ToolLocator.Line(path + ".meta", "packageName:") is { Length: > 0 } package)
        {
            source = "Unity Asset Store: " + package.Trim('\'', '"');
        }

        // The mark Windows puts on downloads: only the site's name is taken, an address can hold a key.
        if (source == null && ToolPins.FirstLine(path + ":Zone.Identifier") != null
            && (ToolLocator.Line(path + ":Zone.Identifier", "ReferrerUrl=") ?? ToolLocator.Line(path + ":Zone.Identifier", "HostUrl=")) is { } address
            && Uri.TryCreate(address, UriKind.Absolute, out var site) && site.Host.Length > 0)
        {
            source = "Downloaded from " + site.Host;
        }

        return (source, Null(licence));
    }

    /// <summary>The licence file of the folder an asset is in, or of the nearest one above it. The one at the project's top is
    /// for the project itself and says nothing about an asset.</summary>
    private static string? Nearest(string file, Dictionary<string, string> licences)
    {
        for (var folder = FolderOf(file); folder.Length > 0; folder = FolderOf(folder))
        {
            if (licences.TryGetValue(folder, out var licence))
            {
                return "See " + licence;
            }
        }

        return null;
    }

    private static string? Changes(AssetNote? note, Func<string, string?> fingerprint)
    {
        if (note == null)
        {
            return null;
        }

        var changed = note.Fingerprint != null && fingerprint(note.File) != note.Fingerprint;
        return Null(string.Join(' ', new[] { note.Changes, changed ? "The file changed since this was recorded." : string.Empty }.Where(t => t.Length > 0)));
    }

    public static string? KindOf(string extension) =>
        ProjectGraph.Models.Contains(extension) ? "model"
        : ProjectGraph.Textures.Contains(extension) ? "texture"
        : ProjectGraph.Sounds.Contains(extension) ? "sound"
        : ProjectGraph.Animations.Contains(extension) ? "animation"
        : extension == ".uasset" ? "engine"
        : null;

    private static string FolderOf(string file) => file.LastIndexOf('/') is var at and > 0 ? file[..at] : string.Empty;

    private static string? Null(string? text) => string.IsNullOrWhiteSpace(text) ? null : text;
}
