using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Agent;

namespace Winhance.Infrastructure.Features.AgentApp;

/// <summary>
/// Asks the program that holds a file to close (agent contract WF-31), or restarts a service when the plan says so. The
/// program is found again by its number and start time right before; one that shows unsaved work, or that says no, stays
/// open, and the step can be run again later. Nothing is ever forced.
/// </summary>
internal sealed class RequestCloseOperation(IVolumeIdentityService volumes, ILockOwners owners, IProgramCloser closer, TimeSpan patience) : IRepairOperation
{
    public string Name => "request_close";

    public string Title => "Ask a program to close";

    public bool OnByDefault => false;

    public string? Check(RepairPlan plan, RepairStep step) => Look(plan, step, default).Problem;

    public async Task<RepairStepResult> RunAsync(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        var now = Look(plan, step, cancellationToken);
        if (now.Problem != null)
        {
            return RepairStepResult.Refused(now.Problem);
        }

        if (now.Owner is not { } owner)
        {
            return RepairStepResult.Done; // it let go by itself
        }

        if (owner.CanRestart)
        {
            if (await closer.RestartServiceAsync(owner.Service!, cancellationToken).ConfigureAwait(false) is { } problem)
            {
                return RepairStepResult.Refused(problem);
            }
        }
        else if (!closer.AskToClose(owner.ProcessId))
        {
            return RepairStepResult.Refused($"{owner.Name} cannot be asked now: it is waiting for an answer in a window of its own. Answer it there, then run this again.");
        }

        for (var until = DateTime.UtcNow + patience; ;)
        {
            var holds = Holds(now.Path!, owner, cancellationToken);
            if (holds == false)
            {
                return RepairStepResult.Done;
            }

            if (DateTime.UtcNow >= until)
            {
                return RepairStepResult.Refused(holds == null ? $"{owner.Name} was asked, but not everything could be looked at, so it is not certain that it let go. Check it again."
                    : owner.CanRestart
                    ? $"{owner.Name} was restarted, but the file is still in use."
                    : $"{owner.Name} is still open and the file is still in use. It may be asking you to save. Nothing was forced; answer it there, then run this again.");
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    public Task<RepairStepResult> UndoAsync(RepairPlan plan, RepairStep step, RepairStepResult done, CancellationToken cancellationToken) =>
        Task.FromResult(RepairStepResult.Refused("A program that was closed is not started again by Winhance. Open it yourself."));

    /// <summary>Whether that very program (same number, same start) still holds the item or something in it; null when that cannot be seen.</summary>
    private bool? Holds(string path, LockOwner owner, CancellationToken cancellationToken)
    {
        var look = LockScope.Look(owners, path, LockScope.Patience, TimeSpan.Zero, cancellationToken);
        return look.Owners.Any(o => Same(o, owner.ProcessId, owner.Started)) ? true
            : look.Complete && look.Missed == null ? false
            : owners.StartOf(owner.ProcessId) == owner.Started ? null : false; // a program that ended holds nothing
    }

    /// <summary>The step as things are now: the holder to ask, none when the file is free, or why it cannot be done.</summary>
    private (string? Path, LockOwner? Owner, string? Problem) Look(RepairPlan plan, RepairStep step, CancellationToken cancellationToken)
    {
        (string? Path, LockOwner? Owner, string? Problem) No(string problem) => (null, null, problem);

        var service = step.Data.GetValueOrDefault("kind") == "service";
        if (plan.Operation != Name || (!service && step.Data.GetValueOrDefault("kind") != "app")
            || !int.TryParse(step.Data.GetValueOrDefault("pid"), NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
            || !long.TryParse(step.Data.GetValueOrDefault("started"), NumberStyles.None, CultureInfo.InvariantCulture, out var started)
            || !int.TryParse(step.Data.GetValueOrDefault("windows"), NumberStyles.None, CultureInfo.InvariantCulture, out var windows))
        {
            return No("The plan does not name a program.");
        }

        if (plan.Reversible)
        {
            return No(RepairStep.Unlike); // a closed program is not started again
        }

        var (path, _, problem) = AccessTarget.Resolve(volumes, step.Data.GetValueOrDefault("target"), plan.Volumes);
        if (path == null)
        {
            return No(problem!);
        }

        var look = LockScope.Look(owners, path, LockScope.Patience, TimeSpan.Zero, cancellationToken);
        if (!look.Complete)
        {
            return No("Windows does not say who has the file open now. Try again in a moment.");
        }

        if (look.Owners.FirstOrDefault(o => Same(o, pid, started)) is not { } owner)
        {
            return owners.StartOf(pid) is { } other && other != started
                ? No("That program has ended, and Windows gave its number to another program. Check the file again.")
                : look.Owners.Count > 0
                    ? No($"{look.Owners[0].Name} has the file open now, not the program this plan is for. Check the file again.")
                    : look.Missed != null
                        ? No("The program was not found any more, but not everything in the folder could be looked at. Check the folder again.")
                        : (path, null, null);
        }

        // An assistant's server and the app do not always get the same name for a program from Windows.
        if (!new[] { owner.Name, owner.Program, $"Process {pid}" }.Any(n => n != null && step.ReadsLike(AccessDiagnosisService.CloseWords(owner, n, windows, service))))
        {
            return No(RepairStep.Unlike);
        }

        return service
            ? owner.CanRestart ? (path, owner, null) : No(owner.WhyNot ?? "It is not a service that can be restarted.")
            : !owner.CanClose ? No(owner.WhyNot ?? "It cannot be asked to close.")
            : owner.ShowsUnsavedWork ? No($"{owner.Name} shows unsaved work, so it is not asked to close. Save it there first, then run this again.")
            : owner.Windows > windows ? No($"{owner.Name} has {owner.Windows} windows open now, and the plan is for {windows}. All of them would be asked to close, so check the file again.")
            : (path, owner, null);
    }

    private static bool Same(LockOwner owner, int pid, long started) => owner.ProcessId == pid && owner.Started == started;
}
