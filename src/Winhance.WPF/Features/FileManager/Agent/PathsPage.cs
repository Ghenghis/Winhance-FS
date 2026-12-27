using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Paths a moved project left behind (WF-16 to WF-18, WF-46).</summary>
public sealed class PathsPage(IVolumeIdentityService volumes, IPathAudit audit, IRepairQueue repairs) : IAgentPage
{
    private readonly PathsViewModel _model = new(volumes, audit, repairs) { ShowFile = path => Task.Run(() => Explorer.Select(path)) };

    public string TitleKey => "FM_Agent_Paths_Title";

    public int Order => 30;

    public FrameworkElement CreateView() => new AgentPathsView { DataContext = _model };

    public Task ShownAsync() => _model.LoadCommand.ExecuteAsync(null);
}
