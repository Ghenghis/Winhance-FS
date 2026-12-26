using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent;

/// <summary>
/// Reads <c>volumeId:relative/path</c>. The problems it reports never repeat what was given, so that a key or password
/// pasted by mistake goes nowhere.
/// </summary>
internal static class AccessTarget
{
    /// <summary>The longest path Windows can hold.</summary>
    public const int MaxLength = 32_000;

    /// <summary>The volume and the path on it, without a letter; a problem when the text is not one.</summary>
    public static (string VolumeId, string Relative, string? Problem) Parse(string? target)
    {
        var at = target?.IndexOf(':') ?? -1;
        if (at < 2 || target!.Length > MaxLength || target.AsSpan(0, at).IndexOfAnyExcept(IdCharacters) >= 0)
        {
            return (string.Empty, string.Empty, "Give volumeId:relative/path, with a volumeId from volume_list, or a projectId. A path with a drive letter is not accepted: another drive can have that letter tomorrow.");
        }

        var relative = target[(at + 1)..].Replace('/', '\\').TrimEnd('\\');
        return Problem(relative) is { } problem ? (string.Empty, string.Empty, problem) : (target[..at], relative, null);
    }

    /// <summary>A path as <c>volumeId:relative/path</c>.</summary>
    public static string Of(string volumeId, string root, string path) =>
        volumeId + ":" + (Path.GetRelativePath(root, path) is { Length: > 0 } relative && relative != "." ? relative.Replace('\\', '/') : string.Empty);

    /// <summary>Why a path below a drive's root cannot be one; null when it can.</summary>
    public static string? Problem(string relative)
    {
        if (relative.Length == 0)
        {
            return null;
        }

        // Too long a name is a cause to report, not a bad request.
        return relative.Split('\\').Any(part => part.Length <= 255 && ChangeProposalRules.NameProblem(part) != null)
            ? "The path holds a part Windows does not take as a name: empty, \"..\", a device name such as NUL, one of : * ? \" < > |, or a name ending with a dot or a space."
            : null;
    }

    /// <summary>
    /// Where a plan's target is now. The volume must be the one the plan was made for, certain, and still attached as it
    /// was then: a plan never lands on another drive.
    /// </summary>
    /// <param name="undo">The drive may have been unplugged, or the PC restarted, since: what is taken back is compared word
    /// for word first, so it is enough that it is certainly the same drive.</param>
    public static (string? Path, KnownVolume? Volume, string? Problem) Resolve(IVolumeIdentityService volumes, string? target, IReadOnlyDictionary<string, int> planned, bool undo = false)
    {
        var (volumeId, relative, problem) = Parse(target);
        if (problem != null || !planned.TryGetValue(volumeId, out var generation))
        {
            return (null, null, "The plan does not name its file.");
        }

        var volume = volumes.Current().Volumes.FirstOrDefault(v => v.Id == volumeId);
        if (volume?.Root is not { } root)
        {
            return (null, volume, "The drive is not connected.");
        }

        if (volume.Match != VolumeMatch.Unique)
        {
            return (null, volume, volume.Problem ?? "The drive cannot be told from another one.");
        }

        if (!undo && generation != volume.Generation)
        {
            return (null, volume, "The drive was attached again since the plan was made. Check the file again.");
        }

        var path = Path.Combine(root, relative);
        return volumes.WhyNotWritable(path) is { } reason ? (null, volume, char.ToUpperInvariant(reason[0]) + reason[1..] + ".") : (path, volume, null);
    }

    private static readonly System.Buffers.SearchValues<char> IdCharacters =
        System.Buffers.SearchValues.Create("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789._-");
}
