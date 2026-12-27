using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Winhance.Infrastructure.Features.Agent.Repairs;

namespace Winhance.Infrastructure.Features.AgentApp.Repairs;

/// <summary>Which programs that use a model folder are running (Windows, or a fake in tests). Never starts or ends one.</summary>
public interface IModelRuntimes
{
    /// <param name="store"><see cref="ModelStores.Ollama"/> or <see cref="ModelStores.LmStudio"/>.</param>
    /// <returns>Their process names.</returns>
    IReadOnlyList<string> Running(string store);
}

public sealed class ModelRuntimes : IModelRuntimes
{
    public IReadOnlyList<string> Running(string store)
    {
        var names = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                names.Add(process.ProcessName);
            }
        }

        return names.Where(n => IsOf(store, n)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    internal static bool IsOf(string store, string process) => store == ModelStores.Ollama
        ? process.StartsWith("ollama", StringComparison.OrdinalIgnoreCase)
        : process.Equals("LM Studio", StringComparison.OrdinalIgnoreCase) || process.Equals("lms", StringComparison.OrdinalIgnoreCase) || process.StartsWith("llmster", StringComparison.OrdinalIgnoreCase);
}
