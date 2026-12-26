using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;
using Winhance.Infrastructure.Features.Agent.Projects;

namespace Winhance.Infrastructure.Features.Agent.Paths;

/// <summary>What a Unity project folder still is: something to work on, or only its scripts (agent contract WF-18).</summary>
internal static class UnityProject
{
    public static UnityFacts Read(string root, AssetGraph graph, IReadOnlyCollection<string> hubVersions)
    {
        var version = Lines(root, "ProjectVersion.txt").FirstOrDefault(l => l.StartsWith("m_EditorVersion:", StringComparison.Ordinal))?.Split(':', 2)[1].Trim();

        // Samples copied out of a package are not the project's own work.
        bool Own(string scene) => scene.StartsWith(@"Assets\", StringComparison.OrdinalIgnoreCase) && !scene.StartsWith(@"Assets\Samples\", StringComparison.OrdinalIgnoreCase);
        var (scenes, stubs) = (graph.Scenes.Count(Own), graph.SceneStubs.Count(Own));

        var (all, missing) = (new List<string>(), new List<string>());
        string? path = null;
        foreach (var line in Lines(root, "EditorBuildSettings.asset").Append("- "))
        {
            if (line.StartsWith("- ", StringComparison.Ordinal))
            {
                Add(null);
            }
            else if (line.StartsWith("path:", StringComparison.Ordinal))
            {
                path = line["path:".Length..].Trim().Trim('"', '\'');
            }
            else if (line.StartsWith("guid:", StringComparison.Ordinal))
            {
                Add(line["guid:".Length..].Trim());
            }
        }

        return new UnityFacts(scenes > 0 ? "authoring" : graph.Scripts > 0 ? "scripts_only" : "no_content", version, scenes, stubs, graph.Scripts)
        {
            BuildScenes = all,
            MissingBuildScenes = missing,
            HubVersion = hubVersions.FirstOrDefault(v => version != null && v.Length > 0 && v != version),
        };

        void Add(string? guid)
        {
            if (string.IsNullOrEmpty(path))
            {
                return;
            }

            all.Add(path);
            if (!File.Exists(SharedFile.FullPath(path, root)) && (guid == null || !graph.Has.ContainsKey(guid)))
            {
                missing.Add(path);
            }

            path = null;
        }
    }

    private static IReadOnlyList<string> Lines(string root, string file)
    {
        try
        {
            return File.ReadAllLines(Path.Combine(root, "ProjectSettings", file)).Select(l => l.Trim()).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Array.Empty<string>();
        }
    }
}
