using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AgentApp.DriveCare;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>A connected drive on the Drive care page.</summary>
public sealed partial class DriveCareRow : ObservableObject
{
    private readonly string? _whyProtected;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    [NotifyPropertyChangedFor(nameof(Tone))]
    [NotifyPropertyChangedFor(nameof(CanCheckAgain))]
    private VolumeHealth _health;

    [ObservableProperty]
    private string _speed = string.Empty;

    [ObservableProperty]
    private string _users = string.Empty;

    [ObservableProperty]
    private string _answer = string.Empty;

    [ObservableProperty]
    private string? _letter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEnrolled))]
    [NotifyPropertyChangedFor(nameof(EnrolmentText))]
    private EnrolledDrive? _enrolment;

    public DriveCareRow(KnownVolume volume, VolumeHealth health, EnrolledDrive? enrolment, string? mount, IReadOnlyList<string> letters, string? whyProtected)
    {
        Volume = volume;
        _whyProtected = whyProtected;
        _health = health;
        _enrolment = enrolment;
        Mount = mount;
        Letters = letters;
        _letter = enrolment == null ? null : $"{enrolment.Letter}:";
    }

    public KnownVolume Volume { get; }

    /// <summary>Gets a value indicating whether its letter and folder can be changed at all: not on Windows' own drive.</summary>
    public bool IsDataDrive => _whyProtected == null;

    public string Name => $"{Volume.DisplayName} ({Volume.Root})";

    /// <summary>Gets the drive's folder in the library, if it has one.</summary>
    public string? Mount { get; }

    /// <summary>Gets the letters the drive could be enrolled for.</summary>
    public IReadOnlyList<string> Letters { get; }

    public string StateText => Health.State switch
    {
        VolumeIoState.Healthy => DriveAtlasViewModel.T("FM_DriveCare_Healthy", "No trouble seen"),
        VolumeIoState.Watch => DriveAtlasViewModel.T("FM_DriveCare_Watch", "Worth watching"),
        VolumeIoState.Stop => DriveAtlasViewModel.T("FM_DriveCare_Stop", "Left alone"),
        _ => DriveAtlasViewModel.T("FM_DriveCare_Unknown", "Not known"),
    };

    public Agent.StateTone Tone => Health.State switch
    {
        VolumeIoState.Healthy => Agent.StateTone.Good,
        VolumeIoState.Watch => Agent.StateTone.Watch,
        VolumeIoState.Stop => Agent.StateTone.Bad,
        _ => Agent.StateTone.Plain,
    };

    public bool CanCheckAgain => Health.State is VolumeIoState.Stop or VolumeIoState.Watch;

    public bool IsExternal => Volume.IsExternal;

    public bool IsEnrolled => Enrolment != null;

    public string EnrolmentText => Enrolment is { } e
        ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Enrolled", "May get {0}: back, until {1}. Each time you approve it first."), e.Letter, e.UntilUtc.ToLocalTime().ToString("d", CultureInfo.CurrentCulture))
        : _whyProtected is { } why
            ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Protected", "Its letter is never changed: {0}."), why)
            : DriveAtlasViewModel.T("FM_DriveCare_NotEnrolled", "Its letter is never changed.");

    public string MountText => Mount is { } folder
        ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_MountedAt", "Also at {0}, under any letter."), folder)
        : DriveAtlasViewModel.T("FM_DriveCare_NotMounted", "No folder of its own.");

    public override string ToString() => $"{Name}: {StateText}. {Health.Reason}";
}

/// <summary>A USB port on the Drive care page.</summary>
public sealed record UsbPortRow(UsbPort Port)
{
    public string Name => Port.Name.Length > 0
        ? Port.Name
        : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_UnnamedPort", "Port {0} of {1} (not named: where it is, is not known)"), Port.Number, Port.Hub);

    public string Detail => string.Join(" · ", new[]
    {
        string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Fastest", "fastest link seen here: {0}"), AtlasLibraryViewModel.SpeedName(Port.Fastest)),
        Port.OnThePc ? DriveAtlasViewModel.T("FM_DriveCare_Direct", "on the PC itself") : DriveAtlasViewModel.T("FM_DriveCare_ThroughHub", "on a hub"),
        Port.Load == 0 ? DriveAtlasViewModel.T("FM_DriveCare_Alone", "no other disk on its controller now") : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Load", "{0} other disk(s) on its controller now"), Port.Load),
        Port.Drives.Count > 0 ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Holds", "now: {0}"), string.Join(", ", Port.Drives)) : string.Empty,
    }.Where(t => t.Length > 0));

    public override string ToString() => $"{Name}: {Detail}";
}

/// <summary>A short name on the Drive care page.</summary>
public sealed record PathAliasRow(PathAlias Alias, AliasTarget Target)
{
    public string Name => "@" + Alias.Name;

    public string Detail => Target.Path ?? Target.Problem ?? string.Empty;

    public override string ToString() => $"{Name}: {Detail}";
}

/// <summary>A backup guard on the Drive care page.</summary>
public sealed partial class BackupGuardRow(BackupGuard guard, string command) : ObservableObject
{
    [ObservableProperty]
    private string _answer = string.Empty;

    public BackupGuard Guard { get; } = guard;

    public string Name => Guard.Name;

    public string Detail => string.Format(
        CultureInfo.CurrentCulture,
        DriveAtlasViewModel.T("FM_DriveCare_GuardDetail", "From {0} to {1}"),
        string.Join(", ", Guard.Sources.Select(s => $"{s.Path} ({s.Drive})")),
        string.Join(", ", Guard.Destinations.Select(d => $"{d.Path} ({d.Drive})")));

    /// <summary>Gets what the user puts before the backup command.</summary>
    public string Command { get; } = $"call \"{command}\" && ";

    public override string ToString() => $"{Name}: {Detail}. {Answer}".TrimEnd();
}

/// <summary>
/// Drive care (agent contract WF-09, WF-25 to WF-27, WF-33, WF-34, WF-38). Looking and measuring happen here; every change
/// to a drive only becomes a plan, which waits under Repairs until the user approves it.
/// </summary>
public sealed partial class DriveCareViewModel : ObservableObject
{
    /// <summary>How much a speed test reads.</summary>
    internal const long SpeedBudget = 64L << 20;

    private readonly IVolumeIdentityService _volumes;
    private readonly IVolumeHealth _health;
    private readonly IPortGuide _ports;
    private readonly ISpeedTest _speeds;
    private readonly IDriveUsers _users;
    private readonly IVolumeFacts _facts;
    private readonly IPathAliases _aliases;
    private readonly IBackupGuards _guards;
    private readonly DriveCareSettings _settings;
    private readonly EjectOperation _eject;
    private readonly RestoreLetterOperation _letters;
    private readonly FolderMountOperation _mounts;
    private readonly GuardBackupOperation _guard;
    private bool _loaded;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = DriveAtlasViewModel.T("FM_DriveCare_Intro", "How your connected drives are doing. Changes are only prepared here; they wait under Repairs until you approve them.");

    [ObservableProperty]
    private string _portName = string.Empty;

    [ObservableProperty]
    private string _aliasName = string.Empty;

    [ObservableProperty]
    private string _guardName = string.Empty;

    [ObservableProperty]
    private string? _checker;

    [ObservableProperty]
    private string _libraryFolder;

    public DriveCareViewModel(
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
        GuardBackupOperation guard)
    {
        _volumes = volumes ?? throw new ArgumentNullException(nameof(volumes));
        _health = health ?? throw new ArgumentNullException(nameof(health));
        _ports = ports ?? throw new ArgumentNullException(nameof(ports));
        _speeds = speeds ?? throw new ArgumentNullException(nameof(speeds));
        _users = users ?? throw new ArgumentNullException(nameof(users));
        _facts = facts ?? throw new ArgumentNullException(nameof(facts));
        _aliases = aliases ?? throw new ArgumentNullException(nameof(aliases));
        _guards = guards ?? throw new ArgumentNullException(nameof(guards));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _eject = eject ?? throw new ArgumentNullException(nameof(eject));
        _letters = letters ?? throw new ArgumentNullException(nameof(letters));
        _mounts = mounts ?? throw new ArgumentNullException(nameof(mounts));
        _guard = guard ?? throw new ArgumentNullException(nameof(guard));
        _libraryFolder = settings.LibraryFolder;
        _volumes.Changed += (_, _) =>
        {
            if (_loaded)
            {
                System.Windows.Application.Current?.Dispatcher.BeginInvoke(() => RefreshCommand.Execute(null));
            }
        };
    }

    public ObservableCollection<DriveCareRow> Drives { get; } = new();

    public ObservableCollection<UsbPortRow> Ports { get; } = new();

    /// <summary>Gets one line per hub that several disks share.</summary>
    public ObservableCollection<string> SharedHubs { get; } = new();

    public ObservableCollection<PathAliasRow> Aliases { get; } = new();

    public ObservableCollection<BackupGuardRow> Guards { get; } = new();

    /// <summary>Gets the last lines of the backup guards' log.</summary>
    public ObservableCollection<string> GuardLog { get; } = new();

    /// <summary>Gets the folders of the guard being made.</summary>
    public ObservableCollection<string> GuardSources { get; } = new();

    public ObservableCollection<string> GuardDestinations { get; } = new();

    /// <summary>Puts a prepared plan on the review page; answers what is against it, or null. Without it the plan is only saved.</summary>
    public Func<RepairPlan, string?>? Propose { get; init; }

    /// <summary>Opens a folder in Explorer.</summary>
    public Action<string>? OpenFolder { get; set; }

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string, string?> PickFolder { get; set; } = title =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>Asks where the checker program is (replaced in tests).</summary>
    internal Func<string?> PickChecker { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { FileName = GuardBackupOperation.CheckerName, Filter = $"{GuardBackupOperation.CheckerName}|{GuardBackupOperation.CheckerName}" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RefreshAsync() => Agent.PageWork.TryAsync(async () =>
    {
        IsBusy = true;
        try
        {
            var seen = await Task.Run(() =>
            {
                var taken = _facts.Letters().Select(l => l.Letter).ToHashSet();
                var free = Enumerable.Range('D', 23).Select(c => (char)c).Where(c => !taken.Contains(c)).ToList();
                var drives = _volumes.Current().Volumes.Where(v => v.IsOnline).Select(v =>
                {
                    var enrolment = _settings.Enrolment(v.Id);
                    var choices = free.Concat(new[] { v.Root![0], enrolment?.Letter ?? '\0' }).Where(c => c is >= 'D' and <= 'Z').Distinct().Order().Select(c => $"{c}:").ToList();
                    return new DriveCareRow(v, _health.Of(v.Id), enrolment, _mounts.MountOf(v.Id), choices, _facts.WhyProtected(v.Root!)) { Speed = SpeedText(_speeds.Last(v.Id)) };
                }).ToList();
                return (
                    Drives: drives,
                    Ports: _ports.Read(),
                    Aliases: _aliases.All().Select(a => new PathAliasRow(a, _aliases.Resolve("@" + a.Name))).ToList(),
                    Guards: _guards.All().Select(g => new BackupGuardRow(g, _guard.CommandFile(g.Id))).ToList(),
                    Log: _guards.Log(10),
                    Checker: Checker ?? _guard.FindChecker());
            });
            Fill(Drives, seen.Drives);
            Fill(Ports, seen.Ports.Ports.Select(p => new UsbPortRow(p)));
            Fill(SharedHubs, seen.Ports.Shared.Select(s => s.Note));
            Fill(Aliases, seen.Aliases);
            Fill(Guards, seen.Guards);
            Fill(GuardLog, seen.Log);
            Checker = seen.Checker;
            _loaded = true;
        }
        finally
        {
            IsBusy = false;
        }
    }, text => Status = text);

    /// <summary>The fresh check that ends "left alone".</summary>
    [RelayCommand]
    private async Task CheckAgainAsync(DriveCareRow? row)
    {
        if (row != null)
        {
            await Agent.PageWork.TryAsync(async () => row.Health = await Task.Run(() => _health.CheckAgain(row.Volume.Id)), text => row.Answer = text);
        }
    }

    /// <summary>What the disk does by itself for three seconds; nothing is read for it.</summary>
    [RelayCommand]
    private async Task WatchAsync(DriveCareRow? row)
    {
        if (row == null)
        {
            return;
        }

        row.Speed = DriveAtlasViewModel.T("FM_DriveCare_Watching", "Watching for three seconds...");
        await Agent.PageWork.TryAsync(async () => row.Speed = await _speeds.WatchAsync(row.Volume.Id, TimeSpan.FromSeconds(3), CancellationToken.None) is { } load
            ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_LoadNow", "Right now: reading {0} MB/s, writing {1} MB/s, busy {2}% of the time. Nothing was read for this."), load.ReadMBps, load.WriteMBps, load.BusyPercent)
            : DriveAtlasViewModel.T("FM_DriveCare_NoCounters", "Windows does not count for this disk."), text => row.Speed = text);
    }

    /// <summary>A small read, only when the user asks for it.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task MeasureAsync(DriveCareRow? row, CancellationToken cancellationToken)
    {
        if (row == null)
        {
            return;
        }

        row.Speed = DriveAtlasViewModel.T("FM_DriveCare_Measuring", "Reading up to 64 MB of files already there...");
        try
        {
            row.Speed = SpeedText(await _speeds.MeasureAsync(row.Volume.Id, SpeedBudget, null, cancellationToken));
        }
        catch (OperationCanceledException)
        {
            row.Speed = DriveAtlasViewModel.T("FM_DriveCare_Stopped", "Stopped. Nothing was kept.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            row.Speed = ex.Message;
        }
    }

    [RelayCommand]
    private Task ShowUsersAsync(DriveCareRow? row) => row == null ? Task.CompletedTask : Agent.PageWork.TryAsync(async () =>
    {
        var users = await Task.Run(() => _users.Of(row.Volume.Id));
        var lines = users.Select(u => $"{(u.InUseNow ? DriveAtlasViewModel.T("FM_DriveCare_UsesNow", "In use now") : DriveAtlasViewModel.T("FM_DriveCare_KnowsIt", "Refers to it"))}: {u.Name} ({KindText(u.Kind)})").ToList();
        row.Users = lines.Count == 0
            ? DriveAtlasViewModel.T("FM_DriveCare_NoUsers", "Nothing known uses it. A program may still have a file open; Windows is asked about that before the drive is ejected or gets another letter.")
            : string.Join(Environment.NewLine, lines);
    }, text => row.Users = text);

    [RelayCommand]
    private Task EjectAsync(DriveCareRow? row) => PrepareAsync(row, () => _eject.Plan(row!.Volume.Id));

    [RelayCommand]
    private Task RestoreLetterAsync(DriveCareRow? row) => PrepareAsync(row, () => _letters.Plan(row!.Volume.Id, row.Letter is { Length: 2 } l ? l[0] : '\0'));

    [RelayCommand]
    private Task MountAsync(DriveCareRow? row) => PrepareAsync(row, () => _mounts.Plan(row!.Volume.Id));

    private async Task PrepareAsync(DriveCareRow? row, Func<DriveProposal> plan)
    {
        if (row == null)
        {
            return;
        }

        try
        {
            row.Answer = await Task.Run(() => Answer(plan()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            row.Answer = ex.Message;
        }
    }

    [RelayCommand]
    private void Enrol(DriveCareRow? row)
    {
        if (row?.Letter is not { Length: 2 } letter)
        {
            Status = DriveAtlasViewModel.T("FM_DriveCare_ChooseLetter", "Choose the letter first.");
            return;
        }

        try
        {
            row.Enrolment = _settings.Enrol(row.Volume, letter[0]);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            row.Answer = ex.Message;
        }
    }

    [RelayCommand]
    private void Withdraw(DriveCareRow? row)
    {
        if (row != null)
        {
            Agent.PageWork.Try(() =>
            {
                _settings.Withdraw(row.Volume.Id);
                row.Enrolment = null;
            }, text => row.Answer = text);
        }
    }

    /// <summary>Waits for a drive to be plugged into the socket the user names.</summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task LearnPortAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(PortName))
        {
            Status = DriveAtlasViewModel.T("FM_DriveCare_PortNameFirst", "Give the socket a name first, such as Front left.");
            return;
        }

        Status = string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_PlugIn", "Now plug a USB drive into {0}. If one is already in it, unplug it and plug it in again. Waiting one minute."), PortName);
        try
        {
            var port = await _ports.LearnAsync(PortName, TimeSpan.FromMinutes(1), cancellationToken);
            await RefreshAsync();
            Status = string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Learned", "{0} is known now. A socket can have a USB 2 and a USB 3 side; plug in a drive of the other kind and use the same name to add it."), port.Name);
            PortName = string.Empty;
        }
        catch (OperationCanceledException)
        {
            Status = DriveAtlasViewModel.T("FM_DriveCare_Stopped", "Stopped. Nothing was kept.");
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private Task ForgetPortAsync(UsbPortRow? row) => row == null ? Task.CompletedTask : ThenRefreshAsync(() => _ports.Forget(row.Port.Id));

    [RelayCommand]
    private async Task ChooseLibraryAsync()
    {
        if (PickFolder(DriveAtlasViewModel.T("FM_DriveCare_PickLibrary", "Choose the folder that holds one folder per drive")) is { } folder)
        {
            await ThenRefreshAsync(() => _settings.SetLibraryFolder(folder));
            LibraryFolder = _settings.LibraryFolder;
        }
    }

    [RelayCommand]
    private async Task AddAliasAsync()
    {
        if (PickFolder(DriveAtlasViewModel.T("FM_DriveCare_PickAlias", "Choose the folder to name")) is not { } folder)
        {
            return;
        }

        if (await ThenRefreshAsync(() => _aliases.Set(AliasName, folder)))
        {
            Status = string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Named", "@{0} now means {1}, under any letter the drive gets."), AliasName.Trim().TrimStart('@'), folder);
            AliasName = string.Empty;
        }
    }

    /// <summary>Opens what a short name stands for at this moment, whatever the list still shows.</summary>
    [RelayCommand]
    private Task OpenAliasAsync(PathAliasRow? row) => Agent.PageWork.TryAsync(async () =>
    {
        if (row == null)
        {
            return;
        }

        var now = await Task.Run(() => _aliases.Resolve(row.Name));
        if (now.Path is { } folder)
        {
            OpenFolder?.Invoke(folder);
        }
        else
        {
            Status = now.Problem ?? string.Empty;
        }
    }, text => Status = text);

    [RelayCommand]
    private Task RemoveAliasAsync(PathAliasRow? row) => row == null ? Task.CompletedTask : ThenRefreshAsync(() => _aliases.Remove(row.Alias.Name));

    [RelayCommand]
    private void AddSource() => AddFolder(GuardSources, DriveAtlasViewModel.T("FM_DriveCare_PickSource", "Choose a folder the backup reads"));

    [RelayCommand]
    private void AddDestination() => AddFolder(GuardDestinations, DriveAtlasViewModel.T("FM_DriveCare_PickDestination", "Choose a folder the backup writes to"));

    [RelayCommand]
    private void ClearGuard()
    {
        GuardSources.Clear();
        GuardDestinations.Clear();
        GuardName = string.Empty;
    }

    [RelayCommand]
    private void ChooseChecker() => Checker = PickChecker() ?? Checker;

    [RelayCommand]
    private async Task PrepareGuardAsync()
    {
        var (name, sources, destinations, checker) = (GuardName, GuardSources.ToList(), GuardDestinations.ToList(), Checker);
        try
        {
            var (text, done) = await Task.Run(() =>
            {
                var proposal = _guard.Plan(name, sources, destinations, checker);
                return (Answer(proposal), proposal.Plan != null);
            });
            Status = text;
            if (done)
            {
                ClearGuard();
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    /// <summary>Runs a guard's check now, as the scheduled backup would.</summary>
    [RelayCommand]
    private Task TryGuardAsync(BackupGuardRow? row) => row == null ? Task.CompletedTask : Agent.PageWork.TryAsync(async () =>
    {
        var verdict = await Task.Run(() => _guard.Try(row.Guard.Id));
        row.Answer = verdict.Ok
            ? DriveAtlasViewModel.T("FM_DriveCare_GuardOk", "The backup may run: every drive is the right one.")
            : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_GuardStopped", "The backup would be stopped. {0}"), string.Join(" ", verdict.Problems));
        Fill(GuardLog, await Task.Run(() => _guards.Log(10)));
    }, text => row.Answer = text);

    private void AddFolder(ObservableCollection<string> list, string title)
    {
        if (PickFolder(title) is { } folder && !list.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(folder);
        }
    }

    private async Task<bool> ThenRefreshAsync(Action change)
    {
        try
        {
            await Task.Run(change);
            await RefreshAsync();
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
            return false;
        }
    }

    private string Answer(DriveProposal proposal) => proposal.Plan == null
        ? proposal.Reason
        : Propose?.Invoke(proposal.Plan) ?? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_DriveCare_Prepared", "Prepared: {0}. Nothing has changed yet; it waits under Repairs for your approval ({1})."), proposal.Plan.Title, proposal.Plan.Id);

    private static string SpeedText(SpeedResult? result) => result == null
        ? string.Empty
        : string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_DriveCare_Measured", "Measured {0}: {1} MB/s read. The link signals at {2}; no drive reaches that. {3}"),
            result.TakenUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            result.ReadMBps,
            AtlasLibraryViewModel.SpeedName(result.Link),
            string.Join(" ", result.Notes));

    private static string KindText(DriveUserKind kind) => kind switch
    {
        DriveUserKind.Reading => DriveAtlasViewModel.T("FM_DriveCare_KindReading", "reads"),
        DriveUserKind.Writing => DriveAtlasViewModel.T("FM_DriveCare_KindWriting", "writes"),
        DriveUserKind.Building => DriveAtlasViewModel.T("FM_DriveCare_KindBuilding", "builds"),
        DriveUserKind.Program => DriveAtlasViewModel.T("FM_DriveCare_KindProgram", "program"),
        DriveUserKind.Service => DriveAtlasViewModel.T("FM_DriveCare_KindService", "service"),
        DriveUserKind.PageFile => DriveAtlasViewModel.T("FM_DriveCare_KindPageFile", "page file"),
        DriveUserKind.Alias => DriveAtlasViewModel.T("FM_DriveCare_KindAlias", "another path to it"),
        DriveUserKind.ScheduledTask => DriveAtlasViewModel.T("FM_DriveCare_KindTask", "scheduled task"),
        _ => DriveAtlasViewModel.T("FM_DriveCare_KindInstalled", "installed program"),
    };

    private static void Fill<T>(ObservableCollection<T> list, IEnumerable<T> items)
    {
        list.Clear();
        foreach (var item in items)
        {
            list.Add(item);
        }
    }
}
