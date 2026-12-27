using System;
using System.Collections.Concurrent;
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
using Winhance.Infrastructure.Features.Agent;
using Winhance.Infrastructure.Features.AgentApp.Repairs;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>One step as the user reads it: what is done to what, how it is now, how it will be.</summary>
public sealed record RepairStepRow(int Number, string What, string Target, string Before, string After, string State, string Problem)
{
    public bool HasBefore => Before.Length > 0;

    public bool HasAfter => After.Length > 0;

    public StateTone Tone { get; init; }

    public bool HasState => State.Length > 0;

    public bool HasProblem => Problem.Length > 0;

    public override string ToString() => string.Join(". ", new[] { $"{Number}: {What} {Target}", Before, After, State, Problem }.Where(t => t.Length > 0));
}

/// <summary>What a plan to decide on and a run have in common: steps, and the files of long ones.</summary>
public abstract partial class RepairCard : ObservableObject
{
    /// <summary>Steps shown before "Show all".</summary>
    public const int FirstSteps = 20;

    /// <summary>From this many on, all steps scroll in a frame of their own.</summary>
    private const int ManySteps = 100;

    private readonly IReadOnlyList<RepairStepRow> _all;
    private readonly Func<IReadOnlyList<string>>? _readFiles;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Steps), nameof(HasMore), nameof(IsLong))]
    private bool _showsAll;

    [ObservableProperty]
    private bool _isFilesOpen;

    [ObservableProperty]
    private IReadOnlyList<string> _files = Array.Empty<string>();

    protected RepairCard(string key, string title, IReadOnlyList<RepairStepRow> steps, Func<IReadOnlyList<string>>? readFiles)
    {
        Key = key;
        Title = title;
        _all = steps;
        _readFiles = readFiles;
    }

    /// <summary>Gets what stays the same when the page reads everything again.</summary>
    public string Key { get; }

    public string Title { get; }

    public IReadOnlyList<RepairStepRow> Steps => ShowsAll || _all.Count <= FirstSteps ? _all : _all.Take(FirstSteps).ToList();

    public bool HasMore => !ShowsAll && _all.Count > FirstSteps;

    public bool IsLong => ShowsAll && _all.Count > ManySteps;

    public string MoreText => string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_ShowAll", "Show all {0} steps"), _all.Count);

    public string StepsText => _all.Count == 1 ? RepairsViewModel.T("FM_Repairs_OneStep", "What will happen: 1 step") : string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_Steps", "What will happen (steps: {0})"), _all.Count);

    public bool HasFiles => _readFiles != null;

    public override string ToString() => Title;

    /// <summary>Takes over what the user opened on the card it replaces.</summary>
    public virtual void Continue(RepairCard old)
    {
        ShowsAll = old.ShowsAll;
        IsFilesOpen = old.IsFilesOpen;
    }

    [RelayCommand]
    private void ShowAll() => ShowsAll = true;

    async partial void OnIsFilesOpenChanged(bool value)
    {
        if (value && Files.Count == 0 && _readFiles != null)
        {
            Files = await Task.Run(_readFiles);
        }
    }
}

/// <summary>A plan that waits for the user's yes or no.</summary>
public sealed partial class RepairPlanCard : RepairCard
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanApprove))]
    private bool _isUnderstood;

    public RepairPlanCard(RepairReview review, string kind, string needs, IReadOnlyList<RepairStepRow> steps, Func<IReadOnlyList<string>>? files)
        : base(review.Proposal.Id, review.Plan?.Title ?? review.Proposal.Title, steps, files)
    {
        Review = review;
        Kind = kind;
        Needs = needs;
    }

    public RepairReview Review { get; }

    /// <summary>Gets the kind of repair, in words.</summary>
    public string Kind { get; }

    /// <summary>Gets what it needs and why.</summary>
    public string Needs { get; }

    public string From => (Review.Proposal.Principal is { } who
            ? string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_From", "Proposed by {0} on {1}."), OutsideText.Name(who), When(Review.Proposal.CreatedUtc))
            : string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_FromYou", "Made by you on {0}."), When(Review.Proposal.CreatedUtc)))
        + " " + string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_Expires", "You can approve it until {0}."), When(Review.Proposal.ExpiresUtc));

    public IReadOnlyList<string> Notes => Review.Plan?.Notes ?? Array.Empty<string>();

    public bool HasNotes => Notes.Count > 0;

    public bool HasPlan => Review.Plan != null;

    public string Undo => Review.Plan?.Reversible != false
        ? RepairsViewModel.T("FM_Repairs_CanUndo", "You can undo it on this page, under \"Done before\". Each step is checked first, and Winhance says what it could not restore.")
        : RepairsViewModel.T("FM_Repairs_CannotUndo", "Winhance cannot take this back.");

    /// <summary>Gets a value indicating whether it cannot be taken back, so that the user has to say that this is understood.</summary>
    public bool AsksFirst => Review.Plan is { Reversible: false };

    public bool IsBlocked => !Review.Ruling.MayRun;

    public string Blocked => Review.Ruling.Reason ?? string.Empty;

    public bool CanApprove => !IsBlocked && (!AsksFirst || IsUnderstood);

    public override void Continue(RepairCard old)
    {
        base.Continue(old);
        IsUnderstood = old is RepairPlanCard { IsUnderstood: true };
    }

    internal static string When(DateTime utc) => utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
}

/// <summary>Something that ran, or was stopped while it ran.</summary>
public sealed class RepairRunCard : RepairCard
{
    public RepairRunCard(RepairRun run, IReadOnlyList<RepairStepRow> steps, string summary, ModelCopyState? models, Func<IReadOnlyList<string>>? files)
        : base(run.Id, run.Plan?.Title ?? RepairsViewModel.T("FM_Repairs_UnverifiedTitle", "A repair whose record cannot be trusted"), steps, files)
    {
        Run = run;
        Summary = summary;
        Models = models;
    }

    public RepairRun Run { get; }

    /// <summary>Gets what the operation says about its result.</summary>
    public string Summary { get; }

    public ModelCopyState? Models { get; }

    public string StateText => Run.State switch
    {
        RepairRunState.Running => RepairsViewModel.T("FM_Repairs_StateRunning", "Running"),
        RepairRunState.Interrupted => RepairsViewModel.T("FM_Repairs_StateInterrupted", "Interrupted: Winhance ended while it ran"),
        RepairRunState.Done => RepairsViewModel.T("FM_Repairs_StateDone", "Done and checked"),
        RepairRunState.Stopped => RepairsViewModel.T("FM_Repairs_StateStopped", "Stopped before the end"),
        RepairRunState.Undone => RepairsViewModel.T("FM_Repairs_StateUndone", "Undone"),
        RepairRunState.PartlyUndone => RepairsViewModel.T("FM_Repairs_StatePartlyUndone", "Undone in part"),
        _ => RepairsViewModel.T("FM_Repairs_StateUnverified", "Record not trusted"),
    };

    public StateTone Tone => Run.State switch
    {
        RepairRunState.Done => StateTone.Good,
        RepairRunState.Running or RepairRunState.Undone => StateTone.Plain,
        RepairRunState.Unverified => StateTone.Bad,
        _ => StateTone.Watch,
    };

    public string WhenText => RepairPlanCard.When(Run.StartedUtc);

    public string Problem => Run.Problem ?? string.Empty;

    public bool HasProblem => Problem.Length > 0;

    public bool HasSummary => Summary.Length > 0;

    public bool CanContinue => Run.Continue?.MayRun == true;

    public bool CanUndo => Run.Undo?.MayRun == true;

    /// <summary>Gets why it cannot be continued or undone now, when there is something to continue or undo.</summary>
    public string Blocked => string.Join(" ", new[]
    {
        Run.Continue is { MayRun: false, Reason: { } go } ? string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_CannotContinueNow", "It cannot go on now: {0}"), go) : null,
        Run.Undo is { MayRun: false, Reason: { } back } ? string.Format(CultureInfo.CurrentCulture, RepairsViewModel.T("FM_Repairs_CannotUndoNow", "It cannot be undone now: {0}"), back) : null,
    }.Where(t => t != null));

    public bool HasBlocked => Blocked.Length > 0;

    public bool IsModels => Models != null;

    public bool CanProposeOriginals => Models is { Checked: not null, ProposalId: null };

    public string ModelText => Models switch
    {
        null => string.Empty,
        { ProposalId: not null } => RepairsViewModel.T("FM_Repairs_ModelsProposed", "The originals are proposed for the Recycle Bin. You decide on that proposal like on any other."),
        { Checked: not null } => RepairsViewModel.T("FM_Repairs_ModelsChecked", "The copied models are complete. Point your app to the new folder and try them, then you can propose the originals for the Recycle Bin."),
        _ => RepairsViewModel.T("FM_Repairs_ModelsUnchecked", "The originals are still there. Check the copied models before you remove them: Winhance reads every part, your app is not started."),
    };
}

/// <summary>A kind of repair with its switch.</summary>
public sealed partial class RepairKindRow(RepairKind kind, Action<RepairKindRow> changed) : ObservableObject
{
    [ObservableProperty]
    private bool _isOn = kind.IsOn;

    public RepairKind Kind { get; } = kind;

    public string Title => Kind.Title;

    public bool CanChange => !Kind.TurnedOff;

    public string Detail => Kind.TurnedOff ? RepairsViewModel.T("FM_Repairs_KindOffHere", "Turned off on this PC (WINHANCE_FS_AGENT_OFF)")
        : IsOn ? RepairsViewModel.T("FM_Repairs_KindOn", "Allowed. Each plan still needs your approval.")
        : RepairsViewModel.T("FM_Repairs_KindOff", "Not allowed. Its plans can be reviewed but not run.");

    public override string ToString() => $"{Title}: {Detail}";

    partial void OnIsOnChanged(bool value)
    {
        OnPropertyChanged(nameof(Detail));
        changed(this);
    }
}

/// <summary>A model that can be chosen for a copy.</summary>
public sealed partial class RepairModelRow(StoredModel model) : ObservableObject
{
    [ObservableProperty]
    private bool _isPicked;

    public StoredModel Model { get; } = model;

    public bool CanPick => Model.Problem == null;

    public string Text => $"{Model.Name}, {FileItemViewModel.FormatBytes(Model.Bytes)}{(Model.Problem == null ? string.Empty : $" ({Model.Problem})")}";

    public override string ToString() => Text;
}

/// <summary>
/// Repairs (agent contract WF-23, WF-30, WF-36, WF-37): the page where the user decides. Plans of assistants and the
/// user's own wait here with every step written out; nothing runs before "Approve and run", nothing goes on by itself
/// after an interruption, and what ran can be taken back.
/// </summary>
public sealed partial class RepairsViewModel : ObservableObject
{
    private readonly IRepairBroker _broker;
    private readonly IRepairQueue _queue;
    private readonly ICopyPlanner _planner;
    private readonly ModelRelocation _models;
    private readonly IVolumeIdentityService _volumes;
    private readonly SemaphoreSlim _reading = new(1, 1);
    private readonly ConcurrentDictionary<(string Run, RepairRunState State, DateTime Ended), string> _summaries = new();
    private Task _allowing = Task.CompletedTask;
    private CancellationTokenSource? _stop;

    [ObservableProperty]
    private string _status = T("FM_Repairs_Intro", "Assistants and you propose changes here. You see every step before anything happens, and only what you approve runs.");

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblem))]
    private string _problem = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isRunning;

    [ObservableProperty]
    private string _progressText = string.Empty;

    [ObservableProperty]
    private double _percent;

    [ObservableProperty]
    private string _copySource = string.Empty;

    [ObservableProperty]
    private string _copyTarget = string.Empty;

    [ObservableProperty]
    private string _modelFolder = string.Empty;

    [ObservableProperty]
    private string _modelTarget = string.Empty;

    public RepairsViewModel(IRepairBroker broker, IRepairQueue queue, ICopyPlanner planner, ModelRelocation models, IVolumeIdentityService volumes, RepairWatchService? watch = null)
    {
        (_broker, _queue, _planner, _models, _volumes) = (broker, queue, planner, models, volumes);
        _broker.Changed += (_, _) => RefreshLater();
        _broker.Progress += (_, p) => OnUi(() => Show(p));
        if (watch != null)
        {
            watch.Arrived += (_, _) => RefreshLater();
        }
    }

    public ShortList<RepairPlanCard> Waiting { get; } = new(5);

    /// <summary>Gets the runs that ended with Winhance: shown first, because only the user can decide what becomes of them.</summary>
    public ObservableCollection<RepairRunCard> Interrupted { get; } = new();

    public ShortList<RepairRunCard> History { get; } = new(10);

    /// <summary>Gets the plans that were rejected or expired, one line each.</summary>
    public ObservableCollection<string> NotRun { get; } = new();

    public ObservableCollection<RepairKindRow> Kinds { get; } = new();

    public ObservableCollection<string> ModelFolders { get; } = new();

    public ObservableCollection<RepairModelRow> ModelRows { get; } = new();

    public bool HasProblem => Problem.Length > 0;

    public bool IsIdle => !IsRunning;

    /// <summary>Gets a value indicating whether the page was read once.</summary>
    public bool Loaded { get; private set; }

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string, string?> PickFolder { get; set; } = title =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>Runs something on the page's thread (replaced in tests).</summary>
    internal Action<Action> OnUi { get; set; } = action => System.Windows.Application.Current?.Dispatcher.BeginInvoke(action);

    internal static string T(string key, string english) => DriveAtlasViewModel.T(key, english);

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RefreshAsync()
    {
        await Task.WhenAny(_allowing); // a switch the user just turned counts
        await _reading.WaitAsync();
        try
        {
            var (waiting, runs, kinds, notRun, problem) = await Task.Run(() => (
                _broker.Waiting().Select(Card).ToList(),
                _broker.Runs().Select(Card).ToList(),
                _broker.Kinds(),
                _queue.List().Where(p => p.State is RepairProposalState.Rejected or RepairProposalState.Expired).Take(20).ToList(),
                _broker.Problem));
            // A plan that arrives is put below those on the page: it must not slide under the button the user is about to press.
            var places = Waiting.Select((c, i) => (c.Key, i)).ToDictionary(c => c.Key, c => c.i, StringComparer.Ordinal);
            Waiting.Fill(Continued(Waiting, waiting.OrderBy(c => places.GetValueOrDefault(c.Key, int.MaxValue))));
            var interrupted = Continued(Interrupted, runs.Where(r => r.Run.State == RepairRunState.Interrupted));
            Interrupted.Clear();
            interrupted.ForEach(Interrupted.Add);
            History.Fill(Continued(History, runs.Where(r => r.Run.State != RepairRunState.Interrupted)));
            NotRun.Clear();
            foreach (var p in notRun)
            {
                NotRun.Add(string.Format(CultureInfo.CurrentCulture, p.State == RepairProposalState.Rejected ? T("FM_Repairs_WasRejected", "{0}: rejected on {1}. Nothing was changed.") : T("FM_Repairs_HasExpired", "{0}: expired on {1}. Nothing was changed."), p.Title, RepairPlanCard.When(p.DecidedUtc ?? p.ExpiresUtc)));
            }

            Kinds.Clear();
            foreach (var kind in kinds)
            {
                Kinds.Add(new RepairKindRow(kind, Allow));
            }

            Problem = problem ?? string.Empty;
            Loaded = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
        finally
        {
            _reading.Release();
        }
    }

    [RelayCommand]
    private Task ApproveAsync(RepairPlanCard? card) => PageWork.TryAsync(async () =>
    {
        if (card is not { CanApprove: true, Review.Plan: { } plan })
        {
            return;
        }

        // The digest of what is on the page: a plan that is not exactly this one does not run.
        var (approval, ruling) = await Task.Run(() => _broker.Approve(card.Review.Proposal.Id, RepairPlanStore.Digest(plan)));
        if (approval == null)
        {
            Status = ruling.Reason!;
            await RefreshAsync();
            return;
        }

        await RunAsync(card.Title, stop => _broker.RunAsync(approval, stop));
    }, text => Status = text);

    [RelayCommand]
    private Task RejectAsync(RepairPlanCard? card) => PageWork.TryAsync(async () =>
    {
        if (card != null)
        {
            await Task.Run(() => _broker.Reject(card.Review.Proposal.Id));
            Status = string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_Rejected", "Rejected: {0}. Nothing was changed."), card.Title);
            await RefreshAsync();
        }
    }, text => Status = text);

    [RelayCommand]
    private Task ContinueAsync(RepairRunCard? card) => card is { CanContinue: true } ? RunAsync(card.Title, stop => _broker.ContinueAsync(card.Run.Id, stop)) : Task.CompletedTask;

    [RelayCommand]
    private Task UndoAsync(RepairRunCard? card) => card is { CanUndo: true } ? RunAsync(card.Title, stop => _broker.UndoAsync(card.Run.Id, stop)) : Task.CompletedTask;

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private Task CheckModelsAsync(RepairRunCard? card) => card is { IsModels: true }
        ? WorkAsync(card.Title, async stop => (await _models.CheckAsync(card.Run, new Progress<RepairProgress>(Show), stop)).Text)
        : Task.CompletedTask;

    [RelayCommand]
    private Task ProposeOriginalsAsync(RepairRunCard? card) => card is { CanProposeOriginals: true }
        ? WorkAsync(card.Title, async _ => (await _models.ProposeOriginalsAsync(card.Run)).Text)
        : Task.CompletedTask;

    [RelayCommand]
    private void PickCopySource() => CopySource = PickFolder(T("FM_Repairs_PickSource", "Choose the folder to copy")) ?? CopySource;

    [RelayCommand]
    private void PickCopyTarget() => CopyTarget = PickFolder(T("FM_Repairs_PickTarget", "Choose the folder the copy goes into")) ?? CopyTarget;

    [RelayCommand]
    private void PickModelTarget() => ModelTarget = PickFolder(T("FM_Repairs_PickModelTarget", "Choose the new model folder")) ?? ModelTarget;

    [RelayCommand]
    private async Task PickModelFolderAsync()
    {
        if (PickFolder(T("FM_Repairs_PickModels", "Choose the folder your models are in")) is { } folder)
        {
            ModelFolder = folder;
            await FindModelsAsync();
        }
    }

    [RelayCommand]
    private Task UseModelFolderAsync(string? folder)
    {
        ModelFolder = folder ?? string.Empty;
        return FindModelsAsync();
    }

    /// <summary>Makes a plan of a folder copy; it then waits above like any other.</summary>
    [RelayCommand]
    private Task PlanCopyAsync()
    {
        var (source, target) = (CopySource, CopyTarget);
        return PlanAsync(stop => _planner.PlanCopy(source, target, cancellationToken: stop));
    }

    [RelayCommand]
    private Task PlanModelsAsync()
    {
        var (folder, target, picked) = (ModelFolder, ModelTarget, ModelRows.Where(m => m.IsPicked).Select(m => m.Model.Name).ToList());
        return PlanAsync(stop => _planner.PlanModels(folder, picked, target, cancellationToken: stop));
    }

    /// <summary>Lists the models of the chosen folder, or finds the model folders first.</summary>
    [RelayCommand]
    private Task FindModelsAsync() => PageWork.TryAsync(async () =>
    {
        var asked = ModelFolder;
        var (folders, folder, store) = await Task.Run(() =>
        {
            var known = _planner.ModelFolders();
            var use = asked.Length > 0 ? asked : known.FirstOrDefault() ?? string.Empty;
            try
            {
                return (known, use, use.Length == 0 ? null : _planner.ReadModels(use));
            }
            catch (InvalidOperationException)
            {
                return (known, use, null);
            }
        });
        ModelFolders.Clear();
        foreach (var known in folders)
        {
            ModelFolders.Add(known);
        }

        ModelFolder = folder;
        ModelRows.Clear();
        foreach (var model in store?.Models ?? Array.Empty<StoredModel>())
        {
            ModelRows.Add(new RepairModelRow(model));
        }

        Status = ModelRows.Count > 0 ? string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_ModelsFound", "Models in {1}: {0}. Choose which to copy."), ModelRows.Count, folder)
            : folder.Length == 0 ? T("FM_Repairs_NoModelFolder", "No model folder of Ollama or LM Studio was found. Choose the folder yourself.")
            : string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_NoModels", "No models of Ollama or LM Studio are in {0}."), folder);
    }, text => Status = text);

    private Task PlanAsync(Func<CancellationToken, RepairPlan> make) => WorkAsync(T("FM_Repairs_Planning", "Listing the files"), stop => Task.Run(() =>
    {
        try
        {
            var plan = make(stop);
            var result = _queue.Propose("app-" + Guid.NewGuid().ToString("N"), plan.Id, plan.Operation, null);
            return result.Problem ?? string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_Planned", "The plan \"{0}\" waits for your review. Nothing was copied yet."), plan.Title);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return ex.Message;
        }
    }));

    private Task RunAsync(string title, Func<CancellationToken, Task<RepairOutcome>> run) => WorkAsync(title, async stop =>
    {
        var outcome = await run(stop);
        var state = outcome.Run == null || !outcome.Ruling.MayRun ? null : outcome.Run;
        return state == null ? outcome.Ruling.Reason!
            : state.State switch
            {
                RepairRunState.Done => string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_IsDone", "Done and checked: {0}."), title),
                RepairRunState.Undone => string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_IsUndone", "Undone: {0}."), title),
                RepairRunState.PartlyUndone => string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_IsPartlyUndone", "Undone in part: {0}. The steps say what stays and why."), title),
                _ => string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_IsStopped", "Not finished: {0}. {1}"), title, state.Problem ?? state.Steps.FirstOrDefault(s => s.Problem != null)?.Problem),
            };
    });

    /// <summary>Does one thing at a time with its progress and a Stop button, then reads the page again.</summary>
    private async Task WorkAsync(string title, Func<CancellationToken, Task<string>> work)
    {
        if (IsRunning)
        {
            Status = T("FM_Repairs_Busy", "Something is running. Wait for it, or stop it.");
            return;
        }

        using var stop = new CancellationTokenSource();
        (_stop, IsRunning, Percent, ProgressText) = (stop, true, 0, title);
        try
        {
            Status = await work(stop.Token);
        }
        catch (OperationCanceledException)
        {
            Status = T("FM_Repairs_YouStopped", "You stopped it.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
        finally
        {
            (_stop, IsRunning, ProgressText) = (null, false, string.Empty);
        }

        await RefreshAsync();
    }

    private void Show(RepairProgress p)
    {
        if (IsRunning)
        {
            Percent = p.Total > 0 ? Math.Min(100, p.Done * 100.0 / p.Total) : 0;
            ProgressText = string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_Progress", "{0} of {1}. {2}"), FileItemViewModel.FormatBytes(p.Done), FileItemViewModel.FormatBytes(p.Total), p.Text);
        }
    }

    private void Allow(RepairKindRow row) => _allowing = AllowAsync(row.Kind.Operation, row.IsOn);

    /// <summary>Not on the page's thread: the switch waits while the broker reads the record of a long repair.</summary>
    private async Task AllowAsync(string operation, bool on)
    {
        await Task.WhenAny(_allowing); // one after the other, so the last one holds
        try
        {
            await Task.Run(() => _broker.Allow(operation, on));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    private void RefreshLater()
    {
        if (Loaded)
        {
            OnUi(() => RefreshCommand.Execute(null));
        }
    }

    private RepairPlanCard Card(RepairReview review)
    {
        var plan = review.Plan;
        var kind = _broker.Kinds().FirstOrDefault(k => k.Operation == review.Proposal.Operation)?.Title ?? review.Proposal.Operation;
        var drives = plan == null ? string.Empty : string.Join(", ", _volumes.Current().Volumes.Where(v => plan.Volumes.ContainsKey(v.Id)).Select(v => v.Root == null ? v.DisplayName : $"{v.DisplayName} ({v.Root.TrimEnd('\\')})"));
        var needs = string.Format(CultureInfo.CurrentCulture, T("FM_Repairs_NeedsRights", "It runs inside Winhance, with the administrator rights Winhance has already, because files and settings of other programs can be out of reach without them. It does only the steps above.")
                                  + (drives.Length == 0 ? string.Empty : " " + T("FM_Repairs_NeedsDrives", "It holds only for these drives as they are attached now: {0}.")), drives);
        var steps = plan?.Steps.Select((s, i) => new RepairStepRow(i + 1, char.ToUpper(s.Verb[0], CultureInfo.CurrentCulture) + s.Verb[1..], s.Target, s.Before ?? string.Empty, s.After ?? string.Empty, string.Empty, review.StepProblems[i] ?? string.Empty)).ToList() ?? new List<RepairStepRow>();
        return new RepairPlanCard(review, kind, needs, steps, FilesOf(plan));
    }

    private RepairRunCard Card(RepairRun run)
    {
        var steps = run.Plan?.Steps.Select((s, i) => new RepairStepRow(i + 1, char.ToUpper(s.Verb[0], CultureInfo.CurrentCulture) + s.Verb[1..], s.Target, s.Before ?? string.Empty, s.After ?? string.Empty, NameOf(run.Steps[i].State), run.Steps[i].Problem ?? string.Empty) { Tone = ToneOf(run.Steps[i].State) }).ToList() ?? new List<RepairStepRow>();
        return new RepairRunCard(run, steps, SummaryOf(run), _models.Of(run), FilesOf(run.Plan));
    }

    /// <summary>What the operation says about the first steps of a run. That reads their lists of files, which can be long,
    /// and says the same for ever once the run has ended.</summary>
    private string SummaryOf(RepairRun run)
    {
        if (run.Plan is not { } plan || !_broker.HasDetails(plan))
        {
            return string.Empty;
        }

        return run.EndedUtc is { } ended ? _summaries.GetOrAdd((run.Id, run.State, ended), _ => Read()) : Read();

        string Read() => string.Join(" ", plan.Steps.Select((_, i) => _broker.Details(plan, i)?.Summary).Where(t => t != null).Take(5));
    }

    /// <summary>Reads the files of a plan's steps when the user opens them; null when its steps have none.</summary>
    private Func<IReadOnlyList<string>>? FilesOf(RepairPlan? plan) => plan == null || !_broker.HasDetails(plan)
        ? null
        : () => plan.Steps.SelectMany((s, i) => (plan.Steps.Count > 1 ? new[] { $"{i + 1}: {s.Target}" } : Array.Empty<string>()).Concat(_broker.Details(plan, i)!.Lines)).ToList();

    private static StateTone ToneOf(RepairStepState state) => state switch
    {
        RepairStepState.Verified => StateTone.Good,
        RepairStepState.Prepared or RepairStepState.Applied or RepairStepState.Kept => StateTone.Watch,
        RepairStepState.Failed => StateTone.Bad,
        _ => StateTone.Plain,
    };

    private static string NameOf(RepairStepState state) => state switch
    {
        RepairStepState.Waiting => T("FM_Repairs_StepWaiting", "Not started"),
        RepairStepState.Prepared => T("FM_Repairs_StepPrepared", "Started, and not known how far it got"),
        RepairStepState.Applied => T("FM_Repairs_StepApplied", "Made, not checked yet"),
        RepairStepState.Verified => T("FM_Repairs_StepVerified", "Made and checked"),
        RepairStepState.Skipped => T("FM_Repairs_StepSkipped", "Left out"),
        RepairStepState.Failed => T("FM_Repairs_StepFailed", "Not finished"),
        RepairStepState.Compensated => T("FM_Repairs_StepCompensated", "Taken back"),
        _ => T("FM_Repairs_StepKept", "Could not be taken back"),
    };

    /// <summary>The cards read again, with what the user opened on those they replace.</summary>
    private static List<T> Continued<T>(IEnumerable<T> shown, IEnumerable<T> now)
        where T : RepairCard
    {
        var old = shown.ToDictionary(c => c.Key, StringComparer.Ordinal);
        var cards = now.ToList();
        foreach (var card in cards)
        {
            if (old.TryGetValue(card.Key, out var before))
            {
                card.Continue(before);
            }
        }

        return cards;
    }
}
