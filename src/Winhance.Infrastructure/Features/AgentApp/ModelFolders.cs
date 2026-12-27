using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Winhance.Infrastructure.Features.Agent.Repairs;
using Winhance.Infrastructure.Features.Agent.Toolchain;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>Where Ollama and LM Studio keep their models.</summary>
public static class ModelFolders
{
    /// <summary>The ones that are there, and the folder the user chose in LM Studio. None lies in another.</summary>
    /// <param name="home">The user's folder; null for this user's.</param>
    public static IReadOnlyList<string> Present(string? home = null)
    {
        home ??= Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var folders = new[]
            {
                Environment.GetEnvironmentVariable("OLLAMA_MODELS") is { Length: > 0 } chosen && Path.IsPathFullyQualified(chosen) ? chosen : Path.Combine(home, ".ollama", "models"),
                Path.Combine(home, ".lmstudio"),
                Path.Combine(home, ".cache", "lm-studio"),
            }
            .Where(f => !ProjectFiles.IsFar(f) && Directory.Exists(f)).Concat(ModelStores.LmStudioFolders(home)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return folders.Where(f => !folders.Exists(o => o.Length < f.Length && VolumeRef.IsBelow(f, o))).ToList();
    }
}
