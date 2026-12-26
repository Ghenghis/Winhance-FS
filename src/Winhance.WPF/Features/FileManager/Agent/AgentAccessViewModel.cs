using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>What did not work, as a choice.</summary>
public sealed record AccessOperationChoice(AccessOperation Operation, string Text)
{
    public override string ToString() => Text;
}

/// <summary>A program that has the file open, in words.</summary>
public sealed record AccessOwnerRow(LockOwner Owner)
{
    public string Name => Owner.Name;

    public string Detail => string.Join(" · ", new[]
    {
        Owner.Program,
        string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Access_Process", "process {0}, started {1}"), Owner.ProcessId, Owner.StartedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
        Owner.Service == null ? null : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Access_Service", "service {0}"), Owner.Service),
        Owner.SameUser switch
        {
            true => null,
            false => DriveAtlasViewModel.T("FM_Access_OtherAccount", "another account"),
            null => DriveAtlasViewModel.T("FM_Access_UnknownAccount", "account unknown"),
        },
        Owner.SameSession ? null : DriveAtlasViewModel.T("FM_Access_OtherSession", "not on this desktop"),
    }.Where(t => !string.IsNullOrEmpty(t)));

    public string CanDo => Owner.ShowsUnsavedWork
        ? DriveAtlasViewModel.T("FM_Access_Unsaved", "It shows unsaved work. Save it there first.")
        : Owner is { CanClose: true, Windows: > 1 } ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Access_CanCloseAll", "It can be asked to close all its {0} windows, with everything open in them. It may ask you to save, and it may stay open."), Owner.Windows)
        : Owner.CanClose ? DriveAtlasViewModel.T("FM_Access_CanClose", "It can be asked to close. It may ask you to save, and it may stay open.")
        : Owner.CanRestart ? DriveAtlasViewModel.T("FM_Access_CanRestart", "It is a service that can be restarted.")
        : Owner.WhyNot ?? string.Empty;

    public string Files => string.Join(Environment.NewLine, Owner.Files.Take(5));

    public bool HasFiles => Owner.Files.Count > 0;

    public override string ToString() => $"{Name}. {Detail}. {CanDo}";
}

/// <summary>A repair the check prepared. It waits on the Repairs page once the user sent it there.</summary>
public sealed partial class AccessRepairRow(string planId, string operation, string title) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotSent))]
    private bool _isSent;

    public string PlanId { get; } = planId;

    public string Operation { get; } = operation;

    public string Text { get; } = string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Access_Repair", "{0}. Nothing happens until you approve it."), title);

    public bool IsNotSent => !IsSent;

    public override string ToString() => Text;
}

/// <summary>
/// Access problems: a path goes in, and out come what is wrong in one sentence, who holds the file and the least
/// disruptive next step. Looking changes nothing; repairs are saved as plans for the Repairs page.
/// </summary>
public sealed partial class AgentAccessViewModel : ObservableObject
{
    private readonly IAccessDiagnosis _access;
    private readonly IRepairQueue _queue;
    private CancellationTokenSource? _waiting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    private string _target = string.Empty;

    [ObservableProperty]
    private AccessOperationChoice _operation;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotWaiting))]
    private bool _isWaiting;

    [ObservableProperty]
    private string _status = DriveAtlasViewModel.T("FM_Access_Intro", "Paste or choose a file or folder that cannot be read, written, renamed or moved. Checking changes nothing.");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReport), nameof(ReportCount), nameof(Cause), nameof(Summary), nameof(NextStep), nameof(Notes), nameof(Owners), nameof(HasOwners), nameof(Repairs), nameof(HasRepairs), nameof(CanUnlock), nameof(CanWait))]
    private AccessReport? _report;

    public AgentAccessViewModel(IAccessDiagnosis access, IRepairQueue queue)
    {
        _access = access ?? throw new ArgumentNullException(nameof(access));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        Operations = new[]
        {
            new AccessOperationChoice(AccessOperation.Write, DriveAtlasViewModel.T("FM_Access_Write", "Write or save")),
            new AccessOperationChoice(AccessOperation.Read, DriveAtlasViewModel.T("FM_Access_Read", "Open or read")),
            new AccessOperationChoice(AccessOperation.Rename, DriveAtlasViewModel.T("FM_Access_Rename", "Rename")),
            new AccessOperationChoice(AccessOperation.Move, DriveAtlasViewModel.T("FM_Access_Move", "Move")),
        };
        _operation = Operations[0];
    }

    public IReadOnlyList<AccessOperationChoice> Operations { get; }

    public bool HasReport => Report != null;

    /// <summary>Gets 1 with a report, for the page's empty state.</summary>
    public int ReportCount => Report == null ? 0 : 1;

    /// <summary>Gets the kind of problem, in a few words.</summary>
    public string Cause => Report == null ? string.Empty : CauseName(Report.Cause)
        + (Report.IsCertain ? string.Empty : " " + DriveAtlasViewModel.T("FM_Access_Likely", "(likely)"));

    public string Summary => Report?.Summary ?? string.Empty;

    public string NextStep => Report?.NextStep ?? string.Empty;

    public string Notes => string.Join(Environment.NewLine, Report?.Notes ?? Array.Empty<string>());

    public IReadOnlyList<AccessOwnerRow> Owners => (Report?.Owners ?? Array.Empty<LockOwner>()).Select(o => new AccessOwnerRow(o)).ToList();

    public bool HasOwners => Owners.Count > 0;

    /// <summary>Gets the repairs that are possible. The user sends the one they want to the Repairs page.</summary>
    public IReadOnlyList<AccessRepairRow> Repairs { get; private set; } = Array.Empty<AccessRepairRow>();

    public bool HasRepairs => Repairs.Count > 0;

    public bool CanUnlock => Report?.Options.Contains("unlock_in_windows") == true;

    public bool CanWait => Report?.Cause == AccessCause.SharingViolation;

    public bool IsNotWaiting => !IsWaiting;

    /// <summary>Opens Windows' own BitLocker page (set by the page).</summary>
    public Action? OpenUnlockPage { get; init; }

    /// <summary>Asks for a file (replaced in tests); null when none was chosen.</summary>
    internal Func<string?> PickFile { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = DriveAtlasViewModel.T("FM_Access_PickFileTitle", "Choose the file that causes trouble"), CheckFileExists = false, ValidateNames = false };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string?> PickFolder { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = DriveAtlasViewModel.T("FM_Access_PickFolderTitle", "Choose the folder that causes trouble") };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>Gets or sets how long to wait between two looks (shorter in tests).</summary>
    internal TimeSpan LookEvery { get; set; } = TimeSpan.FromSeconds(2);

    private bool HasTarget => !string.IsNullOrWhiteSpace(Target);

    [RelayCommand(CanExecute = nameof(HasTarget))]
    private Task CheckAsync() => PageWork.TryAsync(async () =>
    {
        StopWaiting();
        IsBusy = true;
        Status = DriveAtlasViewModel.T("FM_Access_Checking", "Checking...");
        try
        {
            await LookAsync(CancellationToken.None);
        }
        finally
        {
            IsBusy = false;
        }
    }, text => Status = text);

    [RelayCommand]
    private Task ChooseFileAsync() => ChooseAsync(PickFile());

    [RelayCommand]
    private Task ChooseFolderAsync() => ChooseAsync(PickFolder());

    private Task ChooseAsync(string? path)
    {
        if (path == null)
        {
            return Task.CompletedTask;
        }

        Target = path;
        return CheckAsync();
    }

    /// <summary>Looks again now and then until no program holds the file any more.</summary>
    [RelayCommand]
    private Task WaitAsync() => PageWork.TryAsync(async () =>
    {
        StopWaiting();
        using var waiting = new CancellationTokenSource();
        _waiting = waiting;
        IsWaiting = true;
        Status = DriveAtlasViewModel.T("FM_Access_Waiting", "Waiting until the file is free...");
        try
        {
            while (Report?.Cause == AccessCause.SharingViolation)
            {
                await Task.Delay(LookEvery, waiting.Token);
                await LookAsync(waiting.Token);
            }

            Status = Report is { Cause: AccessCause.None, IsCertain: true }
                ? DriveAtlasViewModel.T("FM_Access_Free", "It is free now. Try again.")
                : Report?.Summary ?? string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user, or by another check.
        }
        finally
        {
            if (_waiting == waiting)
            {
                _waiting = null;
                IsWaiting = false;
            }
        }
    }, text => Status = text);

    [RelayCommand]
    private void StopWaiting()
    {
        if (_waiting is { } waiting)
        {
            _waiting = null;
            IsWaiting = false;
            waiting.Cancel();
            Status = DriveAtlasViewModel.T("FM_Access_Stopped", "Stopped waiting.");
        }
    }

    /// <summary>Hands a repair to the Repairs page.</summary>
    [RelayCommand]
    private async Task SendAsync(AccessRepairRow? repair)
    {
        if (repair is not { IsSent: false })
        {
            return;
        }

        try
        {
            var problem = await Task.Run(() => _queue.ProposeFromApp(repair.PlanId, repair.Operation));
            repair.IsSent = problem == null;
            Status = problem ?? DriveAtlasViewModel.T("FM_Access_Sent", "Sent to Repairs. Open the Repairs page to review and approve it; until then nothing changes.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private void Unlock()
    {
        try
        {
            OpenUnlockPage?.Invoke();
        }
        catch (Win32Exception ex)
        {
            Status = ex.Message;
        }
    }

    private async Task LookAsync(CancellationToken cancellationToken)
    {
        var (target, operation) = (Target, Operation.Operation);
        var report = await Task.Run(() => _access.DiagnosePath(target, operation, cancellationToken), cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        // A target that cannot be one is only said in words: what was pasted may be a password.
        var shown = report.Refusal == null ? report : null;
        var repairs = new[] { (Id: shown?.PlanId, Operation: shown?.PlanOperation, Title: shown?.PlanTitle), (Id: shown?.ServicePlanId, Operation: "request_close", Title: shown?.ServicePlanTitle) }
            .Where(r => r is { Id: not null, Operation: not null, Title: not null }).ToList();
        if (!repairs.Select(r => r.Id).SequenceEqual(Repairs.Select(r => (string?)r.PlanId)))
        {
            Repairs = repairs.Select(r => new AccessRepairRow(r.Id!, r.Operation!, r.Title!)).ToList(); // the same plan keeps its row while waiting
        }

        Report = shown;
        if (!IsWaiting)
        {
            Status = report.Refusal == null ? DriveAtlasViewModel.T("FM_Access_Checked", "Checked. Nothing was changed.") : report.Summary;
        }
    }

    internal static string CauseName(AccessCause cause) => cause switch
    {
        AccessCause.None => DriveAtlasViewModel.T("FM_Access_Cause_None", "Nothing in the way"),
        AccessCause.MissingPath => DriveAtlasViewModel.T("FM_Access_Cause_MissingPath", "Not there"),
        AccessCause.OfflineVolume => DriveAtlasViewModel.T("FM_Access_Cause_OfflineVolume", "Drive not connected"),
        AccessCause.BrokenLink => DriveAtlasViewModel.T("FM_Access_Cause_BrokenLink", "Broken link"),
        AccessCause.SharingViolation => DriveAtlasViewModel.T("FM_Access_Cause_SharingViolation", "In use by a program"),
        AccessCause.AclDenied => DriveAtlasViewModel.T("FM_Access_Cause_AclDenied", "No permission"),
        AccessCause.ReadOnly => DriveAtlasViewModel.T("FM_Access_Cause_ReadOnly", "Read-only"),
        AccessCause.PolicyBlock => DriveAtlasViewModel.T("FM_Access_Cause_PolicyBlock", "Blocked by Windows Security or a policy"),
        AccessCause.VolumeLocked => DriveAtlasViewModel.T("FM_Access_Cause_VolumeLocked", "Drive locked by BitLocker"),
        AccessCause.EncryptedFile => DriveAtlasViewModel.T("FM_Access_Cause_EncryptedFile", "Encrypted for another account"),
        AccessCause.Quota => DriveAtlasViewModel.T("FM_Access_Cause_Quota", "Your share of the drive is used up"),
        AccessCause.LowSpace => DriveAtlasViewModel.T("FM_Access_Cause_LowSpace", "Not enough space"),
        AccessCause.CloudPlaceholder => DriveAtlasViewModel.T("FM_Access_Cause_CloudPlaceholder", "Only in the cloud"),
        AccessCause.PathTooLong => DriveAtlasViewModel.T("FM_Access_Cause_PathTooLong", "Path too long"),
        AccessCause.DamagedStorage => DriveAtlasViewModel.T("FM_Access_Cause_DamagedStorage", "Drive or file system fault"),
        _ => DriveAtlasViewModel.T("FM_Access_Cause_Unknown", "Another reason"),
    };
}
