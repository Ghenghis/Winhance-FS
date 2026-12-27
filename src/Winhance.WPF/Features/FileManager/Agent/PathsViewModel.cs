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
using Winhance.WPF.Features.FileManager.ViewModels;

namespace Winhance.WPF.Features.FileManager.Agent;

/// <summary>One finding: what it is, what is wrong, and what becomes of it.</summary>
/// <param name="File">A file that can be shown in its folder; empty for a task or a registry value.</param>
public sealed record PathRow(string Title, string State, string Where, string Before, string After, string Detail, string File)
{
    public bool HasWhere => Where.Length > 0;

    public bool HasBefore => Before.Length > 0;

    public bool HasAfter => After.Length > 0;

    public bool HasDetail => Detail.Length > 0;

    public bool HasFile => File.Length > 0;

    public override string ToString() => string.Join(". ", new[] { Title, State, Where, Before, After, Detail }.Where(t => t.Length > 0));
}

/// <summary>Findings that call for the same thing.</summary>
public sealed record PathGroup(string Title, ShortList<PathRow> Rows)
{
    public override string ToString() => Title;
}

/// <summary>The Path fixes page: what still names a project's old folder, and the edits to send to Repairs.</summary>
public sealed partial class PathsViewModel(IVolumeIdentityService volumes, IPathAudit audit, IRepairQueue repairs) : ObservableObject
{
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CheckCommand))]
    private KnownProject? _project;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private PathAuditReport? _report;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanSend))]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool _isSent;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = T("FM_Paths_Intro", "When a project's drive gets another letter, apps and backups still use the old one. Choose a project and check what names its old folder. Nothing is changed here.");

    public ObservableCollection<KnownProject> Projects { get; } = new();

    public ObservableCollection<PathGroup> Groups { get; } = new();

    public bool CanSend => !IsSent && Report?.Steps.Count > 0;

    /// <summary>Shows a file in its folder (set by the page).</summary>
    public Action<string>? ShowFile { get; set; }

    [RelayCommand]
    private Task LoadAsync() => PageWork.TryAsync(async () =>
    {
        var projects = (await Task.Run(volumes.Current)).Projects;
        if (!projects.SequenceEqual(Projects))
        {
            var chosen = Project?.Id;
            Projects.Clear();
            foreach (var project in projects)
            {
                Projects.Add(project);
            }

            Project = Projects.FirstOrDefault(p => p.Id == chosen) ?? Projects.FirstOrDefault();
        }

        if (Projects.Count == 0)
        {
            Status = T("FM_Paths_NoProjects", "No project is pinned yet. Pin one on the Drive library page; then its old folders are known.");
        }
    }, text => Status = text);

    partial void OnProjectChanged(KnownProject? value)
    {
        Report = null;
        Groups.Clear();
    }

    private bool CanCheck() => Project != null;

    [RelayCommand(CanExecute = nameof(CanCheck), IncludeCancelCommand = true)]
    private async Task CheckAsync(CancellationToken cancellationToken)
    {
        if (Project is not { } project)
        {
            return;
        }

        IsBusy = true;
        Report = null;
        Groups.Clear();
        Status = Format("FM_Paths_Checking", "Checking {0}…", project.Name);
        try
        {
            var progress = new Counted(new Progress<long>(n =>
            {
                if (IsBusy)
                {
                    Status = Format("FM_Paths_Counted", "Checking {0}… {1:N0} files", project.Name, n);
                }
            }));
            var report = await audit.AuditAsync(project.Id, progress, cancellationToken);
            if (report == null)
            {
                Status = T("FM_Paths_Gone", "This project is not pinned any more.");
            }
            else if (project.Id == Project?.Id)
            {
                Show(report);
            }
        }
        catch (OperationCanceledException)
        {
            Status = T("FM_Paths_Stopped", "Stopped. Nothing was changed.");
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

    /// <summary>Hands the edits over for review. They run only when the user approves them on the Repairs page.</summary>
    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        if (Report is not { } report)
        {
            return;
        }

        try
        {
            var problem = await Task.Run(() => audit.Propose(report) is { } plan ? repairs.ProposeFromApp(plan.Id, plan.Operation) : null);
            IsSent = problem == null;
            Status = problem ?? T("FM_Paths_Sent", "Sent to Repairs. Open the Repairs page to review and approve it; until then nothing changes.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
        }
    }

    [RelayCommand]
    private void ShowPlace(PathRow? row)
    {
        if (row is { HasFile: true })
        {
            ShowFile?.Invoke(row.File);
        }
    }

    private void Show(PathAuditReport report)
    {
        var names = Projects.ToDictionary(p => p.Id, p => p.Name, StringComparer.Ordinal);
        void Add(string title, IEnumerable<PathRow> rows)
        {
            if (rows.ToList() is { Count: > 0 } list)
            {
                var shown = new ShortList<PathRow>(30);
                shown.Fill(list);
                Groups.Add(new PathGroup($"{title} ({list.Count.ToString(CultureInfo.CurrentCulture)})", shown));
            }
        }

        PathRow Broken(BrokenPath b) => new(
            SourceName(b.Source) + (b.InProjectId != null && b.InProjectId != report.Project.Id && names.TryGetValue(b.InProjectId, out var name) ? " · " + name : string.Empty),
            StateName(b.State),
            b.Field.Length > 0 ? $"{b.Place} · {b.Field}" : b.Place,
            Format("FM_Paths_Before", "Now: {0}", b.Before),
            b.After == null ? string.Empty : Format("FM_Paths_After", "After: {0}", b.After),
            b.WhyNoFix == null ? b.Problem : b.Problem + " " + b.WhyNoFix,
            Path.IsPathFullyQualified(b.Place) ? b.Place : string.Empty);

        Add(T("FM_Paths_GroupFix", "Can be fixed"), report.Broken.Where(b => b.After != null).Select(Broken));
        Add(T("FM_Paths_GroupSelf", "Change these yourself"), report.Broken.Where(b => b.After == null).Select(Broken));
        Add(T("FM_Paths_GroupAssets", "Missing assets"), report.Assets.Select(a => new PathRow(
            a.Id,
            a.State == "unknown" ? T("FM_Paths_AssetUnknown", "Not found in a pinned project") : T("FM_Paths_AssetFound", "Found"),
            Format("FM_Paths_UsedBy", "Files that use it: {0} ({1})", a.Uses, string.Join(", ", a.UsedBy)),
            string.Empty,
            a.FoundAt == null ? string.Empty : Format("FM_Paths_FoundAt", "It is at {0}", a.FoundAt),
            a.Suggestion ?? string.Empty,
            a.FoundAt != null && Path.IsPathFullyQualified(a.FoundAt) ? a.FoundAt : string.Empty)));
        if (report.Unity is { } unity)
        {
            Add("Unity", new[] { UnityRow(unity) });
        }

        Add(T("FM_Paths_GroupSkipped", "Not checked"), report.NotChecked.Select(n => new PathRow(n, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty)));

        IsSent = false;
        Report = report;
        var fixes = report.Broken.Count(b => b.After != null);
        Status = (report.Problem == null ? string.Empty : report.Problem + " ")
            + (report.IsAllClear ? Format("FM_Paths_Clean", "Nothing names an old folder of {0}.", report.Project.Name)
                : report.Broken.Count == 0 ? Format("FM_Paths_CleanPartly", "What was looked at does not name an old folder of {0}, but not everything could be: see Not checked.", report.Project.Name)
                : Format("FM_Paths_Found", "Places that name an old folder of {1}: {0}. Can be fixed: {2}.", report.Broken.Count, report.Project.Name, fixes));
    }

    private static PathRow UnityRow(UnityFacts unity)
    {
        var kind = unity.Kind switch
        {
            "authoring" => T("FM_Paths_UnityAuthoring", "A project with scenes to work on"),
            "scripts_only" => T("FM_Paths_UnityScripts", "Only scripts: it has no scene with content"),
            _ => T("FM_Paths_UnityEmpty", "Neither scenes nor scripts"),
        };
        var detail = new List<string> { Format("FM_Paths_UnityCounts", "Scenes: {0}. Scripts: {1}. Scenes in the build settings: {2}.", unity.Scenes, unity.Scripts, unity.BuildScenes.Count) };
        if (unity.SceneStubs > 0)
        {
            detail.Add(Format("FM_Paths_UnityStubs", "Scenes that are only Git LFS pointers, without their content: {0}.", unity.SceneStubs));
        }

        if (unity.MissingBuildScenes.Count > 0)
        {
            detail.Add(Format("FM_Paths_UnityMissing", "Missing from the build: {0}.", string.Join(", ", unity.MissingBuildScenes)));
        }

        if (unity.HubVersion != null)
        {
            detail.Add(Format("FM_Paths_UnityHub", "Unity Hub has it with editor {0}.", unity.HubVersion));
        }

        return new PathRow(kind, unity.EditorVersion == null ? T("FM_Paths_UnityNoVersion", "Editor version unknown") : Format("FM_Paths_UnityVersion", "Editor {0}", unity.EditorVersion), string.Empty, string.Empty, string.Empty, string.Join(" ", detail), string.Empty);
    }

    private static string SourceName(string source) => source switch
    {
        "unity_hub" => "Unity Hub",
        "unity_history" => T("FM_Paths_UnityHistory", "Unity's recent projects"),
        "godot" => "Godot",
        "unreal" => "Unreal Engine",
        "vscode" => T("FM_Paths_Code", "VS Code and similar editors"),
        "rider" => "Rider",
        "tool_settings" => T("FM_Paths_Tools", "Assistant and tool settings"),
        "project_file" => T("FM_Paths_ProjectFile", "Project settings"),
        "shortcut" => T("FM_Paths_Shortcut", "Shortcut"),
        "link" => T("FM_Paths_Link", "Folder link"),
        "scheduled_task" => T("FM_Paths_Task", "Scheduled task"),
        _ => source,
    };

    private static string StateName(string state) => state switch
    {
        "held_by_other_drive" => T("FM_Paths_StateHeld", "Leads to another drive"),
        "moved" => T("FM_Paths_StateMoved", "Moved"),
        "offline" => T("FM_Paths_StateOffline", "Drive not connected"),
        _ => T("FM_Paths_StateUncertain", "Not certain"),
    };

    private static string T(string key, string fallback) => DriveAtlasViewModel.T(key, fallback);

    private static string Format(string key, string fallback, params object[] values) => string.Format(CultureInfo.CurrentCulture, T(key, fallback), values);

    /// <summary>Passes the audit's count on without flooding the screen.</summary>
    private sealed class Counted(IProgress<long> to) : IAgentJobProgress
    {
        private long _next;

        public void Report(long completed, long total, string unit)
        {
            // The audit counts places first, which are few and quick; only the files of a large project are worth telling.
            if (total == 0 && completed >= _next)
            {
                _next = completed + 1000;
                to.Report(completed);
            }
        }
    }
}
