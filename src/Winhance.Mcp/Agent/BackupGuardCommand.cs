using Winhance.Infrastructure.Features.Agent.DriveCare;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Mcp;

/// <summary>
/// <c>Winhance-FS-MCP.exe --check-backup grd-...</c>: the check a user puts before a backup command (agent contract
/// WF-38). It answers with its exit code: 0 the backup may run, 1 it must not. It writes nothing but the guards' log.
/// </summary>
internal static class BackupGuardCommand
{
    public const string Option = "--check-backup";

    /// <summary>The exit code, or null when the program was not started for this.</summary>
    public static int? Run(string[] args)
    {
        var at = Array.IndexOf(args, Option);
        if (at < 0)
        {
            return null;
        }

        var drives = new SystemVolumeObservationSource();
        var volumes = new VolumeIdentityService(drives, new VolumeIdentityStore(), remember: false);
        var verdict = new BackupGuards(volumes, new VolumeHealthService(volumes, drives, new SystemStorageSignals())).Check(at + 1 < args.Length ? args[at + 1] : string.Empty);
        if (verdict.Ok)
        {
            Console.WriteLine("Winhance-FS: the drives of this backup are the right ones.");
            return 0;
        }

        Console.Error.WriteLine("Winhance-FS stopped this backup. No files were written.");
        foreach (var problem in verdict.Problems)
        {
            Console.Error.WriteLine("  " + problem);
        }

        return 1;
    }
}
