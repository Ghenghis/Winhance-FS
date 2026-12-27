using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Storage;

/// <summary>
/// What is known about one Git checkout as a whole (see <see cref="IWorkCoverage"/>), as an answer for each of its files.
/// </summary>
/// <param name="folder">The checkout.</param>
/// <param name="stays">Whether a place is still there when those of the plan are not. Two checkouts in one plan would
/// otherwise each be left out because of the other.</param>
internal sealed partial class CheckoutCoverage(string folder, WorkCoverage work, Func<string, bool> stays)
{
    private static readonly Verdict OnlyFile = new(StorageClass.Unique, "a file of a project that no other known copy has");
    private static readonly Verdict OnlyCommits = new(StorageClass.Unique, "commits or stashes that no other known copy has");
    private static readonly Verdict OnlyProject = new(StorageClass.Unique, "part of a project with work that is nowhere else; no other copy was found");

    private readonly HashSet<string> _files = work.OnlyHere.Where(c => c.Kind is "file" or "asset").Select(c => c.Name.Replace('/', '\\')).ToHashSet(StringComparer.OrdinalIgnoreCase);
    private readonly bool _commits = work.OnlyHere.Any(c => c.Kind is "commits" or "stash");
    private readonly bool _all = work.Decision == CoverageDecision.ProtectUnique && work.OnlyHere.Count == 0;

    private readonly Verdict? _copy = work.Comparisons.Where(c => c.Decision == CoverageDecision.VerifiedCopy).Select(c => c.Other).Prepend(work.CoveredBy).FirstOrDefault(o => o != null && stays(o)) is { } other
        ? new Verdict(StorageClass.VerifiedElsewhere, $"also in {other}, compared byte by byte")
        : null;

    /// <summary>The judgement of a file; null when nothing is known about it.</summary>
    /// <param name="path">Its full path, below the checkout.</param>
    public Verdict? Of(string path, StoredFile file)
    {
        var name = Path.GetRelativePath(folder, path);
        var inGit = (name + "\\").StartsWith(@".git\", StringComparison.OrdinalIgnoreCase);
        return _files.Contains(name) ? OnlyFile
            : _commits && inGit ? OnlyCommits
            : _all ? OnlyProject
            : _copy != null && !file.HasOwnStreams && (inGit ? Objects().IsMatch(name) : !NotCompared().IsMatch(name)) ? _copy
            : null;
    }

    /// <summary>Of a repository's own files, those the comparison reads. Its hooks and settings are not among them.</summary>
    [GeneratedRegex(@"\A\.git\\(lfs\\)?objects\\", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Objects();

    /// <summary>What tools write is not compared with the other place, so it is not called verified: it may be more than
    /// a tool's.</summary>
    [GeneratedRegex(@"(\A|\\)(Library|Temp|Logs|UserSettings|\.godot|\.import|Intermediate|DerivedDataCache|Binaries|bin|obj|node_modules|target|\.gradle|__pycache__|\.pytest_cache|\.mypy_cache|\.venv|\.vs)\\|\.(suo|user|userprefs|pyc|log|tmp|pidb|csproj|sln|slnx)\z|(\A|\\)(Thumbs\.db|desktop\.ini|\.DS_Store)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NotCompared();
}
