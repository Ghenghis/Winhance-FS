using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Why can't I write here? What is wrong, who holds it and the next step (WF-11, WF-12, WF-31, WF-32, WF-35).</summary>
public sealed class AccessPage(IAccessDiagnosis access, IRepairQueue repairs) : IAgentPage
{
    // Windows' own page. The drive is unlocked there; Winhance sees neither the password nor the key.
    private readonly AgentAccessViewModel _model = new(access, repairs) { OpenUnlockPage = () => Process.Start("control.exe", "/name Microsoft.BitLockerDriveEncryption")?.Dispose() };

    public string TitleKey => "FM_Agent_Access_Title";

    public int Order => 40;

    public FrameworkElement CreateView() => new AgentAccessView { DataContext = _model };

    public Task ShownAsync() => Task.CompletedTask;
}
