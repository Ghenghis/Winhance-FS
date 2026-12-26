using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>Where Ollama and LM Studio keep their models unless told otherwise.</summary>
public static class ModelFolders
{
    /// <summary>The ones that are there.</summary>
    public static IReadOnlyList<string> Present()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new[]
            {
                Environment.GetEnvironmentVariable("OLLAMA_MODELS") is { Length: > 0 } chosen && Path.IsPathFullyQualified(chosen) ? chosen : Path.Combine(home, ".ollama", "models"),
                Path.Combine(home, ".lmstudio"),
                Path.Combine(home, ".cache", "lm-studio"),
            }
            .Where(Directory.Exists).ToList();
    }
}
