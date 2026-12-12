using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>A service the optimizer proposes to start only when needed, with a tick box (plan G8).</summary>
public sealed partial class ServiceProposalRow : ObservableObject
{
    public ServiceProposalRow(ServiceProposal proposal)
    {
        Proposal = proposal;
        _isChosen = proposal.Recommended;
    }

    public ServiceProposal Proposal { get; }

    public string Name => Proposal.Name;

    public string DisplayName => Proposal.DisplayName;

    public string Text => $"{Proposal.DisplayName} ({Proposal.Name}): {Proposal.Reason}";

    public string SafeText => ProgramKnowledgeService.VerdictText(Proposal.Knowledge.Verdict, service: true);

    public System.Windows.Media.Brush SafeBrush => MemoryCleanerViewModel.VerdictBrush(Proposal.Knowledge.Verdict);

    /// <summary>What it is, what stops working while it is not running and how to undo, from the knowledge base.</summary>
    public string Explanation => MemoryCleanerViewModel.KnowledgeText(Proposal.Knowledge, "While it is not running").Trim();

    [ObservableProperty]
    private bool _isChosen;

    public override string ToString() => Text;
}

/// <summary>
/// Plan G8: Memory Cleaner → Services → "Services idle for weeks". Lists services that start with Windows but did no
/// work for weeks (from the optimizer's hourly look, which runs with memory history), explains each from the knowledge
/// base, and sets the chosen ones to start only when needed, never disabled. A restore point is made first (or the
/// user is told System Restore is off and asked); Revert all puts back every original start type.
/// </summary>
public partial class MemoryCleanerViewModel
{
    public static readonly int[] IdleWeekChoices = { 2, 3, 4, 6, 8 };

    /// <summary>The service optimizer (set by the app; none in most tests).</summary>
    public IServiceOptimizer? ServiceOptimizer { get; init; }

    public int[] IdleWeekOptions => IdleWeekChoices;

    public bool HasServiceOptimizer => ServiceOptimizer != null;

    public ObservableCollection<ServiceProposalRow> ServiceProposals { get; } = new();

    [ObservableProperty]
    private int _idleWeeks = 3;

    [ObservableProperty]
    private string _optimizerSummary = "Click Find idle services to list services that start with Windows but have done nothing for weeks.";

    [ObservableProperty]
    private string _optimizerChangesText = string.Empty;

    [ObservableProperty]
    private bool _hasOptimizerChanges;

    /// <summary>Gets or sets whether "Services idle for weeks" is open (opening it lists them; nothing is changed).</summary>
    [ObservableProperty]
    private bool _isOptimizerOpen;

    partial void OnIsOptimizerOpenChanged(bool value)
    {
        if (value)
        {
            _ = FindIdleServicesAsync();
        }
    }

    partial void OnIdleWeeksChanged(int value) => _ = FindIdleServicesAsync();

    /// <summary>Starts or stops the hourly look with the memory history switch (the same kind of quiet look).</summary>
    private void UpdateServiceWatch()
    {
        if (ServiceOptimizer == null || !_background)
        {
            return;
        }

        if (IsHistoryEnabled)
        {
            ServiceOptimizer.Start();
        }
        else
        {
            ServiceOptimizer.Stop();
        }
    }

    private void ShowOptimizerChanges()
    {
        var changes = ServiceOptimizer?.Changes ?? Array.Empty<ServiceStartChange>();
        HasOptimizerChanges = changes.Count > 0;
        OptimizerChangesText = changes.Count == 0
            ? string.Empty
            : $"{changes.Count} service(s) set to start only when needed by Winhance-FS: " +
              string.Join(", ", changes.Take(6).Select(c => c.DisplayName)) + (changes.Count > 6 ? $" and {changes.Count - 6} more" : string.Empty) +
              ". Revert all puts back how each started before.";
    }

    /// <summary>Lists the services idle for the chosen number of weeks (nothing is changed).</summary>
    [RelayCommand]
    public Task FindIdleServicesAsync() => ListIdleServicesAsync(keepSummary: false);

    /// <summary>Lists the idle services; after Apply or Revert all, keeps saying what was done.</summary>
    private async Task ListIdleServicesAsync(bool keepSummary)
    {
        if (ServiceOptimizer == null)
        {
            return;
        }

        ShowOptimizerChanges();
        var idle = TimeSpan.FromDays(7 * IdleWeeks);
        try
        {
            var proposals = await ServiceOptimizer.ProposeAsync(idle);
            Dispatch(() =>
            {
                ServiceProposals.Clear();
                foreach (var p in proposals)
                {
                    ServiceProposals.Add(new ServiceProposalRow(p));
                }

                if (keepSummary)
                {
                    return;
                }

                var since = ServiceOptimizer.WatchedSinceUtc;
                var watchedDays = since is { } s ? (int)(Now().ToUniversalTime() - s).TotalDays : 0;
                OptimizerSummary = since == null || watchedDays < 7 * IdleWeeks
                    ? $"Services have been watched for {watchedDays} day(s); services idle for {IdleWeeks} weeks can be found once they have been watched that long" +
                      (IsHistoryEnabled ? "." : " (the hourly look runs while memory history is on).")
                    : proposals.Count == 0
                        ? $"None: every service that starts with Windows did some work in the last {IdleWeeks} weeks, or Windows needs it."
                        : $"{proposals.Count} service(s) start with Windows but did nothing for {IdleWeeks} weeks or more. Ticked ones are safe to start only when needed; read the others first.";
            });
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            OptimizerSummary = $"Services could not be read: {ex.Message}";
        }
    }

    /// <summary>Sets the ticked services to start only when needed, after asking (and a restore point).</summary>
    [RelayCommand]
    public async Task ApplyServiceProposalsAsync()
    {
        if (ServiceOptimizer == null || IsBusy)
        {
            return;
        }

        var chosen = ServiceProposals.Where(r => r.IsChosen).Select(r => r.Proposal).ToList();
        if (chosen.Count == 0)
        {
            OptimizerSummary = "Tick one or more services first.";
            return;
        }

        var list = string.Join("\n", chosen.Take(15).Select(p => $"• {p.DisplayName} ({p.Name})")) + (chosen.Count > 15 ? $"\n• ... and {chosen.Count - 15} more" : string.Empty);
        if (!ClaimAndConfirm("Start only when needed", $"Set {chosen.Count} service(s) to start only when needed? Windows still starts each one when something uses it; none is disabled.\n\n{list}\n\nA restore point is made first, and Revert all puts back how each one started."))
        {
            return;
        }

        try
        {
            StatusMessage = "Making a restore point...";
            var result = await ServiceOptimizer.ApplyAsync(chosen, continueWithoutRestorePoint: false);
            if (result.NeedsConsentWithoutRestorePoint)
            {
                var go = Confirm("No restore point", $"{result.RestorePoint?.Message}\n\nChange the {chosen.Count} service(s) anyway? Revert all still puts every one back.");
                if (!go)
                {
                    OptimizerSummary = "Nothing was changed (no restore point).";
                    StatusMessage = OptimizerSummary;
                    return;
                }

                result = await ServiceOptimizer.ApplyAsync(chosen, continueWithoutRestorePoint: true);
            }

            OptimizerSummary = result.Message + string.Concat(result.Outcomes.Where(o => !o.Succeeded).Take(3).Select(o => " " + o.Message));
            StatusMessage = OptimizerSummary;
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or System.IO.IOException)
        {
            OptimizerSummary = $"Failed: {ex.Message}";
            StatusMessage = OptimizerSummary;
        }
        finally
        {
            IsBusy = false;
        }

        await ListIdleServicesAsync(keepSummary: true);
    }

    /// <summary>Puts back every start type the optimizer changed, after asking.</summary>
    [RelayCommand]
    public async Task RevertAllServiceChangesAsync()
    {
        if (ServiceOptimizer == null || IsBusy)
        {
            return;
        }

        var changes = ServiceOptimizer.Changes;
        if (changes.Count == 0)
        {
            OptimizerSummary = "Nothing to revert: Winhance-FS has not changed how any service starts.";
            return;
        }

        if (!ClaimAndConfirm("Revert all", $"Put back how {changes.Count} service(s) started before Winhance-FS changed them?\n\n" +
                string.Join("\n", changes.Take(15).Select(c => $"• {c.DisplayName}: starts {ServiceOptimizerDescribe(c.Original)}"))))
        {
            return;
        }

        try
        {
            var outcomes = await ServiceOptimizer.RevertAllAsync();
            OptimizerSummary = $"Reverted {outcomes.Count(o => o.Succeeded)} of {outcomes.Count} service(s)." +
                               string.Concat(outcomes.Where(o => !o.Succeeded).Take(3).Select(o => " " + o.Message));
            StatusMessage = OptimizerSummary;
        }
        finally
        {
            IsBusy = false;
        }

        await ListIdleServicesAsync(keepSummary: true);
    }

    private static string ServiceOptimizerDescribe(ServiceStartKind kind) => Winhance.Infrastructure.Features.AdvancedTools.Services.ServiceOptimizer.Describe(kind);
}
