using System.Threading.Tasks;
using System.Windows;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.WPF.Features.Common.Utilities;
using Winhance.WPF.Features.FileManager.ViewModels;
using Winhance.WPF.Features.FileManager.Views;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>The drive library and pinned projects (WF-01 to WF-04, WF-08), and which drives are locked (WF-35).</summary>
public sealed class DriveLibraryPage(IVolumeIdentityService volumes, IUsbLinkService usb, IVolumeHealth health, IAccessDiagnosis access) : IAgentPage
{
    private readonly AtlasLibraryViewModel _model = new(volumes, usb, health) { OpenFolder = path => Task.Run(() => Explorer.OpenFolder(path)), LockedDrives = access.LockedDrives };

    public string TitleKey => "FM_AtlasPage_Library";

    public int Order => 10;

    public FrameworkElement CreateView() => new AtlasLibraryView { DataContext = _model };

    public Task ShownAsync() => _model.RefreshCommand.ExecuteAsync(null);
}
