using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Agent.Projects;

/// <summary>A folder that holds a repository, a project or an exported game.</summary>
/// <param name="Engine">The engine project whose project file lies in the folder itself.</param>
internal sealed record FoundPlace(string Folder, bool IsRepository, EngineProject? Engine, PlayerBuild? Build);

/// <param name="IsPartial">Some folders could not be looked through.</param>
/// <param name="LeftOut">What was not looked through and why; links are left out on purpose.</param>
internal sealed record FoundPlaces(IReadOnlyList<FoundPlace> Places, int Folders, bool IsPartial, IReadOnlyList<string> LeftOut);

/// <summary>
/// Looks through folders for repositories, projects and exported games by the names in them. Links, Windows' own
/// folders, the folders tools fill and those that belong to an exported game are not entered. What lies beside or below an
/// exported game is looked at like everything else.
/// </summary>
internal static class ProjectFinder
{
    private static readonly string[] SystemFolders = { "$Recycle.Bin", "System Volume Information", "Windows", "WindowsApps", "Recovery", "$WinREAgent" };

    public static FoundPlaces Find(string root, ReadLimits limits, IAgentJobProgress? progress, Action alive, CancellationToken cancellationToken)
    {
        var places = new List<FoundPlace>();
        var leftOut = new List<string>();
        var (folders, unread, links) = (0, 0, 0);
        var isDrive = Path.GetPathRoot(root)?.TrimEnd('\\').Equals(root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) == true;
        var next = new Stack<string>();
        next.Push(root);
        while (next.TryPop(out var folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (folders >= limits.Folders)
            {
                leftOut.Add($"More than {limits.Folders:N0} folders: the rest was not looked through. Choose a folder further in.");
                break;
            }

            if (++folders % 500 == 0)
            {
                alive();
                progress?.Report(folders, 0, "folders");
            }

            FileSystemInfo[] items;
            try
            {
                items = new DirectoryInfo(ExactPath.For(folder)).EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                alive();
                unread++;
                continue;
            }

            var names = items.Select(i => i.Name).ToList();
            var isRepository = names.Contains(".git", StringComparer.OrdinalIgnoreCase);
            var isBare = !isRepository && names.Contains("HEAD") && names.Contains("objects") && names.Contains("refs") && names.Contains("config");
            var build = isBare ? null : EngineReader.ReadBuild(folder, names);
            var engine = isBare || build != null ? null : EngineReader.Read(folder, names, cancellationToken);
            if (isRepository || isBare || build != null || engine != null)
            {
                places.Add(new FoundPlace(folder, isRepository || isBare, engine, build));
            }

            if (isBare)
            {
                continue;
            }

            foreach (var item in items.OfType<DirectoryInfo>().Reverse())
            {
                if (item.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) || ToolFolders.IsToolFolder(item.Name, names)
                    || build?.Folders.Contains(item.Name, StringComparer.OrdinalIgnoreCase) == true
                    || (isDrive && folders == 1 && SystemFolders.Contains(item.Name, StringComparer.OrdinalIgnoreCase)))
                {
                    continue;
                }

                if (ExactPath.IsLink(item))
                {
                    links++;
                    continue;
                }

                next.Push(Path.Combine(folder, item.Name));
            }
        }

        var isPartial = unread > 0 || leftOut.Count > 0;
        if (unread > 0)
        {
            leftOut.Add($"{unread:N0} folder(s) could not be read.");
        }

        if (links > 0)
        {
            leftOut.Add($"{links:N0} link(s) to other places were not followed.");
        }

        progress?.Report(folders, folders, "folders");
        return new FoundPlaces(places, folders, isPartial, leftOut);
    }
}
