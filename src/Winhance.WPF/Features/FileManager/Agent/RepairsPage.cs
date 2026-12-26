using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Plans to approve, what ran, and undo (WF-23, WF-30, WF-36, WF-37).</summary>
public sealed class RepairsPage(IRepairBroker broker, IRepairQueue queue, ICopyPlanner planner, ModelRelocation models, IVolumeIdentityService volumes, RepairWatchService watch) : IAgentPage
{
    private readonly RepairsViewModel _model = new(broker, queue, planner, models, volumes, watch);

    public string TitleKey => "FM_Agent_Repairs_Title";

    public int Order => 70;

    public FrameworkElement CreateView() => new AgentRepairsView { DataContext = _model };

    public Task ShownAsync() => _model.RefreshCommand.ExecuteAsync(null);
}
