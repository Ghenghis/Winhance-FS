using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.FileManager.ViewModels;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>Drive care: health, speed, sockets, letters, folder mounts and backup guards (WF-09, WF-25 to WF-27, WF-33, WF-34, WF-38).</summary>
public sealed class DriveCarePage : IAgentPage
{
    private readonly DriveCareViewModel _model;

    public DriveCarePage(
        IVolumeIdentityService volumes,
        IVolumeHealth health,
        IPortGuide ports,
        ISpeedTest speeds,
        IDriveUsers users,
        IVolumeFacts facts,
        IPathAliases aliases,
        IBackupGuards guards,
        DriveCareSettings settings,
        EjectOperation eject,
        RestoreLetterOperation letters,
        FolderMountOperation mounts,
        GuardBackupOperation guard,
        IRepairQueue repairs)
    {
        _model = new DriveCareViewModel(volumes, health, ports, speeds, users, facts, aliases, guards, settings, eject, letters, mounts, guard)
        {
            Propose = plan => repairs.ProposeFromApp(plan.Id, plan.Operation),
            OpenFolder = path => Task.Run(() => Explorer.OpenFolder(path)), // its drive may have to spin up
        };
    }

    public string TitleKey => "FM_Agent_DriveCare_Title";

    public int Order => 50;

    public FrameworkElement CreateView() => new AgentDriveCareView { DataContext = _model };

    public Task ShownAsync() => _model.RefreshCommand.ExecuteAsync(null);
}
