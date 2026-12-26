using System;
using System.IO;
using System.Runtime.CompilerServices;
using Winhance.Core.Features.Common.Helpers;

namespace Winhance.Tests;

/// <summary>
/// Moves every data folder of the app (undo records, backups, settings, indexes, logs) to a temporary folder before the
/// first test runs. Without it, tests that use a service with its default folder wrote into the user's own undo history.
/// </summary>
internal static class TestDataRoot
{
    [ModuleInitializer]
    internal static void Use()
    {
        if (Environment.GetEnvironmentVariable(AppDataPaths.DataRootVariable) is { Length: > 0 })
        {
            return;
        }

        var folder = Path.Combine(Path.GetTempPath(), "winhance-tests-" + Guid.NewGuid().ToString("N"));
        Environment.SetEnvironmentVariable(AppDataPaths.DataRootVariable, folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Something still open: Windows clears its temporary folder later.
            }
        };
    }
}
