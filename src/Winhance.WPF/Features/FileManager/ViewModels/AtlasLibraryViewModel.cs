using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;
using Winhance.WPF.Features.FileManager.Agent;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>A pinned project in the drive library.</summary>
public sealed record LibraryProjectRow(ProjectBrief Brief)
{
    public string Name => Brief.Location.Project.Name;

    public string Id => Brief.Location.Project.Id;

    public string? Path => Brief.Location.Path;

    public bool IsReady => Brief.Location.State == ProjectState.Ready;

    /// <summary>Gets the path and branch when it can be worked on, else what stops it.</summary>
    public string Detail => IsReady
        ? string.Join(" · ", new[] { Path, Brief.Location.Project.Engine == "Folder" ? null : Brief.Location.Project.Engine, Brief.Branch, Brief.Paused }.Where(t => !string.IsNullOrEmpty(t)))
        : Brief.Location.Problem ?? string.Empty;

    public string StateText => Brief.Paused != null
        ? DriveAtlasViewModel.T("FM_DriveCare_Stop", "Left alone")
        : IsReady
        ? DriveAtlasViewModel.T("FM_Library_Ready", "Ready")
        : DriveAtlasViewModel.T("FM_Library_Blocked", "Not available");

    public Agent.StateTone Tone => Brief.Paused != null ? Agent.StateTone.Bad : IsReady ? Agent.StateTone.Good : Agent.StateTone.Watch;

    public override string ToString() => $"{Name}: {StateText}. {Detail}";
}

/// <summary>One drive in the drive library, connected or not.</summary>
public sealed partial class LibraryDriveRow : ObservableObject
{
    [ObservableProperty]
    private string _name;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLink))]
    private string _link = string.Empty;

    public LibraryDriveRow(KnownVolume volume, IReadOnlyList<LibraryProjectRow> projects)
    {
        Volume = volume;
        Projects.Fill(projects);
        _name = volume.DisplayName;
    }

    public KnownVolume Volume { get; }

    public ShortList<LibraryProjectRow> Projects { get; } = new(30);

    public bool IsOnline => Volume.IsOnline;

    public bool CanCheckLink => Volume.IsOnline && Volume.IsExternal;

    public bool HasLink => Link.Length > 0;

    public bool HasProblem => Problem.Length > 0;

    public string Problem => Volume.Problem ?? string.Empty;

    public string Where => Volume.Root is { } root
        ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Library_ConnectedAt", "Connected at {0}"), root)
        : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Library_LastSeen", "Not connected. Last seen {0} at {1}"), Volume.LastSeenUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), Volume.LastRoot);

    public string Detail => string.Join(" · ", new[] { Volume.Label, Volume.FileSystem, Volume.TotalBytes > 0 ? FileItemViewModel.FormatBytes(Volume.TotalBytes) : string.Empty, Volume.Model, RoleText, NumberText }.Where(t => t.Length > 0).Distinct());

    private string RoleText => Volume.Role switch
    {
        VolumeRole.Windows => DriveAtlasViewModel.T("FM_Library_RoleWindows", "Windows drive"),
        VolumeRole.External => DriveAtlasViewModel.T("FM_Library_RoleExternal", "external"),
        _ => DriveAtlasViewModel.T("FM_Library_RoleInternal", "built in"),
    };

    /// <summary>Gets what tells drives of one make apart.</summary>
    private string NumberText => Volume.LastFour is { } last
        ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Library_LastFour", "number ends in {0}"), last)
        : string.Empty;

    public override string ToString() => $"{Volume.DisplayName}: {Where}. {Problem}".TrimEnd();
}

/// <summary>
/// Drive library (agent contract WF-01 to WF-04, WF-08): every drive Winhance has seen, connected or not, known by what
/// it is and not by its letter, with the projects pinned on it. Nothing here changes a drive or a letter.
/// </summary>
public sealed partial class AtlasLibraryViewModel : ObservableObject
{
    private readonly IVolumeIdentityService? _volumes;
    private readonly IUsbLinkService? _usb;
    private readonly IVolumeHealth? _health;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = DriveAtlasViewModel.T("FM_Library_Intro", "Every drive you have connected, told apart by what it is and not by its letter. Pin a project folder and Winhance finds it again under any letter.");

    public AtlasLibraryViewModel(IVolumeIdentityService? volumes, IUsbLinkService? usb, IVolumeHealth? health = null)
    {
        _volumes = volumes;
        _usb = usb;
        _health = health;
        if (_volumes != null)
        {
            _volumes.Changed += (_, _) =>
            {
                if (Loaded)
                {
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => RefreshCommand.Execute(null));
                }
            };
        }
    }

    public ObservableCollection<LibraryDriveRow> Drives { get; } = new();

    /// <summary>Gets a value indicating whether the list was read once.</summary>
    public bool Loaded { get; private set; }

    /// <summary>Opens a folder (set by the File Manager).</summary>
    public Action<string>? OpenFolder { get; set; }

    /// <summary>Says which drives BitLocker holds locked, by their letters (set by the page). What they are shows only once they are unlocked.</summary>
    public Func<IReadOnlyList<string>>? LockedDrives { get; init; }

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string?> PickFolder { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = DriveAtlasViewModel.T("FM_Library_PickTitle", "Choose the project's folder") };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RefreshAsync() => Agent.PageWork.TryAsync(async () =>
    {
        if (_volumes == null)
        {
            Status = DriveAtlasViewModel.T("FM_Library_NoService", "The drive library is not available.");
            return;
        }

        IsBusy = true;
        try
        {
            var (rows, locked) = await Task.Run(() =>
            {
                var now = _volumes.Current();
                var briefs = now.Projects.Select(p => ProjectBrief.Read(_volumes, p.Id, health: _health)).OfType<ProjectBrief>().ToList();
                return (now.Volumes
                    .Select(v => new LibraryDriveRow(v, briefs.Where(b => b.Location.Project.VolumeId == v.Id).Select(b => new LibraryProjectRow(b)).ToList()))
                    .ToList(), LockedDrives?.Invoke() ?? Array.Empty<string>());
            });
            var before = Drives.ToDictionary(d => d.Volume.Id, StringComparer.Ordinal);
            Drives.Clear();
            foreach (var row in rows)
            {
                if (before.TryGetValue(row.Volume.Id, out var shown))
                {
                    row.Projects.Continue(shown.Projects);
                }

                Drives.Add(row);
            }

            Loaded = true;
            if (locked.Count > 0)
            {
                Status = string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Library_Locked", "The drive at {0} is locked by BitLocker. It shows here once you unlock it in Windows (Control Panel > BitLocker Drive Encryption). Winhance never asks for its password or key."), string.Join(", ", locked));
            }
        }
        finally
        {
            IsBusy = false;
        }
    }, text => Status = text);

    [RelayCommand]
    private async Task PinAsync()
    {
        if (_volumes == null || PickFolder() is not { } folder)
        {
            return;
        }

        try
        {
            var project = await Task.Run(() => _volumes.Pin(folder));
            await RefreshAsync();
            Status = string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Library_Pinned", "{0} is pinned to its drive. It is found again under any letter."), project.Name);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private Task UnpinAsync(LibraryProjectRow? row) => ChangeAsync(row == null ? null : v => v.Unpin(row.Id));

    [RelayCommand]
    private Task RenameAsync(LibraryDriveRow? row) => ChangeAsync(row == null ? null : v => v.Rename(row.Volume.Id, row.Name));

    [RelayCommand]
    private Task ForgetAsync(LibraryDriveRow? row) => ChangeAsync(row == null ? null : v => v.Forget(row.Volume.Id));

    private Task ChangeAsync(Func<IVolumeIdentityService, bool>? change) => Agent.PageWork.TryAsync(async () =>
    {
        if (_volumes != null && change != null)
        {
            await Task.Run(() => change(_volumes));
            await RefreshAsync();
        }
    }, text => Status = text);

    [RelayCommand]
    private void Open(LibraryProjectRow? row)
    {
        if (row?.Path is { } path)
        {
            OpenFolder?.Invoke(path);
        }
    }

    /// <summary>Says why the drive may be slow, from its USB link. Nothing is written or tested.</summary>
    [RelayCommand]
    private async Task CheckLinkAsync(LibraryDriveRow? row)
    {
        if (_usb == null || row == null)
        {
            return;
        }

        UsbDiagnosis? link;
        try
        {
            link = await Task.Run(() => _usb.Diagnose(row.Volume.Id));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            row.Link = ex.Message;
            return;
        }

        row.Link = link == null
            ? DriveAtlasViewModel.T("FM_Library_LinkUnknown", "Windows does not say how this drive is connected.")
            : link.Negotiated == UsbSpeedClass.Unknown
                ? link.Recommendation
                : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Library_Link", "Runs at {0}; the enclosure can do {1}. {2}"), SpeedName(link.Negotiated), SpeedName(link.Advertised), link.Recommendation);
    }

    internal static string SpeedName(UsbSpeedClass speed) => speed switch
    {
        UsbSpeedClass.LowSpeed => "USB 1 (1.5 Mbps)",
        UsbSpeedClass.FullSpeed => "USB 1 (12 Mbps)",
        UsbSpeedClass.HighSpeed => "USB 2 (480 Mbps)",
        UsbSpeedClass.SuperSpeed => "USB 3 (5 Gbps)",
        UsbSpeedClass.SuperSpeedPlus => "USB 3 (10 Gbps or more)",
        _ => DriveAtlasViewModel.T("FM_Library_UnknownSpeed", "an unknown speed"),
    };
}
