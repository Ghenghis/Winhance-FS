using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Projects, their copies, and what is only in one of them (WF-13, WF-14, WF-15, WF-19).</summary>
public sealed class ProjectsPage(IVolumeIdentityService volumes, IProjectInventory inventory) : IAgentPage
{
    private readonly ProjectsViewModel _model = new(volumes, inventory) { OpenFolder = path => Task.Run(() => Explorer.OpenFolder(path)) };

    public string TitleKey => "FM_Agent_Projects_Title";

    public int Order => 20;

    public FrameworkElement CreateView() => new AgentProjectsView { DataContext = _model };

    public Task ShownAsync() => _model.ShowAsync();
}
