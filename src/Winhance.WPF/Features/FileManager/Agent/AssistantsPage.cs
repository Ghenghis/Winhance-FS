using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>The assistants on this PC and their connection to the MCP server (HP-08).</summary>
public sealed class AssistantsPage(IAssistantConnections connections) : IAgentPage
{
    private readonly AssistantsViewModel _model = new(connections) { ShowFile = path => Task.Run(() => Explorer.Select(path)) };

    public string TitleKey => "FM_Agent_Assistants_Title";

    public int Order => 5;

    public FrameworkElement CreateView() => new AgentAssistantsView { DataContext = _model };

    public Task ShownAsync() => _model.LookCommand.ExecuteAsync(null);
}
