using System;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Winhance.Core.Features.Common.Helpers;

namespace Winhance.Tests;

/// <summary>
/// Moves every data folder of the app (undo records, backups, settings, indexes, logs) to a temporary folder before the
/// first test runs. Without it, tests that use a service with its default folder wrote into the user's own undo history.
/// A test run that crashes ends with an error for whoever started it, never with a Windows error box on the screen.
/// </summary>
internal static class TestDataRoot
{
    /// <summary>SEM_FAILCRITICALERRORS, SEM_NOGPFAULTERRORBOX and SEM_NOOPENFILEERRORBOX; programs a test starts inherit them.</summary>
    internal const uint NoErrorBoxes = 0x0001 | 0x0002 | 0x8000;

    [ModuleInitializer]
    internal static void Use()
    {
        _ = SetErrorMode(NoErrorBoxes);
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

    [DllImport("kernel32.dll")]
    internal static extern uint GetErrorMode();

    [DllImport("kernel32.dll")]
    private static extern uint SetErrorMode(uint mode);
}
