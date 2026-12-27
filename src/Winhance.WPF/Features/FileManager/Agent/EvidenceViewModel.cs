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
using static Winhance.WPF.Features.FileManager.Agent.EvidenceText;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>What the page works with.</summary>
public sealed record EvidenceServices(
    IVolumeIdentityService Volumes,
    IAgentJobBoard Jobs,
    IEvidenceStore Evidence,
    IEvidenceChecks Checks,
    IReadBudget Budget,
    IHandoffs Handoffs,
    IHandoffExchange Exchange,
    IHermesBridge Hermes,
    IReleaseBundles Releases);

/// <summary>
/// Evidence and jobs (agent contract WF-05 to WF-07, WF-28, WF-29, WF-40, WF-41, WF-50): what programs do for
/// assistants now, which check results still hold and why others do not, handoffs to and from another PC, and the
/// evidence of a release. Files are only written where the user says, and nothing of a received file is ever run.
/// </summary>
public sealed partial class EvidenceViewModel : ObservableObject
{
    private const int EndedJobsShown = 5;

    private readonly EvidenceServices _services;
    private CancellationTokenSource? _comparing;
    private bool _filling;
    private int _running;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = T("FM_Evidence_Intro", "Work that assistants started, the results of checks and whether they still hold, and what you hand to another PC.");

    [ObservableProperty]
    private string _jobsNote = string.Empty;

    [ObservableProperty]
    private EvidenceProject? _project;

    [ObservableProperty]
    private string _coordination = string.Empty;

    [ObservableProperty]
    private string _preview = string.Empty;

    [ObservableProperty]
    private string _externalLimit = string.Empty;

    [ObservableProperty]
    private string _internalLimit = string.Empty;

    [ObservableProperty]
    private bool _pauseForBuilds = true;

    /// <summary>The project the release fields below belong to; null while its draft is not read yet.</summary>
    [ObservableProperty]
    private string? _draftOf;

    [ObservableProperty]
    private string _version = string.Empty;

    [ObservableProperty]
    private string _features = string.Empty;

    [ObservableProperty]
    private string _limitations = string.Empty;

    [ObservableProperty]
    private string _migration = string.Empty;

    [ObservableProperty]
    private string _rollback = string.Empty;

    [ObservableProperty]
    private string _drillNotes = string.Empty;

    [ObservableProperty]
    private string _releaseState = string.Empty;

    public EvidenceViewModel(EvidenceServices services)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        Receipts.Grown += (_, _) => _ = WithProject(project => CompareAllAsync(project, _comparing?.Token ?? default));
    }

    public ObservableCollection<EvidenceJobRow> Jobs { get; } = new();

    public ObservableCollection<EvidenceProject> Projects { get; } = new();

    public ShortList<EvidenceReceiptRow> Receipts { get; } = new(30);

    public ObservableCollection<EvidenceHandoffRow> Received { get; } = new();

    public ObservableCollection<string> Blockers { get; } = new();

    public bool HasRunningJobs => Jobs.Any(j => j.IsRunning);

    public bool HasPreview => Preview.Length > 0;

    public bool HasProject => Project != null;

    /// <summary>Gets a value indicating whether the release fields show the chosen project; only then may they be saved.</summary>
    public bool HasDraft => Project != null && DraftOf == Project.Id;

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string, string?> PickFolder { get; set; } = title =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>Reads the jobs again; called every few seconds while the page is shown.</summary>
    public async Task RefreshJobsAsync()
    {
        var (jobs, pause) = await Task.Run(() => (_services.Jobs.Jobs(), _services.Budget.BackgroundPause));
        var shown = jobs.Where(j => j.Status.EndedUtc == null).Concat(jobs.Where(j => j.Status.EndedUtc != null).Take(EndedJobsShown)).ToList();
        foreach (var gone in Jobs.Where(r => shown.All(j => j.Status.JobId != r.Id)).ToList())
        {
            Jobs.Remove(gone);
        }

        for (var i = 0; i < shown.Count; i++)
        {
            var row = Jobs.FirstOrDefault(r => r.Id == shown[i].Status.JobId);
            if (row == null)
            {
                Jobs.Insert(Math.Min(i, Jobs.Count), new EvidenceJobRow(shown[i]));
                continue;
            }

            row.Update(shown[i]);
            var at = Jobs.IndexOf(row);
            if (at != i && i < Jobs.Count)
            {
                Jobs.Move(at, i);
            }
        }

        JobsNote = Jobs.Count == 0 ? T("FM_Evidence_NoJobs", "Nothing is running for an assistant.")
            : pause == "build" && HasRunningJobs ? T("FM_Evidence_PausedForBuild", "A build is running, so background reading waits for it.")
            : string.Empty;
    }

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(async () =>
    {
        await RefreshJobsAsync();
        var (projects, limits) = await Task.Run(() => (_services.Volumes.Current().Projects.Select(p => new EvidenceProject(p.Id, p.Name)).ToList(), _services.Budget.Limits));
        var chosen = Project?.Id;
        _filling = true;
        Projects.Clear();
        foreach (var project in projects)
        {
            Projects.Add(project);
        }

        Project = Projects.FirstOrDefault(p => p.Id == chosen) ?? Projects.FirstOrDefault();
        _filling = false;
        (ExternalLimit, InternalLimit, PauseForBuilds) = (Limit(limits.External), Limit(limits.Internal), limits.PauseForBuilds);
        await ShowReceivedAsync();
        await ShowProjectAsync();

        static string Limit(int? value) => value?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
    });

    partial void OnProjectChanged(EvidenceProject? value)
    {
        OnPropertyChanged(nameof(HasProject));
        DraftMayHaveChanged();
        if (!_filling)
        {
            _ = RunAsync(ShowProjectAsync);
        }
    }

    partial void OnDraftOfChanged(string? value) => DraftMayHaveChanged();

    private void DraftMayHaveChanged()
    {
        OnPropertyChanged(nameof(HasDraft));
        SaveReleaseCommand.NotifyCanExecuteChanged();
        SignOffCommand.NotifyCanExecuteChanged();
        DrillPassedCommand.NotifyCanExecuteChanged();
        DrillFailedCommand.NotifyCanExecuteChanged();
    }

    partial void OnPreviewChanged(string value) => OnPropertyChanged(nameof(HasPreview));

    [RelayCommand]
    private Task StopJobAsync(EvidenceJobRow? row) => row == null ? Task.CompletedTask : RunAsync(async () =>
    {
        var stopped = await Task.Run(() => _services.Jobs.Stop(row.Id));
        Status = stopped ? F("FM_Evidence_Stopping", "{0} is being stopped for everybody who waits for it.", row.Title) : F("FM_Evidence_Ended", "{0} had already ended.", row.Title);
        await RefreshJobsAsync();
    });

    /// <summary>Compares a check with much to read, when the user asks for it.</summary>
    [RelayCommand]
    private Task CompareAsync(EvidenceReceiptRow? row) => row == null || Project is not { } project ? Task.CompletedTask : RunAsync(async () =>
    {
        var token = _comparing?.Token ?? default;
        row.Show(await Task.Run(() => _services.Checks.LookAsync(project.Id, row.CheckId, ReadPriority.Interactive, null, token), token));
    });

    [RelayCommand]
    private Task SaveLimitsAsync() => RunAsync(async () =>
    {
        if (!Read(ExternalLimit, out var external) || !Read(InternalLimit, out var own))
        {
            Status = T("FM_Evidence_LimitBad", "A limit is a whole number of MB a second. Leave it empty for automatic, or write 0 for no limit.");
            return;
        }

        var limits = new ReadingLimits(external, own) { PauseForBuilds = PauseForBuilds };
        await Task.Run(() => _services.Budget.Limits = limits);
        Status = T("FM_Evidence_LimitSaved", "The reading limits are saved. Running jobs follow them within seconds.");

        static bool Read(string text, out int? value)
        {
            value = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return true;
            }

            var ok = int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out var n) && n <= 100_000;
            value = ok ? n : null;
            return ok;
        }
    });

    /// <summary>What a handoff never holds, in words.</summary>
    private static string LeftOut(string kind) => kind switch
    {
        "absolutePaths" => T("FM_Evidence_LeftOutPaths", "folders of this PC"),
        "localFileReferences" => T("FM_Evidence_LeftOutFiles", "links to files on this PC"),
        "secrets" => T("FM_Evidence_LeftOutSecrets", "passwords and keys"),
        "emailAddresses" => T("FM_Evidence_LeftOutMail", "e-mail addresses"),
        "userName" => T("FM_Evidence_LeftOutUser", "your user name"),
        "computerName" => T("FM_Evidence_LeftOutPc", "the name of this PC"),
        _ => kind,
    };

    [RelayCommand]
    private Task PreviewHandoffAsync() => WithProject(async project =>
    {
        var manifest = await Task.Run(() => _services.Handoffs.BuildAsync(project.Id));
        if (manifest == null || Project?.Id != project.Id)
        {
            return;
        }

        var lines = new List<string>
        {
            F("FM_Evidence_PreviewHead", "{0}, commit {1}, results: {2}", manifest.Project.Name, manifest.Project.Commit ?? T("FM_Evidence_Unknown", "unknown"), manifest.Evidence.Count),
            F("FM_Evidence_PreviewLeftOut", "Left out: {0}", string.Join(", ", manifest.Redactions.Select(LeftOut))),
        };
        lines.AddRange(manifest.Work.Select(w => $"{w.Id}: {w.Title} ({string.Join(", ", new[] { w.State, w.Owner }.Where(p => p.Length > 0))})"));
        lines.AddRange(manifest.Unresolved.Select(u => $"{u.What}: {u.Why}"));
        Preview = string.Join(Environment.NewLine, lines);
        Status = T("FM_Evidence_PreviewShown", "This is what the handoff says. Nothing was written.");
    });

    [RelayCommand]
    private Task ExportHandoffAsync() => WithProject(async project =>
    {
        if (PickFolder(T("FM_Evidence_PickExport", "Choose the folder to write the handoff to")) is { } folder)
        {
            var file = await Task.Run(() => _services.Exchange.ExportAsync(project.Id, folder));
            Status = F("FM_Evidence_Exported", "Written: {0}", file);
        }
    });

    [RelayCommand]
    private Task ShareWithHermesAsync() => WithProject(async project =>
    {
        var file = await Task.Run(() => _services.Exchange.WriteExchange(project.Id));
        Status = F("FM_Evidence_HermesWritten", "The references for HermesProof are in {0}. Nothing was written into its own folder.", file);
    });

    [RelayCommand]
    private Task ImportHandoffsAsync() => RunAsync(async () =>
    {
        if (PickFolder(T("FM_Evidence_PickImport", "Choose the folder that holds the handoff")) is not { } folder)
        {
            return;
        }

        var (read, problems) = await Task.Run(() => _services.Exchange.Import(folder));
        await ShowReceivedAsync();
        Status = read.Count == 0 && problems.Count == 0
            ? T("FM_Evidence_NoHandoffs", "There is no handoff in that folder.")
            : string.Join(" ", problems.Prepend(F("FM_Evidence_Imported", "Handoffs read: {0}.", read.Count)));
    });

    [RelayCommand]
    private Task BindAsync(EvidenceHandoffRow? row) => row?.BoundTo is not { } project ? Task.CompletedTask : RunAsync(async () =>
    {
        if (await Task.Run(() => _services.Exchange.Bind(row.Id, project.Id)))
        {
            Status = F("FM_Evidence_TiedTo", "The handoff is about {0} on this PC.", project.Name);
        }

        await ShowReceivedAsync();
    });

    [RelayCommand]
    private Task ForgetHandoffAsync(EvidenceHandoffRow? row) => row == null ? Task.CompletedTask : RunAsync(async () =>
    {
        await Task.Run(() => _services.Exchange.Forget(row.Id));
        await ShowReceivedAsync();
    });

    [RelayCommand]
    private Task CompareHandoffAsync(EvidenceHandoffRow? row) => row == null ? Task.CompletedTask : RunAsync(async () =>
    {
        var matches = await Task.Run(() => _services.Exchange.CompareAsync(row.Id));
        row.Comparison = matches.Count == 0
            ? T("FM_Evidence_NothingToCompare", "There is no result to compare.")
            : string.Join(Environment.NewLine, matches.Select(m => $"{m.CheckId}: {m.Detail}"));
    });

    [RelayCommand(CanExecute = nameof(HasDraft))]
    private Task SaveReleaseAsync() => StoreReleaseAsync(false);

    [RelayCommand(CanExecute = nameof(HasDraft))]
    private Task SignOffAsync() => StoreReleaseAsync(true);

    private Task StoreReleaseAsync(bool signOff) => WithDraft(async project =>
    {
        var draft = new ReleaseDraft(project.Id, Version, Features, Limitations, Migration, Rollback);
        var saved = await Task.Run(() => _services.Releases.Save(draft, signOff));
        Status = !signOff ? T("FM_Evidence_ReleaseSaved", "Saved. A change needs a new sign-off.")
            : saved.SignedScope != null ? T("FM_Evidence_SignedOff", "Signed off for the commit checked out now.")
            : T("FM_Evidence_NoCommit", "The commit of this project is not known, so there is nothing to sign off.");
        await ShowReadinessAsync(project);
    });

    [RelayCommand(CanExecute = nameof(HasDraft))]
    private Task DrillPassedAsync() => RecordDrillAsync(true);

    [RelayCommand(CanExecute = nameof(HasDraft))]
    private Task DrillFailedAsync() => RecordDrillAsync(false);

    private Task RecordDrillAsync(bool passed) => WithDraft(async project =>
    {
        var recorded = await Task.Run(() => _services.Releases.RecordDrill(project.Id, passed, DrillNotes));
        Status = recorded
            ? T("FM_Evidence_DrillRecorded", "The rollback drill is recorded for this version and commit.")
            : T("FM_Evidence_DrillNot", "Save the version first; the commit of the project must be known too.");
        await ShowProjectAsync();
    });

    [RelayCommand]
    private Task ExportReleaseAsync() => WithProject(async project =>
    {
        if (PickFolder(T("FM_Evidence_PickRelease", "Choose the folder to write the release evidence to")) is { } folder)
        {
            var file = await Task.Run(() => _services.Exchange.ExportReleaseAsync(project.Id, folder));
            Status = F("FM_Evidence_Exported", "Written: {0}", file);
        }
    });

    private Task WithProject(Func<EvidenceProject, Task> work) => Project is not { } project ? Task.CompletedTask : RunAsync(() => work(project));

    /// <summary>For what writes the release fields: never while they are those of another project.</summary>
    private Task WithDraft(Func<EvidenceProject, Task> work) => HasDraft ? WithProject(work) : Task.CompletedTask;

    private async Task RunAsync(Func<Task> work)
    {
        Interlocked.Increment(ref _running);
        IsBusy = true;
        try
        {
            await work();
        }
        catch (OperationCanceledException)
        {
            // Another project was chosen meanwhile.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Status = ex.Message;
        }
        finally
        {
            IsBusy = Interlocked.Decrement(ref _running) > 0;
        }
    }

    private async Task ShowReceivedAsync()
    {
        var received = await Task.Run(_services.Exchange.Received);
        Received.Clear();
        foreach (var handoff in received)
        {
            Received.Add(new EvidenceHandoffRow(handoff, Projects));
        }
    }

    private async Task ShowProjectAsync()
    {
        _comparing?.Cancel();
        var token = (_comparing = new CancellationTokenSource()).Token;
        Receipts.Clear();
        Preview = string.Empty;
        if (!HasDraft)
        {
            // Another project: nothing of the one before stays, however long it takes to read this one.
            (DraftOf, Coordination) = (null, string.Empty);
            (Version, Features, Limitations, Migration, Rollback, DrillNotes) = (string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
            Blockers.Clear();
            ReleaseState = string.Empty;
        }

        if (Project is not { } project)
        {
            Coordination = T("FM_Evidence_NoProject", "Pin a project in the drive library first. Results, handoffs and releases belong to a project.");
            return;
        }

        if (!HasDraft)
        {
            // Before anything is compared, which can take long or fail. What the user types later stays until it is saved.
            var draft = await Task.Run(() => _services.Releases.Draft(project.Id), token);
            token.ThrowIfCancellationRequested();
            (Version, Features, Limitations, Migration, Rollback) = (draft.Version, draft.Features, draft.Limitations, draft.Migration, draft.Rollback);
            DraftOf = project.Id;
            ReleaseState = T("FM_Evidence_ReleaseComparing", "The results are being compared with the project first.");
        }

        var (receipts, hermes) = await Task.Run(() => (_services.Evidence.Of(project.Id).DistinctBy(r => r.CheckId).ToList(), _services.Hermes.Read(project.Id)), token);
        token.ThrowIfCancellationRequested();
        Coordination = !hermes.Present ? hermes.Problem ?? T("FM_Evidence_NoHermes", "This project has no HermesProof folder. Everything can be read; files are only changed through proposals you approve.")
            : hermes.Problem ?? F("FM_Evidence_Coordinated", "HermesProof looks after this project (open tasks: {0}, locks: {1}). It gives the locks and approvals, not Winhance.", hermes.Tasks.Count(t => t.IsOpen), hermes.Locks.Count);
        Receipts.Fill(receipts.Select(r => new EvidenceReceiptRow(r)));

        try
        {
            await CompareAllAsync(project, token);
            await ShowReadinessAsync(project);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            token.ThrowIfCancellationRequested(); // the trouble of a project that is not shown any more
            Blockers.Clear();
            ReleaseState = T("FM_Evidence_ReleaseUnknown", "The results could not be compared, so nothing can be said about the release now.");
            throw;
        }
    }

    private async Task CompareAllAsync(EvidenceProject project, CancellationToken token)
    {
        foreach (var row in Receipts.Where(r => !r.IsLookedAt).ToList())
        {
            row.IsLookedAt = true;
            // Quick ones are compared at once; the others when the user asks.
            var decision = await Task.Run(async () => _services.Checks.Cost(project.Id, row.CheckId).IsLarge ? null : await _services.Checks.LookAsync(project.Id, row.CheckId, ReadPriority.Interactive, null, token), token);
            token.ThrowIfCancellationRequested();
            if (decision == null)
            {
                row.CanCompare = true;
            }
            else
            {
                row.Show(decision);
            }
        }
    }

    /// <summary>What the release still needs, unless that takes much reading.</summary>
    private async Task ShowReadinessAsync(EvidenceProject project)
    {
        if (Project?.Id != project.Id)
        {
            return; // another one was chosen while this one was saved
        }

        var token = _comparing?.Token ?? default;
        var bundle = await Task.Run(async () => _services.Evidence.Of(project.Id).Select(r => r.CheckId).Distinct().Any(c => _services.Checks.Cost(project.Id, c).IsLarge) ? null : await _services.Releases.BuildAsync(project.Id, token), token);
        token.ThrowIfCancellationRequested();
        Blockers.Clear();
        foreach (var blocker in bundle?.Blockers ?? Array.Empty<ReleaseBlocker>())
        {
            Blockers.Add(blocker.Problem);
        }

        ReleaseState = bundle == null ? T("FM_Evidence_ReleaseLarge", "Some results have much to read. The evidence is put together when you export it.")
            : bundle.Ready ? T("FM_Evidence_Ready", "Ready: everything a release needs is here.")
            : F("FM_Evidence_NotReady", "Not ready. Still missing: {0}", bundle.Blockers.Count);
    }
}
