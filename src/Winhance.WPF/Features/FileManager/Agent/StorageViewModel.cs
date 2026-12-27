using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Agent;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AgentApp;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>A place to make a plan of: a drive, a project, the folders of AI models or a chosen folder.</summary>
public sealed record StoragePlaceChoice(string Name, IReadOnlyList<string> Roots)
{
    public override string ToString() => Name;
}

/// <summary>A goal in the user's words.</summary>
public sealed record StorageGoalChoice(StorageGoal Goal, string Name, string Explanation)
{
    public override string ToString() => Name;
}

/// <summary>One number of a plan with what it means.</summary>
public sealed record StorageNumberRow(string Title, string Value, string Meaning)
{
    public override string ToString() => $"{Title}: {Value}. {Meaning}";
}

/// <summary>Why files are kept, or why they are not.</summary>
public sealed record StorageReasonRow(string Class, string Reason, string Amount, string Examples)
{
    public bool HasExamples => Examples.Length > 0;

    public override string ToString() => $"{Class}: {Reason}. {Amount}";
}

/// <summary>An AI model found by the plan.</summary>
public sealed record StorageModelRow(string Name, string Detail, string Risk)
{
    public bool HasRisk => Risk.Length > 0;

    public override string ToString() => $"{Name}. {Detail} {Risk}".TrimEnd();
}

/// <summary>Something that could go, to tick.</summary>
public sealed partial class StorageCandidateRow(StorageCandidate candidate) : ObservableObject
{
    [ObservableProperty]
    private bool _isTicked;

    public StorageCandidate Candidate { get; } = candidate;

    public bool CanTick => Candidate.Blocked == null;

    public string Name => $"{Candidate.Name} · {FileItemViewModel.FormatBytes(Candidate.Bytes)}";

    public string Kind => Candidate.IsVerified ? StorageViewModel.T("FM_Storage_KindVerified", "Verified") : StorageViewModel.T("FM_Storage_KindLikely", "Likely");

    public string Reason => string.Join(' ', new[] { Candidate.Reason, Candidate.Blocked }.Where(t => t != null));

    public string Where => Candidate.KeptCopy == null
        ? string.Join('\n', Candidate.Items.Select(i => i.Path))
        : string.Format(CultureInfo.CurrentCulture, StorageViewModel.T("FM_Storage_Kept", "{0}\nKept: {1}"), Candidate.Items[0].Path, Candidate.KeptCopy);

    public bool HasWhere => Where.Length > 0;

    public override string ToString() => $"{Name}. {Kind}. {Reason}";
}

/// <summary>
/// The storage plan page: choose a place and a goal, read the numbers in words, see what is protected and why, tick what
/// may go. Ticked items become a proposal; the user approves it in its own review. The page itself deletes nothing.
/// </summary>
public sealed partial class StorageViewModel : ObservableObject, IAgentJobProgress
{
    private readonly IStoragePlanner _planner;
    private readonly IStorageCleanup _cleanup;
    private readonly IVolumeIdentityService _volumes;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(MakeCommand))]
    private StoragePlaceChoice? _place;

    [ObservableProperty]
    private StorageGoalChoice _goal;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan), nameof(HasModels), nameof(HasCandidates), nameof(HasOtherReasons))]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand), nameof(ExportModelsCommand))]
    private StoragePlan? _plan;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasReceipt))]
    private StorageReceipt? _receipt;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = T("FM_Storage_Intro", "Choose a place and what you want to do with it. Winhance reads every file, says what is protected and why, and what could go. Nothing is changed.");

    [ObservableProperty]
    private string _protectedTitle = string.Empty;

    [ObservableProperty]
    private string _otherTitle = string.Empty;

    public StorageViewModel(IStoragePlanner planner, IStorageCleanup cleanup, IVolumeIdentityService volumes)
    {
        _planner = planner;
        _cleanup = cleanup;
        _volumes = volumes;
        Goals = new[]
        {
            new StorageGoalChoice(StorageGoal.Inspect, T("FM_Storage_GoalInspect", "See what could be freed"), T("FM_Storage_GoalInspectTip", "Finds exact copies, what can be built or downloaded again, and the AI models of Ollama and LM Studio.")),
            new StorageGoalChoice(StorageGoal.Backup, T("FM_Storage_GoalBackup", "Plan a backup"), T("FM_Storage_GoalBackupTip", "Says what a backup must hold. What it may leave out is listed in full, with the reason. An unknown file is never left out.")),
            new StorageGoalChoice(StorageGoal.Retire, T("FM_Storage_GoalRetire", "Retire this place"), T("FM_Storage_GoalRetireTip", "Says what would be lost if this folder or drive were erased or given away. Copies inside it do not count.")),
            new StorageGoalChoice(StorageGoal.Relocate, T("FM_Storage_GoalRelocate", "Move it to another drive"), T("FM_Storage_GoalRelocateTip", "Says what can move, how much room it needs there, and what has to stay or be built again.")),
        };
        _goal = Goals[0];
    }

    public ObservableCollection<StoragePlaceChoice> Places { get; } = new();

    public IReadOnlyList<StorageGoalChoice> Goals { get; }

    public ObservableCollection<StorageNumberRow> Numbers { get; } = new();

    public ShortList<StorageReasonRow> ProtectedReasons { get; } = new(40);

    public ShortList<StorageReasonRow> OtherReasons { get; } = new(40);

    public ObservableCollection<StorageCandidateRow> Candidates { get; } = new();

    public ObservableCollection<StorageModelRow> Models { get; } = new();

    public ObservableCollection<string> Notes { get; } = new();

    public bool HasPlan => Plan != null;

    public bool HasModels => Plan?.Models.Count > 0;

    public bool HasCandidates => Plan?.Candidates.Count > 0;

    public bool HasOtherReasons => OtherReasons.Count > 0;

    public bool HasReceipt => Receipt != null;

    /// <summary>Opens a proposal's review (set by the page).</summary>
    public Action<string>? OpenProposal { get; set; }

    /// <summary>Asks for a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string?> PickFolder { get; set; } = () =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = T("FM_Storage_PickTitle", "Choose the folder to plan for") };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>Asks where to save, given a proposed name (replaced in tests); null when nothing was chosen.</summary>
    internal Func<string, string?> PickFile { get; set; } = name =>
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { FileName = name, DefaultExt = ".json", Filter = "JSON|*.json" };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    };

    internal static string T(string key, string english) => DriveAtlasViewModel.T(key, english);

    /// <summary>The page was opened: lists the places once, and looks again at what came of the plan.</summary>
    public async Task ShowAsync()
    {
        if (Places.Count == 0)
        {
            foreach (var place in await Task.Run(FindPlaces))
            {
                Places.Add(place);
            }

            Place = Places.FirstOrDefault();
        }

        await MeasureAsync();
    }

    void IAgentJobProgress.Report(long completed, long total, string unit) => Status = total > 0
        ? Format("FM_Storage_Comparing", "Comparing files that may be copies: {0:N0} of {1:N0}…", completed, total)
        : Format("FM_Storage_Reading", "Reading: {0:N0} files so far…", completed);

    private List<StoragePlaceChoice> FindPlaces()
    {
        var now = _volumes.Current();
        var places = now.Volumes.Where(v => v.IsOnline).Select(v => new StoragePlaceChoice($"{v.DisplayName} ({v.Root})", new[] { v.Root! })).ToList();
        places.AddRange(now.Projects.Select(p => _volumes.Locate(p.Id)).Where(l => l?.Path != null).Select(l => new StoragePlaceChoice(Format("FM_Storage_PlaceProject", "Project {0}", l!.Project.Name), new[] { l.Path! })));
        if (ModelFolders.Present() is { Count: > 0 } models)
        {
            places.Add(new StoragePlaceChoice(T("FM_Storage_PlaceModels", "AI models of Ollama and LM Studio"), models));
        }

        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (Directory.Exists(downloads))
        {
            places.Add(new StoragePlaceChoice(T("FM_Storage_PlaceDownloads", "Downloads"), new[] { downloads }));
        }

        return places;
    }

    [RelayCommand]
    private void ChooseFolder()
    {
        if (PickFolder() is { } folder)
        {
            var place = Places.FirstOrDefault(p => p.Roots.Count == 1 && p.Roots[0].Equals(folder, StringComparison.OrdinalIgnoreCase));
            if (place == null)
            {
                Places.Add(place = new StoragePlaceChoice(folder, new[] { folder }));
            }

            Place = place;
        }
    }

    private bool CanMake() => Place != null;

    [RelayCommand(CanExecute = nameof(CanMake), IncludeCancelCommand = true)]
    private async Task MakeAsync(CancellationToken stop)
    {
        IsBusy = true;
        Receipt = null;
        Show(null);
        try
        {
            var plan = await _planner.MakeAsync(new StorageRequest(Goal.Goal, Place!.Roots), this, stop);
            Show(plan);
            Status = plan.IsComplete
                ? Format("FM_Storage_Made", "Files read: {0:N0}, folders: {1:N0}, on the disk: {2}.", plan.Totals.Files, plan.Totals.Folders, Size(plan.Totals.AllocatedBytes))
                : Format("FM_Storage_MadePartly", "Files read: {0:N0}. Places that could not be read: {1:N0}. They are listed in the export.", plan.Totals.Files, plan.ProblemCount);
        }
        catch (OperationCanceledException)
        {
            Status = T("FM_Storage_Cancelled", "Stopped. No plan was made.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Status = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Show(StoragePlan? plan)
    {
        foreach (var row in Candidates)
        {
            row.PropertyChanged -= OnTicked;
        }

        ProtectedReasons.Clear();
        OtherReasons.Clear();
        Candidates.Clear();
        Models.Clear();
        Notes.Clear();
        var reasons = (plan?.Reasons ?? Array.Empty<StorageReason>()).ToLookup(r => r.Class is StorageClass.Unknown or StorageClass.Unique or StorageClass.Protected or StorageClass.System, RowOf);
        ProtectedReasons.Fill(reasons[true]);
        OtherReasons.Fill(reasons[false]);

        foreach (var candidate in plan?.Candidates ?? Array.Empty<StorageCandidate>())
        {
            var row = new StorageCandidateRow(candidate);
            row.PropertyChanged += OnTicked;
            Candidates.Add(row);
        }

        foreach (var model in plan?.Models ?? Array.Empty<StorageModel>())
        {
            Models.Add(RowOf(model));
        }

        foreach (var note in plan?.Notes ?? Array.Empty<string>())
        {
            Notes.Add(note);
        }

        Plan = plan;
        var moving = plan?.Goal == StorageGoal.Relocate;
        ProtectedTitle = moving ? T("FM_Storage_MovesTitle", "What moves, what stays, and why") : T("FM_Storage_ProtectedTitle", "What is protected, and why");
        OtherTitle = plan?.Goal == StorageGoal.Inspect ? T("FM_Storage_MayGoTitle", "What may go, and why") : T("FM_Storage_LeftOutTitle", "What is not needed from here, and why");
        ShowNumbers();
    }

    private void OnTicked(object? sender, PropertyChangedEventArgs e)
    {
        ShowNumbers();
        ProposeCommand.NotifyCanExecuteChanged();
    }

    partial void OnReceiptChanged(StorageReceipt? value) => ShowNumbers();

    /// <summary>The four numbers of the goal. They are never added up: each has its own condition.</summary>
    private void ShowNumbers()
    {
        Numbers.Clear();
        if (Plan is not { } plan)
        {
            return;
        }

        var verified = T("FM_Storage_Verified", "Verified");
        var likely = T("FM_Storage_Likely", "Likely");
        if (plan.Goal == StorageGoal.Inspect)
        {
            var ticked = Candidates.Where(c => c.IsTicked).ToList();
            Numbers.Add(new StorageNumberRow(verified, Size(plan.Totals.VerifiedBytes), T("FM_Storage_VerifiedInspect", "Exact copies of files that are kept, compared in full.")));
            Numbers.Add(new StorageNumberRow(likely, Size(plan.Totals.LikelyBytes), T("FM_Storage_LikelyInspect", "Only if you can build, download or install it again. Each reason says which.")));
            Numbers.Add(new StorageNumberRow(T("FM_Storage_Selected", "Selected"), Size(ticked.Sum(c => c.Candidate.Bytes)), Format("FM_Storage_SelectedInspect", "Items ticked below: {0:N0}.", ticked.Count)));
            Numbers.Add(Measured());
            return;
        }

        Numbers.Add(new StorageNumberRow(verified, Size(plan.Totals.VerifiedBytes), T("FM_Storage_VerifiedCopy", "Verified to exist elsewhere.")));
        Numbers.Add(plan.Goal == StorageGoal.Relocate
            ? new StorageNumberRow(likely, Size(plan.Totals.LikelyBytes), T("FM_Storage_LikelyRelocate", "Comes free here once the copy on the other drive is verified and you remove the originals."))
            : new StorageNumberRow(likely, Size(plan.Totals.LikelyBytes), T("FM_Storage_LikelyCopy", "Can probably be built or downloaded again, so it is left out. Not checked.")));
        Numbers.Add(new StorageNumberRow(T("FM_Storage_Protected", "Protected"), Size(plan.Totals.ProtectedBytes), plan.Goal switch
        {
            StorageGoal.Backup => T("FM_Storage_ProtectedBackup", "Must be in the backup, unknown files too."),
            StorageGoal.Retire => T("FM_Storage_ProtectedRetire", "Would be lost. Copy it before you erase this place."),
            _ => T("FM_Storage_ProtectedRelocate", "Stays here: it belongs to Windows, a program or the cloud."),
        }));
        Numbers.Add(new StorageNumberRow(T("FM_Storage_Room", "Room needed"), Size(plan.DestinationBytes), Format("FM_Storage_RoomText", "The most it can need at the other end. Files to copy: {0:N0}. Left out: {1:N0}, each listed in the export.", plan.IncludedFiles, plan.OmittedFiles)));
    }

    private StorageNumberRow Measured()
    {
        var title = T("FM_Storage_Measured", "Measured");
        var none = T("FM_Storage_MeasuredNone", "Nothing yet");
        return Receipt switch
        {
            null => new StorageNumberRow(title, none, T("FM_Storage_MeasuredNoneText", "What the drive's free space really did, once something was removed.")),
            { State: StorageReceiptState.Waiting } => new StorageNumberRow(title, none, T("FM_Storage_MeasuredWaiting", "The proposal waits for your approval.")),
            { State: StorageReceiptState.NothingDone } => new StorageNumberRow(title, none, T("FM_Storage_MeasuredNothing", "The proposal was rejected, undone or expired. Nothing was removed.")),
            { MeasuredBytes: { } change } receipt => new StorageNumberRow(title, (change < 0 ? "−" : string.Empty) + Size(Math.Abs(change)), receipt.State == StorageReceiptState.InRecycleBin
                ? Format("FM_Storage_MeasuredBin", "{0} are in the Recycle Bin and take their room until you empty it. This is how free space changed so far, other programs included.", Size(receipt.RecycledBytes))
                : Format("FM_Storage_MeasuredGone", "How free space changed since {0} were removed, other programs included.", Size(receipt.RecycledBytes))),
            _ => new StorageNumberRow(title, T("FM_Storage_MeasuredUnknown", "unknown"), T("FM_Storage_MeasuredUnknownText", "The drive's free space could not be read.")),
        };
    }

    private static StorageReasonRow RowOf(StorageReason reason) =>
        new(ClassName(reason.Class), reason.Text, Format("FM_Storage_Amount", "Files: {0:N0} · {1}", reason.Files, Size(reason.Bytes)), string.Join('\n', reason.Examples.Take(2)));

    private static StorageModelRow RowOf(StorageModel model)
    {
        var detail = string.Join(" · ", new[]
        {
            model.Program == "File" ? T("FM_Storage_ModelFile", "a file of its own") : model.Program,
            model.Architecture,
            model.SizeLabel,
            model.Quantization ?? T("FM_Storage_ModelNoQuant", "quantisation unknown"),
            Size(model.Bytes),
            model.IsComplete ? null : T("FM_Storage_ModelParts", "parts are missing"),
            model.FreesBytes > 0 ? Format("FM_Storage_ModelFrees", "removing it frees {0}", Size(model.FreesBytes)) : T("FM_Storage_ModelFreesNothing", "nothing is offered of it"),
        }.Where(t => !string.IsNullOrEmpty(t)));
        var risk = string.Join(' ', new[]
        {
            model.CustomRisk.Count > 0 ? Format("FM_Storage_ModelCustom", "May be your own: {0}.", string.Join("; ", model.CustomRisk)) : null,
            model.SharedWith.Count > 0 ? Format("FM_Storage_ModelShared", "Shares parts with {0}.", string.Join(", ", model.SharedWith)) : null,
            model.Replacement != null ? Format("FM_Storage_ModelReplacement", "Can be had again from: {0} (not checked).", model.Replacement) : null,
        }.Where(t => t != null));
        return new StorageModelRow(model.Name, detail, risk);
    }

    private static string ClassName(StorageClass kind) => kind switch
    {
        StorageClass.Unknown => T("FM_Storage_ClassUnknown", "Unknown, so kept"),
        StorageClass.Unique => T("FM_Storage_ClassUnique", "Only here"),
        StorageClass.Protected => T("FM_Storage_ClassProtected", "Protected"),
        StorageClass.VerifiedElsewhere => T("FM_Storage_ClassVerified", "Verified copy"),
        StorageClass.Generated => T("FM_Storage_ClassGenerated", "Built by a tool"),
        StorageClass.Redistributable => T("FM_Storage_ClassRedistributable", "From the internet"),
        StorageClass.System => T("FM_Storage_ClassSystem", "Windows"),
        _ => T("FM_Storage_ClassBin", "In the Recycle Bin"),
    };

    private bool CanPropose() => Candidates.Any(c => c.IsTicked);

    /// <summary>Checks the ticked items again and turns them into a proposal, then opens its review.</summary>
    [RelayCommand(CanExecute = nameof(CanPropose))]
    private async Task ProposeAsync()
    {
        if (Plan is not { } plan)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var ticked = Candidates.Where(c => c.IsTicked).Select(c => c.Candidate.Number).ToList();
            var result = await Task.Run(() => _cleanup.ProposeAsync(plan, ticked));
            Receipt = result.Receipt ?? Receipt;
            var refused = string.Join(' ', result.Refused.Take(3).Select(r => $"{Path.GetFileName(r.Path)}: {r.Reason}."));
            Status = result.Receipt == null
                ? Format("FM_Storage_NotProposed", "Nothing was proposed. {0}", refused)
                : Format("FM_Storage_Proposed", "Proposed {0} for the Recycle Bin. Nothing moves until you approve it. {1}", Size(result.Receipt.SelectedBytes), refused).TrimEnd();
            if (result.Receipt is { } receipt)
            {
                OpenProposal?.Invoke(receipt.ProposalId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Looks at the proposal and the free space again.</summary>
    [RelayCommand]
    private async Task MeasureAsync()
    {
        if (Plan is not { } plan || Receipt == null)
        {
            return;
        }

        try
        {
            Receipt = await Task.Run(() => _cleanup.MeasureAsync(plan.Id)) ?? Receipt;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(HasPlan))]
    private Task ExportAsync() => SaveAsync("storage-plan.json", (file, plan) => StorageExport.WritePlan(file, plan, _planner.Omissions(plan.Id)));

    [RelayCommand(CanExecute = nameof(HasModels))]
    private Task ExportModelsAsync() => SaveAsync("model-list.json", StorageExport.WriteModels);

    private async Task SaveAsync(string name, Action<string, StoragePlan> write)
    {
        if (Plan is not { } plan || PickFile(name) is not { } file)
        {
            return;
        }

        try
        {
            await Task.Run(() => write(file, plan));
            Status = Format("FM_Storage_Exported", "Saved to {0}.", file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    private static string Format(string key, string english, params object[] values) => string.Format(CultureInfo.CurrentCulture, T(key, english), values);

    private static string Size(long bytes) => FileItemViewModel.FormatBytes(bytes);
}
