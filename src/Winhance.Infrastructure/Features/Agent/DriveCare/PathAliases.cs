using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Infrastructure.Features.Agent.DriveCare;

/// <summary>Short names for folders, kept as a drive's identity and a path without a letter (see <see cref="IPathAliases"/>).</summary>
public sealed partial class PathAliases(IVolumeIdentityService volumes, string? folder = null) : IPathAliases
{
    private readonly string _file = Path.Combine(folder ?? AgentFiles.Folder("drivecare"), "aliases.json");
    private readonly object _gate = new();

    /// <inheritdoc/>
    public IReadOnlyList<PathAlias> All() => AgentFiles.Read<List<PathAlias>>(_file) ?? new List<PathAlias>();

    /// <inheritdoc/>
    public PathAlias Set(string name, string folder)
    {
        var clean = (name ?? string.Empty).Trim().TrimStart('@');
        if (!NamePattern().IsMatch(clean))
        {
            throw new InvalidOperationException("A short name has letters, digits, '-' and '_' only, at most 40.");
        }

        var full = DrivePaths.Full(folder);
        var volume = DrivePaths.VolumeAt(volumes.Current(), full) ?? throw new InvalidOperationException("The drive that folder is on is not a local drive.");
        if (volume.Match != VolumeMatch.Unique)
        {
            throw new InvalidOperationException(volume.Problem ?? "The drive cannot be told from another one.");
        }

        if (!Directory.Exists(full))
        {
            throw new InvalidOperationException($"{full} does not exist.");
        }

        if (DrivePaths.HasLink(full))
        {
            throw new InvalidOperationException("The path goes through a link to another place. Choose the real folder.");
        }

        var alias = new PathAlias(clean, volume.Id, full[volume.Root!.Length..]);
        lock (_gate)
        {
            AgentFiles.Write(_file, All().Where(a => !IsNamed(a, clean)).Append(alias).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList());
        }

        return alias;
    }

    /// <inheritdoc/>
    public bool Remove(string name)
    {
        lock (_gate)
        {
            var all = All();
            var left = all.Where(a => !IsNamed(a, name.TrimStart('@'))).ToList();
            if (left.Count == all.Count)
            {
                return false;
            }

            AgentFiles.Write(_file, left);
            return true;
        }
    }

    /// <inheritdoc/>
    public AliasTarget Resolve(string path)
    {
        var parts = (path ?? string.Empty).Trim().Replace('/', '\\').Split('\\', 2);
        if (!parts[0].StartsWith('@') || All().FirstOrDefault(a => IsNamed(a, parts[0][1..])) is not { } alias)
        {
            return new AliasTarget(null, $"There is no short name {parts[0]}.");
        }

        var volume = volumes.Current().Volumes.FirstOrDefault(v => v.Id == alias.VolumeId);
        if (volume?.Root is not { } root)
        {
            return new AliasTarget(null, $"@{alias.Name} is on {volume?.DisplayName ?? "a drive that is no longer remembered"}, which is not connected.");
        }

        if (volume.Match != VolumeMatch.Unique)
        {
            return new AliasTarget(null, volume.Problem);
        }

        var rest = parts.Length > 1 ? parts[1] : string.Empty;
        if (rest.Contains(':') || rest.Split('\\').Contains(".."))
        {
            return new AliasTarget(null, "Only a path below the short name's folder can follow it.");
        }

        return new AliasTarget(Path.TrimEndingDirectorySeparator(Path.Combine(root, alias.RelativePath, rest.TrimStart('\\'))), null);
    }

    /// <inheritdoc/>
    public string RootRef(string place)
    {
        var parts = (place ?? string.Empty).Trim().Replace('\\', '/').Split('/', 2);
        return parts[0].StartsWith('@') && All().FirstOrDefault(a => IsNamed(a, parts[0][1..])) is { } alias
            ? $"{alias.VolumeId}:{string.Join('/', new[] { alias.RelativePath.Replace('\\', '/'), parts.Length > 1 ? parts[1] : string.Empty }.Where(p => p.Length > 0))}"
            : place ?? string.Empty;
    }

    private static bool IsNamed(PathAlias alias, string name) => string.Equals(alias.Name, name, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,40}\z")]
    private static partial Regex NamePattern();
}
