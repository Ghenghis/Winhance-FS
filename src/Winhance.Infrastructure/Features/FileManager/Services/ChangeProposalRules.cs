using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent.Paths;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>One item as the rules see it: its full path, where it would end up, and what is wrong with it.</summary>
/// <param name="Path">Full path (as given when it could not be made one).</param>
/// <param name="To">For a move, the full folder path; for a rename, the new name; null for the Recycle Bin.</param>
/// <param name="Target">Where it would end up; null for the Recycle Bin or when refused.</param>
/// <param name="IsFolder">Whether the item is a folder.</param>
/// <param name="Problem">Why it cannot be done; null when it can.</param>
public sealed record ProposalItemCheck(string Path, string? To, string? Target, bool IsFolder, string? Problem);

/// <summary>
/// The checks every proposed change passes (plan D8), when the assistant proposes it (MCP server) and again when the
/// user approves it (app): the item exists, it is not a drive, Windows, an installed program or program settings,
/// a folder never goes into itself, a name is never taken twice, and a delete only goes to a Recycle Bin. Shared by
/// the app and the MCP server.
/// </summary>
public static class ChangeProposalRules
{
    /// <summary>Most items one proposal holds.</summary>
    public const int MaxItems = 500;

    private static readonly string[] ReservedNames =
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Checks one item against the file system as it is now (not against the other items of a request).</summary>
    /// <param name="kind">What is proposed.</param>
    /// <param name="path">The item, as given.</param>
    /// <param name="to">For a move, the folder; for a rename, the new name.</param>
    /// <param name="queueFolder">The proposal queue folder (never a target).</param>
    public static ProposalItemCheck CheckItem(ProposedChangeKind kind, string? path, string? to, string? queueFolder = null)
    {
        var full = FullPath(path, out var pathProblem);
        if (full == null)
        {
            return new ProposalItemCheck(path ?? string.Empty, to, null, false, pathProblem);
        }

        var isFolder = Directory.Exists(full);
        if (!isFolder && !File.Exists(full))
        {
            return new ProposalItemCheck(full, to, null, false, "it does not exist");
        }

        var name = Path.GetFileName(full);
        var parent = Path.GetDirectoryName(full);
        var protectedReason = ProtectedSource(full, queueFolder);
        if (protectedReason != null)
        {
            return new ProposalItemCheck(full, to, null, isFolder, protectedReason);
        }

        switch (kind)
        {
            case ProposedChangeKind.Move:
            {
                if (string.IsNullOrWhiteSpace(to))
                {
                    return new ProposalItemCheck(full, to, null, isFolder, "no folder to move it into was given");
                }

                var folder = FullPath(to, out var folderProblem);
                if (folder == null)
                {
                    return new ProposalItemCheck(full, to, null, isFolder, $"the folder: {folderProblem}");
                }

                if (!Directory.Exists(folder))
                {
                    return new ProposalItemCheck(full, folder, null, isFolder, File.Exists(folder) ? $"{folder} is a file, not a folder" : $"the folder {folder} does not exist");
                }

                var destinationReason = ProtectedDestination(folder, queueFolder);
                if (destinationReason != null)
                {
                    return new ProposalItemCheck(full, folder, null, isFolder, $"the folder {folder} is {destinationReason}");
                }

                if (isFolder && IsSameOrInside(folder, full))
                {
                    return new ProposalItemCheck(full, folder, null, isFolder, "a folder cannot be moved into itself");
                }

                if (parent != null && SamePath(parent, folder))
                {
                    return new ProposalItemCheck(full, folder, null, isFolder, "it is already in that folder");
                }

                var target = Path.Combine(folder, name);
                if (File.Exists(target) || Directory.Exists(target))
                {
                    return new ProposalItemCheck(full, folder, target, isFolder, $"name conflict: \"{name}\" already exists in {folder}");
                }

                return new ProposalItemCheck(full, folder, target, isFolder, null);
            }

            case ProposedChangeKind.Rename:
            {
                var newName = to?.Trim() ?? string.Empty;
                var nameProblem = NameProblem(newName);
                if (nameProblem != null)
                {
                    return new ProposalItemCheck(full, to, null, isFolder, nameProblem);
                }

                var target = Path.Combine(parent ?? string.Empty, newName);
                if (string.Equals(target, full, StringComparison.Ordinal))
                {
                    return new ProposalItemCheck(full, newName, target, isFolder, "it already has that name");
                }

                var caseOnly = SamePath(target, full);
                if (!caseOnly && (File.Exists(target) || Directory.Exists(target)))
                {
                    return new ProposalItemCheck(full, newName, target, isFolder, $"name conflict: \"{newName}\" already exists in {parent}");
                }

                return new ProposalItemCheck(full, newName, target, isFolder, null);
            }

            default:
            {
                if (!RecycleBinInfo.Available(full))
                {
                    return new ProposalItemCheck(full, null, null, isFolder, "this drive has no Recycle Bin (a delete there would be permanent)");
                }

                return new ProposalItemCheck(full, null, null, isFolder, null);
            }
        }
    }

    /// <summary>
    /// Checks a whole request: each item (see <see cref="CheckItem"/>), then against the others: an item listed twice,
    /// an item inside another item of the request, two items that would get the same name.
    /// </summary>
    public static (List<ProposalItemCheck> Accepted, List<RefusedChange> Refused) CheckRequest(
        ProposedChangeKind kind, IReadOnlyList<ProposedItem> items, string? queueFolder = null)
    {
        var accepted = new List<ProposalItemCheck>();
        var refused = new List<RefusedChange>();
        if (items.Count > MaxItems)
        {
            refused.AddRange(items.Skip(MaxItems).Select(i => new RefusedChange(i.Path, i.To, $"a proposal holds at most {MaxItems} items")));
            items = items.Take(MaxItems).ToList();
        }

        var checks = items.Select(i => CheckItem(kind, i.Path, i.To, queueFolder)).ToList();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var check in checks)
        {
            if (check.Problem != null)
            {
                refused.Add(new RefusedChange(check.Path, check.To, check.Problem));
                continue;
            }

            if (!seen.Add(check.Path))
            {
                refused.Add(new RefusedChange(check.Path, check.To, "it is listed twice"));
                continue;
            }

            var outer = checks.FirstOrDefault(o => o.Problem == null && o.IsFolder && !SamePath(o.Path, check.Path) && IsSameOrInside(check.Path, o.Path));
            if (outer != null)
            {
                refused.Add(new RefusedChange(check.Path, check.To, $"it is inside {outer.Path}, which is in this request too"));
                continue;
            }

            if (check.Target != null && !targets.Add(check.Target))
            {
                refused.Add(new RefusedChange(check.Path, check.To, $"name conflict: another item of this request would also become {check.Target}"));
                continue;
            }

            accepted.Add(check);
        }

        return (accepted, refused);
    }

    /// <summary>Why a new name cannot be used, or null.</summary>
    public static string? NameProblem(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "no new name was given";
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\') || name.Contains(':'))
        {
            return $"\"{name}\" is not a valid name (it holds \\ / : * ? \" < > | or a control character)";
        }

        if (name is "." or ".." || name.EndsWith('.') || name.EndsWith(' '))
        {
            return $"\"{name}\" is not a valid name (a name cannot end with a dot or a space)";
        }

        var stem = name.Split('.')[0].TrimEnd();
        if (ReservedNames.Contains(stem, StringComparer.OrdinalIgnoreCase))
        {
            return $"\"{name}\" is a name Windows keeps for devices";
        }

        return name.Length > 255 ? "the new name is longer than 255 characters" : null;
    }

    /// <summary>Why an item may not be moved, renamed or deleted, or null. A path through a link counts for the place it leads
    /// to as well: Windows' folder is protected under every name.</summary>
    public static string? ProtectedSource(string full, string? queueFolder = null) =>
        SourceProblem(full, queueFolder) ?? (Behind(full) is { } real && SourceProblem(real, queueFolder) is { } problem ? $"{problem}; a link on the way leads to {real}" : null);

    /// <summary>Why a folder may not receive items, or null. The same goes for links on the way.</summary>
    public static string? ProtectedDestination(string folder, string? queueFolder = null) =>
        ProtectedArea(folder, queueFolder) ?? (Behind(folder, itself: true) is { } real && ProtectedArea(real, queueFolder) is { } problem ? $"{problem} (a link on the way leads to {real})" : null);

    /// <summary>Where an item really is when a junction, folder link or stand-in letter is on the way; null when it is where its
    /// path says, or Windows does not tell.</summary>
    /// <param name="itself">Whether the item is followed too when it is a link: what is put into it lands there. Moved or deleted
    /// is only the link.</param>
    public static string? Behind(string path, bool itself = false)
    {
        for (var at = itself ? path : Path.GetDirectoryName(path); at != null; at = Path.GetDirectoryName(at))
        {
            if (Directory.Exists(at))
            {
                var rest = path.Length > at.Length ? path[at.Length..].TrimStart('\\') : string.Empty;
                return RealPath.Of(at) is { } real && !SamePath(real, at) ? Path.Combine(real.EndsWith(':') ? real + "\\" : real, rest) : null;
            }
        }

        return null;
    }

    private static string? SourceProblem(string full, string? queueFolder)
    {
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || SamePath(root, full))
        {
            return "protected: it is a whole drive";
        }

        var common = ProtectedArea(full, queueFolder);
        if (common != null)
        {
            return "protected: " + common;
        }

        foreach (var folder in PersonalFolders())
        {
            if (SamePath(folder, full))
            {
                return "protected: it is one of Windows' own folders (the folder itself; what is inside can be changed)";
            }
        }

        try
        {
            if ((File.GetAttributes(full) & FileAttributes.System) != 0)
            {
                return "protected: it is marked as a system item";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "it cannot be read";
        }

        return null;
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or lies inside it.</summary>
    public static bool IsSameOrInside(string path, string folder)
    {
        var p = path.TrimEnd('\\', '/');
        var f = folder.TrimEnd('\\', '/');
        return string.Equals(p, f, StringComparison.OrdinalIgnoreCase)
            || p.StartsWith(f + "\\", StringComparison.OrdinalIgnoreCase);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a.TrimEnd('\\', '/'), b.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    private static string? FullPath(string? raw, out string? problem)
    {
        problem = null;
        var text = Environment.ExpandEnvironmentVariables((raw ?? string.Empty).Trim().Trim('"'));
        if (text.Length == 0)
        {
            problem = "no path was given";
            return null;
        }

        if (text.IndexOfAny(new[] { '*', '?' }) >= 0)
        {
            problem = "wildcards are not accepted; give each item's full path";
            return null;
        }

        if (!Path.IsPathFullyQualified(text))
        {
            problem = "give the full path (such as C:\\Users\\Name\\Documents\\file.txt)";
            return null;
        }

        try
        {
            var full = Path.GetFullPath(text);
            if (full.StartsWith(@"\\.\", StringComparison.Ordinal) || full.StartsWith(@"\\?\", StringComparison.Ordinal))
            {
                problem = "give the ordinary path (such as C:\\Users\\Name\\Documents\\file.txt), not Windows' name of a device";
                return null;
            }

            return full.Length > 3 ? full.TrimEnd('\\', '/') : full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            problem = "it is not a valid path";
            return null;
        }
    }

    private static string? ProtectedArea(string full, string? queueFolder)
    {
        var segments = full.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        // System Volume Information, and $Recycle.Bin, $WinREAgent... at the top of a drive.
        if (segments.Skip(1).Any(s => s.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase))
            || (segments.Length > 1 && segments[1].StartsWith('$')))
        {
            return "a Windows system folder";
        }

        if (queueFolder != null && IsSameOrInside(full, queueFolder))
        {
            return "the assistant proposal queue";
        }

        static string Special(Environment.SpecialFolder f) => Environment.GetFolderPath(f);

        foreach (var windows in new[] { Special(Environment.SpecialFolder.Windows), Environment.GetEnvironmentVariable("SystemRoot") })
        {
            if (!string.IsNullOrEmpty(windows) && IsSameOrInside(full, windows))
            {
                return "part of Windows";
            }
        }

        foreach (var programs in new[] { Special(Environment.SpecialFolder.ProgramFiles), Special(Environment.SpecialFolder.ProgramFilesX86), Environment.GetEnvironmentVariable("ProgramW6432") })
        {
            if (!string.IsNullOrEmpty(programs) && IsSameOrInside(full, programs))
            {
                return "an installed program's folder";
            }
        }

        var programData = Special(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrEmpty(programData) && IsSameOrInside(full, programData))
        {
            return "programs' shared data (ProgramData)";
        }

        // Program settings in AppData, except the temporary folder (what is there is the user's to move or delete).
        // (The temporary folder itself is one of the personal folders, never changed as a whole.)
        var temp = Path.GetFullPath(Path.GetTempPath()); // written out: the variable can hold short names (ADMINI~1)
        if (IsSameOrInside(full, temp))
        {
            return null;
        }

        var local = Special(Environment.SpecialFolder.LocalApplicationData);
        var areas = new List<string> { Special(Environment.SpecialFolder.ApplicationData), local };
        if (Path.GetDirectoryName(local) is { } appData && Path.GetFileName(appData).Equals("AppData", StringComparison.OrdinalIgnoreCase))
        {
            areas.Add(appData);
        }

        return areas.Any(a => !string.IsNullOrEmpty(a) && IsSameOrInside(full, a)) ? "programs' settings (AppData)" : null;
    }

    /// <summary>The user's own top folders and the folders that hold them: never moved, renamed or deleted themselves.</summary>
    private static IEnumerable<string> PersonalFolders()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new List<string>
        {
            profile,
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
            Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
            Path.GetTempPath(),
            Environment.GetEnvironmentVariable("OneDrive") ?? string.Empty,
        };
        if (!string.IsNullOrEmpty(profile))
        {
            folders.Add(Path.Combine(profile, "Downloads"));
            folders.Add(Path.GetDirectoryName(profile) ?? string.Empty); // C:\Users
        }

        return folders.Where(f => !string.IsNullOrEmpty(f));
    }
}
