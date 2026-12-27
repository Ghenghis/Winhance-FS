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
using Winhance.Infrastructure.Features.Agent.Toolchain;
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>A pinned project to choose.</summary>
public sealed record ToolchainProject(string Id, string Name)
{
    public override string ToString() => Name;
}

/// <summary>One thing that was checked: its name, how it stands in words, why, and what to do about it.</summary>
public sealed record ToolchainRow(string Title, string State, string Detail, string Next = "")
{
    public StateTone Tone { get; init; }

    public bool HasNext => Next.Length > 0;

    public override string ToString() => $"{Title}: {State}. {Detail} {Next}".TrimEnd();
}

/// <summary>A run to compare.</summary>
public sealed record ToolchainRun(PerformanceCapture Capture)
{
    public override string ToString() => string.Join(" · ", new[] { Capture.Name, Capture.Route, Capture.Gpu, Capture.CapturedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) }.Where(t => !string.IsNullOrEmpty(t)));
}

/// <summary>A part of a game that feedback can be about.</summary>
public sealed partial class ToolchainPart(string id, string name) : ObservableObject
{
    [ObservableProperty]
    private bool _isChosen;

    public string Id { get; } = id;

    public string Name { get; } = name;
}

/// <summary>One feedback item. The note is typed before asking for changes.</summary>
public sealed partial class ToolchainFeedbackRow(FeedbackItem item, string about, string state) : ObservableObject
{
    [ObservableProperty]
    private string _note = item.Note;

    public FeedbackItem Item { get; } = item;

    public string About { get; } = about;

    public string State { get; } = state;

    public string Text => Item.Text.Length > 0 ? Item.Text : About;

    public bool IsPending => Item.State == FeedbackState.Pending;

    public bool CanContinue => IsPending && Item.ContinuedUtc == null;

    public override string ToString() => $"{Text}. {About}. {State}";
}

/// <summary>One asset, with what the user can record about it.</summary>
public sealed partial class ToolchainAssetRow(AssetRecord asset, string detail) : ObservableObject
{
    [ObservableProperty]
    private string _source = asset.Source ?? string.Empty;

    [ObservableProperty]
    private string _licence = asset.Licence ?? string.Empty;

    [ObservableProperty]
    private string _changes = asset.Changes ?? string.Empty;

    public AssetRecord Asset { get; } = asset;

    public string File => Asset.File;

    public string Detail { get; } = detail;

    public override string ToString() => $"{File}. {Detail}";
}

/// <summary>
/// The Tools and builds page. "Check" reads the chosen project; nothing of it is run and nothing in it is changed. What
/// the user chooses, records and decides here is saved on this PC, and only the user can decide.
/// </summary>
public sealed partial class ToolchainPageModel : ObservableObject
{
    private const int MostAssets = 200;

    private readonly IVolumeIdentityService _volumes;
    private readonly IProjectChecks _checks;
    private readonly IFeedbackInbox _feedback;
    private readonly IProjectSetups _setups;
    private GateSummary? _summary;
    private Task _showing = Task.CompletedTask;
    private bool _isFilling;
    private int _fills;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProject))]
    private ToolchainProject? _project;

    [ObservableProperty]
    private string _status = T("FM_Toolchain_Intro", "Choose a project and press Check. Winhance reads its files and the results your tools wrote; it runs nothing and changes nothing in the project.");

    [ObservableProperty]
    private string _decision = T("FM_Toolchain_NotChecked", "Not checked yet.");

    [ObservableProperty]
    private string _app = string.Empty;

    [ObservableProperty]
    private string _comparison = string.Empty;

    [ObservableProperty]
    private string _assetsText = string.Empty;

    [ObservableProperty]
    private string _editors = string.Empty;

    [ObservableProperty]
    private string _exportFolder = string.Empty;

    [ObservableProperty]
    private string? _exportTarget;

    [ObservableProperty]
    private string _newFeedback = string.Empty;

    [ObservableProperty]
    private ToolchainRun? _before;

    [ObservableProperty]
    private ToolchainRun? _after;

    public ToolchainPageModel(IVolumeIdentityService volumes, IProjectChecks checks, IFeedbackInbox feedback, IProjectSetups setups)
    {
        _volumes = volumes;
        _checks = checks;
        _feedback = feedback;
        _setups = setups;
        Parts = GateChecks.Ids.Append(GateChecks.Polish).Select(id => new ToolchainPart(id, PartName(id))).ToList();
    }

    public ObservableCollection<ToolchainProject> Projects { get; } = new();

    public ObservableCollection<ToolchainRow> Gates { get; } = new();

    public ShortList<ToolchainFeedbackRow> Feedback { get; } = new(10);

    public ObservableCollection<string> NewLinks { get; } = new();

    public ObservableCollection<ToolchainRow> Tools { get; } = new();

    public ShortList<ToolchainRow> Exports { get; } = new(40);

    public ShortList<ToolchainRow> Replays { get; } = new(40);

    public ObservableCollection<ToolchainRun> Runs { get; } = new();

    public ObservableCollection<ToolchainRow> Metrics { get; } = new();

    public ObservableCollection<ToolchainAssetRow> Assets { get; } = new();

    public IReadOnlyList<ToolchainPart> Parts { get; }

    public IReadOnlyList<string> ExportTargets => ProjectSetup.ExportTargets;

    public bool HasProject => Project != null;

    /// <summary>Shows a file in the File Explorer (set by the page).</summary>
    public Action<string>? ShowFile { get; set; }

    /// <summary>Asks for a file or, with an empty filter, a folder (replaced in tests); null when none was chosen.</summary>
    internal Func<string, string, string?> Pick { get; set; } = (title, filter) =>
    {
        if (filter.Length == 0)
        {
            var folder = new Microsoft.Win32.OpenFolderDialog { Title = title };
            return folder.ShowDialog() == true ? folder.FolderName : null;
        }

        var file = new Microsoft.Win32.OpenFileDialog { Title = title, Filter = filter };
        return file.ShowDialog() == true ? file.FileName : null;
    };

    private static string T(string key, string english) => DriveAtlasViewModel.T(key, english);

    private static string T(string key, string english, params object?[] values) => string.Format(CultureInfo.CurrentCulture, T(key, english), values);

    /// <summary>Lists the pinned projects. None is read before the user asks.</summary>
    [RelayCommand]
    private Task LoadAsync() => PageWork.TryAsync(async () =>
    {
        var projects = await Task.Run(() => _volumes.Current().Projects.Select(p => new ToolchainProject(p.Id, p.Name)).ToList());
        if (!projects.SequenceEqual(Projects))
        {
            var chosen = Project?.Id;
            Projects.Clear();
            projects.ForEach(Projects.Add);
            Project = projects.FirstOrDefault(p => p.Id == chosen) ?? projects.FirstOrDefault();
        }

        if (projects.Count == 0)
        {
            Status = T("FM_Toolchain_NoProjects", "No project is pinned yet. Pin one on the Drive library page.");
        }

        await _showing;
    }, text => Status = text);

    partial void OnProjectChanged(ToolchainProject? value)
    {
        _summary = null;
        foreach (var rows in new[] { Gates, Tools, Exports, Replays, Metrics })
        {
            rows.Clear();
        }

        Runs.Clear();
        Assets.Clear();
        NewLinks.Clear();
        Before = After = null;
        Decision = T("FM_Toolchain_NotChecked", "Not checked yet.");
        App = Comparison = AssetsText = Editors = string.Empty;
        CheckCancelCommand.Execute(null);
        ShowTarget(null); // until the saved one is read
        ExportFolder = string.Empty;
        Feedback.Clear();
        _showing = ShowSavedAsync(value);
    }

    /// <summary>What was saved about a project: a file for each feedback, and a drive that may have to wake up.</summary>
    private async Task ShowSavedAsync(ToolchainProject? project)
    {
        var fills = _fills;
        var (setup, drives, items) = await Task.Run(() =>
        {
            var saved = project == null ? null : _setups.Of(project.Id);
            return (saved, DrivesFor(saved), project == null ? Array.Empty<FeedbackItem>() : _feedback.Of(project.Id));
        });
        if (project == Project && fills == _fills) // nothing newer is shown already
        {
            FillChoices(setup, drives);
            FillFeedback(items);
        }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (Project is not { } project)
        {
            return;
        }

        Status = T("FM_Toolchain_Checking", "Reading {0}...", project.Name);
        try
        {
            var (tools, summary) = await Task.Run(() => (_checks.Tools(project.Id, cancellationToken), _checks.Gates(project.Id, cancellationToken)), cancellationToken);
            if (project != Project)
            {
                return;
            }

            Fill(tools);
            Fill(summary);
            Status = T("FM_Toolchain_Checked", "{0} was checked at {1}. {2}", project.Name, DateTime.Now.ToString("t", CultureInfo.CurrentCulture), string.Join(" ", summary.Notes.Concat(tools.Notes).Take(3))).TrimEnd();
        }
        catch (OperationCanceledException)
        {
            Status = T("FM_Toolchain_Stopped", "Stopped. Nothing was concluded.");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    private void Fill(ToolchainReport report)
    {
        Replace(Tools, report.Tools.Select(t => new ToolchainRow(
            t.Name,
            t.State switch
            {
                ToolState.Ok => T("FM_Toolchain_ToolOk", "Right"),
                ToolState.Conflict => T("FM_Toolchain_ToolConflict", "Another version"),
                ToolState.Missing => T("FM_Toolchain_ToolMissing", "Missing"),
                _ => T("FM_Toolchain_Unknown", "Not certain"),
            },
            string.Join(" · ", new[] { string.Join(" · ", new[] { t.Version, t.Path, t.Pin == null ? null : T("FM_Toolchain_Pin", "{0} asks for {1}", t.Pin.File, t.Pin.Wants) }.Where(p => !string.IsNullOrEmpty(p))), t.State == ToolState.Conflict ? string.Empty : t.Reason }.Where(p => !string.IsNullOrEmpty(p))),
            t.Suggestion ?? string.Empty)
        {
            Tone = t.State switch { ToolState.Ok => StateTone.Good, ToolState.Conflict => StateTone.Watch, ToolState.Missing => StateTone.Bad, _ => StateTone.Plain },
        })
            .Concat(report.Drift.Select(d => new ToolchainRow(d.Tool, T("FM_Toolchain_Drift", "Changed"), T("FM_Toolchain_DriftDetail", "It was {0} at the last check and is {1} now.", d.Was, d.Now)) { Tone = StateTone.Watch })));
        Editors = report.Editors.Count == 0
            ? T("FM_Toolchain_NoEditors", "No Unity, Godot or Unreal editor was found.")
            : T("FM_Toolchain_Editors", "Editors on this PC: {0}", string.Join(", ", report.Editors.Select(e => $"{e.Engine} {e.Version}")));
        Replace(Exports, report.Exports.SelectMany(e => e.Checks
            .Select(c => new ToolchainRow(CheckName(c.Id), Word(c.State), c.Detail, c.Next ?? string.Empty) { Tone = ToneOf(c.State) })
            .Prepend(new ToolchainRow(
                e.Target.Length > 0 ? $"{e.Engine}: {e.Target}" : e.Engine,
                Word(e.State),
                e.State switch
                {
                    PreflightState.Ok => T("FM_Toolchain_ExportReady", "The export can start."),
                    PreflightState.Stop => T("FM_Toolchain_ExportStop", "Do not start it yet: it would fail or go to the wrong place."),
                    _ => T("FM_Toolchain_ExportUnknown", "Something could not be told, so it does not count as ready."),
                })
            {
                Tone = ToneOf(e.State),
            })));
    }

    private void Fill(GateSummary summary)
    {
        _summary = summary;
        Replace(Gates, summary.Gates.Select(g => new ToolchainRow(
            PartName(g.Id),
            g.State switch
            {
                GateState.Passed => T("FM_Toolchain_GatePassed", "Passed"),
                GateState.Failed => T("FM_Toolchain_GateFailed", "Failed"),
                GateState.Stale => T("FM_Toolchain_GateStale", "Out of date"),
                _ => T("FM_Toolchain_GateMissing", "Not tested"),
            },
            g.Reason,
            g.Changed.Count == 0 ? string.Empty : T("FM_Toolchain_Changed", "Changed: {0}", string.Join(", ", g.Changed.Take(4)) + (g.Changed.Count > 4 ? ", ..." : string.Empty)))
        {
            Tone = g.State switch { GateState.Passed => StateTone.Good, GateState.Failed => StateTone.Bad, GateState.Stale => StateTone.Watch, _ => StateTone.Plain },
        }));
        Decide();
        Replace(Replays, summary.Replays.Select(r => new ToolchainRow(
            r.Name,
            r.State switch
            {
                ReplayState.Valid => T("FM_Toolchain_ReplayValid", "Holds"),
                ReplayState.Failed => T("FM_Toolchain_GateFailed", "Failed"),
                ReplayState.Stale => T("FM_Toolchain_GateStale", "Out of date"),
                ReplayState.Unplayed => T("FM_Toolchain_ReplayUnplayed", "Not played again"),
                _ => T("FM_Toolchain_ReplayUnusable", "Not repeatable"),
            },
            r.Reason,
            r.Changed.Count == 0 ? string.Empty : T("FM_Toolchain_Changed", "Changed: {0}", string.Join(", ", r.Changed.Take(4))))
        {
            Tone = r.State switch { ReplayState.Valid => StateTone.Good, ReplayState.Failed => StateTone.Bad, ReplayState.Stale or ReplayState.Unplayed => StateTone.Watch, _ => StateTone.Plain },
        }));
        App = $"{(summary.App.State switch { "passed" => T("FM_Toolchain_GatePassed", "Passed"), "failed" => T("FM_Toolchain_GateFailed", "Failed"), "not_set_up" => T("FM_Toolchain_NotSetUp", "Not set up"), _ => T("FM_Toolchain_Unknown", "Not certain") })}. {summary.App.Reason}";
        Replace(Runs, summary.Captures.Select(c => new ToolchainRun(c)));
        Before = Runs.FirstOrDefault(r => r.Capture.File == summary.Performance.Before?.File);
        After = Runs.FirstOrDefault(r => r.Capture.File == summary.Performance.After?.File);
        Fill(summary.Performance);
        FillAssets(summary.Assets);
        FillFeedback();
    }

    private void Decide()
    {
        if (_summary is not { } summary)
        {
            return;
        }

        var open = string.Join(", ", summary.Gates.Where(g => g.State != GateState.Passed).Select(g => PartName(g.Id)));
        Decision = summary.Decision.Decision switch
        {
            "hold_art" => T("FM_Toolchain_Hold", "Wait with how it looks. Not passed: {0}. Work that does not depend on these may go on.", open),
            "provisional_continue" => T("FM_Toolchain_Provisional", "All gates pass. Work may go on, but you have not decided yet, and this is not an approval."),
            "continue" => T("FM_Toolchain_Continue", "All gates pass, and you accepted them."),
            "reopen_affected" => T("FM_Toolchain_Reopen", "You asked for changes to: {0}. Only these are open again.", string.Join(", ", summary.Decision.Reopened.Select(PartName))) + (open.Length > 0 ? " " + T("FM_Toolchain_Hold", "Wait with how it looks. Not passed: {0}. Work that does not depend on these may go on.", open) : string.Empty),
            _ => T("FM_Toolchain_NotAGame", "This is not a Unity, Godot or Unreal project, so it has no gates."),
        };
    }

    // ------------------------------------------------------------ Feedback

    [RelayCommand]
    private void AddLink()
    {
        if (Pick(T("FM_Toolchain_PickPicture", "Choose a screenshot or clip"), T("FM_Toolchain_Pictures", "Pictures and clips") + "|*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.gif;*.mp4;*.webm;*.mov") is { } file && !NewLinks.Contains(file))
        {
            NewLinks.Add(file);
        }
    }

    [RelayCommand]
    private void AddFeedback()
    {
        var about = Parts.Where(p => p.IsChosen).Select(p => p.Id).ToList();
        if (Project is not { } project || about.Count == 0 || (NewFeedback.Trim().Length == 0 && NewLinks.Count == 0))
        {
            Status = T("FM_Toolchain_FeedbackNeeds", "Say what it is about: tick at least one part, and write a line or add a picture.");
            return;
        }

        if (Try(() => _feedback.Add(project.Id, NewFeedback, about, NewLinks.ToList())))
        {
            NewFeedback = string.Empty;
            NewLinks.Clear();
            foreach (var part in Parts)
            {
                part.IsChosen = false;
            }
        }
    }

    [RelayCommand]
    private void Accept(ToolchainFeedbackRow? row) => Decide(row, FeedbackState.Accepted);

    [RelayCommand]
    private void AskForChanges(ToolchainFeedbackRow? row) => Decide(row, FeedbackState.Changes);

    private void Decide(ToolchainFeedbackRow? row, FeedbackState decision)
    {
        if (row == null)
        {
            return;
        }

        if (_summary == null)
        {
            Status = T("FM_Toolchain_CheckFirst", "Press Check first, so that your decision is about what is there now.");
            return;
        }

        var evidence = _summary.Gates.ToDictionary(g => g.Id, g => g.Evidence);
        Try(() => _feedback.Decide(row.Item.ProjectId, row.Item.Id, decision, row.Note, evidence));
    }

    [RelayCommand]
    private void ContinueMeanwhile(ToolchainFeedbackRow? row) => Try(() => row == null ? null : _feedback.ContinueMeanwhile(row.Item.ProjectId, row.Item.Id));

    [RelayCommand]
    private void RemoveFeedback(ToolchainFeedbackRow? row) => Try(() => row == null ? null : _feedback.Remove(row.Item.ProjectId, row.Item.Id));

    [RelayCommand]
    private void Show(string? file)
    {
        if (file != null)
        {
            ShowFile?.Invoke(file);
        }
    }

    /// <summary>Saves something about feedback and shows what it means for the gates.</summary>
    private bool Try(Func<object?> change)
    {
        try
        {
            change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status = ex.Message;
            return false;
        }

        FillFeedback();
        return true;
    }

    private void FillFeedback() => FillFeedback(Project == null ? Array.Empty<FeedbackItem>() : _feedback.Of(Project.Id));

    private void FillFeedback(IReadOnlyList<FeedbackItem> items)
    {
        _fills++;
        Replace(Feedback, items.Select(i => new ToolchainFeedbackRow(i, string.Join(", ", i.Affects.Select(PartName)), i.State switch
        {
            FeedbackState.Accepted => T("FM_Toolchain_Accepted", "Accepted"),
            FeedbackState.Changes => T("FM_Toolchain_ChangesAsked", "Changes asked"),
            _ => i.ContinuedUtc == null ? T("FM_Toolchain_Waiting", "Waits for you") : T("FM_Toolchain_WaitingContinued", "Waits for you. Harmless work goes on meanwhile; this is not an approval"),
        })));
        if (_summary is not { Gates.Count: > 0 } summary)
        {
            return;
        }

        var gates = summary.Gates.Select(g => g with { Review = GateChecks.Review(g.Id, g.Evidence, items) }).ToList();
        _summary = summary with { Gates = gates, Feedback = items, Decision = GateChecks.Decide(gates, items) };
        Decide();
    }

    // ------------------------------------------------------------ What the user chooses for the checks

    [RelayCommand]
    private void ChooseApp()
    {
        if (Pick(T("FM_Toolchain_PickApp", "Choose the app to look at after a try"), T("FM_Toolchain_Programs", "Programs") + "|*.exe") is { } exe)
        {
            if (Save(s => s with { AppExe = exe, AppVolumeId = _volumes.VolumeIdOf(exe), AppLog = null }))
            {
                Status = T("FM_Toolchain_AppChosen", "{0} is looked at from the next check on. Winhance does not start it: open it yourself, then press Check.", Path.GetFileName(exe));
            }
        }
    }

    [RelayCommand]
    private void ChooseLog()
    {
        if (Pick(T("FM_Toolchain_PickLog", "Choose the app's log file"), T("FM_Toolchain_Logs", "Log files") + "|*.log;*.txt") is { } log)
        {
            Save(s => s with { AppLog = log });
        }
    }

    [RelayCommand]
    private void ChooseSamples()
    {
        if (Pick(T("FM_Toolchain_PickSamples", "Choose the folder with the app's screenshots"), string.Empty) is { } folder)
        {
            Save(s => s with { AppSamples = folder });
        }
    }

    [RelayCommand]
    private void ChooseExportFolder() => PageWork.Try(() =>
    {
        if (Pick(T("FM_Toolchain_PickExport", "Choose the folder the export goes to"), string.Empty) is not { } folder)
        {
            return;
        }

        var volume = _volumes.VolumeIdOf(folder) is { } id ? _volumes.Current().Volumes.FirstOrDefault(v => v.Id == id) : null;
        if (volume is not { Match: VolumeMatch.Unique, Root: { } root })
        {
            Status = volume?.Problem ?? T("FM_Toolchain_NoSuchDrive", "The drive of that folder is not a drive of this PC that can be told apart.");
            return;
        }

        Save(s => s with { ExportVolumeId = volume.Id, ExportFolder = Path.GetRelativePath(root, folder) });
    }, text => Status = text);

    partial void OnExportTargetChanged(string? value)
    {
        if (!_isFilling && Project is { } project && _setups.Of(project.Id).ExportTarget != value)
        {
            Save(s => s with { ExportTarget = value });
        }
    }

    /// <summary>Shows what is saved, which is not a choice of the user's to save again.</summary>
    private void ShowTarget(string? target)
    {
        _isFilling = true;
        ExportTarget = target;
        _isFilling = false;
    }

    private bool Save(Func<ProjectSetup, ProjectSetup> change)
    {
        if (Project is not { } project)
        {
            return false;
        }

        var isSaved = false;
        try
        {
            _setups.Save(change(_setups.Of(project.Id)));
            Status = T("FM_Toolchain_Saved", "Saved. Press Check to use it.");
            isSaved = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }

        PageWork.Try(FillChoices, text => Status = text); // the page shows what is kept, also when saving failed
        return isSaved;
    }

    private void FillChoices()
    {
        var setup = Project == null ? null : _setups.Of(Project.Id);
        FillChoices(setup, DrivesFor(setup));
    }

    /// <summary>The drives, when the export folder needs one of them named.</summary>
    private VolumeSnapshot? DrivesFor(ProjectSetup? setup) => setup?.ExportVolumeId == null ? null : _volumes.Current();

    private void FillChoices(ProjectSetup? setup, VolumeSnapshot? drives)
    {
        _fills++;
        ShowTarget(setup?.ExportTarget);
        var drive = drives?.Volumes.FirstOrDefault(v => v.Id == setup!.ExportVolumeId);
        ExportFolder = setup?.ExportFolder == null ? T("FM_Toolchain_NoExportFolder", "No export folder is chosen.") : T("FM_Toolchain_ExportFolder", "Exports go to {0} on {1}.", setup.ExportFolder, drive?.DisplayName ?? "?");
    }

    // ------------------------------------------------------------ Performance

    [RelayCommand]
    private async Task CompareAsync()
    {
        if (Project is not { } project || Before is not { } before || After is not { } after)
        {
            Comparison = T("FM_Toolchain_TwoRuns", "Choose two runs to compare.");
            return;
        }

        try
        {
            Fill(await Task.Run(() => _checks.Compare(project.Id, before.Capture.File, after.Capture.File)));
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Comparison = ex.Message;
        }
    }

    [RelayCommand]
    private void UseAsBaseline()
    {
        if (Before is { } run)
        {
            Save(s => s with { PerformanceBaseline = run.Capture.File });
        }
    }

    private void Fill(PerformanceComparison comparison)
    {
        Comparison = string.Join(" ", comparison.Reasons.Prepend(comparison.Verdict switch
        {
            "pass" => T("FM_Toolchain_PerfPass", "Not slower."),
            "regression" => T("FM_Toolchain_PerfWorse", "Slower than before."),
            "partial" => T("FM_Toolchain_PerfPartial", "Not slower in what was measured, but not everything was."),
            "stale" => T("FM_Toolchain_PerfStale", "Out of date."),
            "incomparable" => T("FM_Toolchain_PerfIncomparable", "These runs cannot be compared, so this is neither better nor worse."),
            _ => T("FM_Toolchain_PerfNone", "No comparison yet."),
        }));
        Replace(Metrics, comparison.Metrics.Select(m => new ToolchainRow(
            MetricName(m.Name),
            m.Worse ? T("FM_Toolchain_Worse", "Worse") : T("FM_Toolchain_NotWorse", "Not worse"),
            T("FM_Toolchain_MetricDetail", "{0} {2} before, {1} {2} now", m.Before.ToString("0.##", CultureInfo.CurrentCulture), m.After.ToString("0.##", CultureInfo.CurrentCulture), m.Unit)) { Tone = m.Worse ? StateTone.Bad : StateTone.Good }));
    }

    // ------------------------------------------------------------ Assets

    [RelayCommand]
    private async Task SaveAssetAsync(ToolchainAssetRow? row)
    {
        if (row == null || Project is not { } project)
        {
            return;
        }

        try
        {
            if (await Task.Run(() => _volumes.Locate(project.Id)) is not { Path: { } root })
            {
                return;
            }

            await Task.Run(() => _setups.Record(project.Id, root, new AssetNote(row.File, row.Source.Trim(), row.Licence.Trim(), row.Changes.Trim(), null)));
            Status = T("FM_Toolchain_AssetSaved", "Recorded for {0}.", row.File);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    private void FillAssets(AssetReport report)
    {
        var assets = report.Assets;
        AssetsText = assets.Count == 0
            ? T("FM_Toolchain_NoAssets", "No models, textures, sounds or animations were found.")
            : T("FM_Toolchain_AssetsText", "Assets: {0}. Without a source: {1}. Without a licence: {2}. In cache folders and must be kept: {3}. {4}", assets.Count, assets.Count(a => a.Source == null), assets.Count(a => a.Licence == null), assets.Count(a => a.InCache && a.Protected), report.Problem).TrimEnd();
        Replace(Assets, assets.OrderByDescending(a => a.InCache && a.UsedBy.Count > 0).ThenBy(a => a.InCache).ThenByDescending(a => a.Source == null || a.Licence == null).ThenBy(a => a.File, StringComparer.OrdinalIgnoreCase).Take(MostAssets).Select(a => new ToolchainAssetRow(
            a,
            string.Join(" ", new[]
            {
                a.UsedBy.Count == 0 ? T("FM_Toolchain_NotUsed", "No file that could be read uses it.") : T("FM_Toolchain_UsedBy", "Used by {0}.", string.Join(", ", a.UsedBy.Take(3)) + (a.UsedBy.Count > 3 ? ", ..." : string.Empty)),
                a.InCache ? a.ProtectedBecause : string.Empty,
            }.Where(t => t.Length > 0)))));
    }

    // ------------------------------------------------------------ Words

    private static void Replace<TRow>(ObservableCollection<TRow> to, IEnumerable<TRow> rows)
    {
        if (to is ShortList<TRow> list)
        {
            list.Fill(rows);
            return;
        }

        var all = rows.ToList();
        to.Clear();
        all.ForEach(to.Add);
    }

    private static StateTone ToneOf(PreflightState state) => state switch { PreflightState.Ok => StateTone.Good, PreflightState.Stop => StateTone.Bad, _ => StateTone.Plain };

    private static string Word(PreflightState state) => state switch
    {
        PreflightState.Ok => T("FM_Toolchain_Ready", "Ready"),
        PreflightState.Stop => T("FM_Toolchain_Stop", "Stop"),
        _ => T("FM_Toolchain_Unknown", "Not certain"),
    };

    internal static string PartName(string id) => id switch
    {
        "input" => T("FM_Toolchain_PartInput", "Input"),
        "controls" => T("FM_Toolchain_PartControls", "Controls"),
        "camera" => T("FM_Toolchain_PartCamera", "Camera"),
        "geometry" => T("FM_Toolchain_PartGeometry", "Geometry"),
        "collision" => T("FM_Toolchain_PartCollision", "Collision"),
        "physics" => T("FM_Toolchain_PartPhysics", "Physics"),
        "loop" => T("FM_Toolchain_PartLoop", "Core loop"),
        _ => T("FM_Toolchain_PartLooks", "How it looks"),
    };

    private static string CheckName(string id) => id switch
    {
        "editor" => T("FM_Toolchain_CheckEditor", "Editor"),
        "template" => T("FM_Toolchain_CheckTemplate", "Export template"),
        "packages" => T("FM_Toolchain_CheckPackages", "Packages"),
        "staging" => T("FM_Toolchain_CheckRoom", "Room"),
        _ => T("FM_Toolchain_CheckDestination", "Destination"),
    };

    private static string MetricName(string name) => name switch
    {
        "average_frame" => T("FM_Toolchain_MetricAverage", "Average frame"),
        "p95_frame" => T("FM_Toolchain_MetricP95", "Slow frames (95%)"),
        "p99_frame" => T("FM_Toolchain_MetricP99", "Slowest frames (99%)"),
        "peak_memory" => T("FM_Toolchain_MetricMemory", "Most memory"),
        _ => T("FM_Toolchain_MetricStalls", "Streaming stalls"),
    };
}
