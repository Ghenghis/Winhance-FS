using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Jobs, check results, handoffs and release evidence.</summary>
public sealed class EvidencePage(
    IVolumeIdentityService volumes,
    IAgentJobBoard jobs,
    IEvidenceStore evidence,
    IEvidenceChecks checks,
    IReadBudget budget,
    IHandoffs handoffs,
    IHandoffExchange exchange,
    IHermesBridge hermes,
    IReleaseBundles releases) : IAgentPage
{
    private readonly EvidenceViewModel _model = new(new EvidenceServices(volumes, jobs, evidence, checks, budget, handoffs, exchange, hermes, releases));
    private bool _watching;

    public string TitleKey => "FM_Agent_Evidence_Title";

    public int Order => 80;

    public FrameworkElement CreateView()
    {
        var view = new AgentEvidenceView { DataContext = _model };
        view.IsVisibleChanged += (_, _) => _ = WatchJobsAsync(view);
        return view;
    }

    public Task ShownAsync() => _model.RefreshCommand.ExecuteAsync(null);

    /// <summary>Keeps the job list current while it is on screen.</summary>
    private async Task WatchJobsAsync(FrameworkElement view)
    {
        if (_watching)
        {
            return;
        }

        _watching = true;
        try
        {
            while (view.IsVisible)
            {
                await Task.Delay(_model.HasRunningJobs ? 1000 : 3000);
                await _model.RefreshJobsAsync();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The jobs folder is away; the list is read again when the page is opened.
        }
        finally
        {
            _watching = false;
        }
    }
}
