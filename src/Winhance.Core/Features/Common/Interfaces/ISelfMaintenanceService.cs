using System;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>What one step of self-maintenance cleared.</summary>
/// <param name="Items">Files or folders removed.</param>
/// <param name="Bytes">Space freed.</param>
/// <param name="Skipped">Items left because they were in use or not accessible (tried again next time).</param>
/// <param name="Problem">Why the step could not run, or null when it ran.</param>
public sealed record SelfMaintenanceStep(int Items, long Bytes, int Skipped, string? Problem)
{
    /// <summary>A step that found nothing to clear.</summary>
    public static SelfMaintenanceStep None { get; } = new(0, 0, 0, null);
}

/// <summary>What a self-maintenance run cleared.</summary>
/// <param name="Ran">When the run ended (UTC).</param>
/// <param name="Items">Items removed by all steps.</param>
/// <param name="Bytes">Space freed by all steps.</param>
/// <param name="Summary">One line: "Cleared 12 old logs (84 MB), 3 leftover temp items (1.2 GB)" or "Nothing to clear".</param>
/// <param name="Logs">Old log files of the app.</param>
/// <param name="Temp">The app's leftovers in the temporary folder.</param>
/// <param name="Index">Damaged and half-written index files set aside by the engine.</param>
/// <param name="Complete">False when the run stopped early (paused, on battery, or the app closing).</param>
public sealed record SelfMaintenanceResult(
    DateTime Ran,
    int Items,
    long Bytes,
    string Summary,
    SelfMaintenanceStep Logs,
    SelfMaintenanceStep Temp,
    SelfMaintenanceStep Index,
    bool Complete);

/// <summary>
/// Self-maintenance (2.3, plan Z15): once a day, while the PC is idle and on mains power, the app clears its own
/// leftovers: old logs, its temporary files and folders, and index files the engine set aside. Never user files,
/// never other programs' files. No window, no question; every action is logged.
/// </summary>
public interface ISelfMaintenanceService
{
    /// <summary>The last run (remembered across starts), or null before the first.</summary>
    SelfMaintenanceResult? Last { get; }

    /// <summary>Raised after each run (on a worker thread).</summary>
    event EventHandler? Changed;

    /// <summary>Runs now, whether or not the PC is idle, on mains power, or the switch is on.</summary>
    Task<SelfMaintenanceResult> RunNowAsync(CancellationToken cancellationToken = default);
}
