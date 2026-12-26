using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Storage plans: what takes the space, what is protected and what may go (WF-20, WF-21, WF-22, WF-24).</summary>
public sealed class StoragePage(IStoragePlanner planner, IStorageCleanup cleanup, IVolumeIdentityService volumes, AssistantProposalPresenter proposals) : IAgentPage
{
    private readonly StorageViewModel _model = new(planner, cleanup, volumes) { OpenProposal = id => proposals.Open("proposal:" + id) };

    public string TitleKey => "FM_Agent_Storage_Title";

    public int Order => 60;

    public FrameworkElement CreateView() => new AgentStorageView { DataContext = _model };

    public Task ShownAsync() => _model.ShowAsync();
}
