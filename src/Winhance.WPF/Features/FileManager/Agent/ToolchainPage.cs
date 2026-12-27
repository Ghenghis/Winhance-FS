using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>A project's gates, feedback, tools, exports, runs and assets (WF-39, WF-42 to WF-45, WF-47 to WF-49).</summary>
public sealed class ToolchainPage(IVolumeIdentityService volumes, IProjectChecks checks, IFeedbackInbox feedback, IProjectSetups setups) : IAgentPage
{
    private readonly ToolchainPageModel _model = new(volumes, checks, feedback, setups) { ShowFile = path => Task.Run(() => Explorer.Select(path)) };

    public string TitleKey => "FM_Agent_Toolchain_Title";

    public int Order => 80;

    public FrameworkElement CreateView() => new AgentToolchainView { DataContext = _model };

    public Task ShownAsync() => _model.LoadCommand.ExecuteAsync(null);
}
