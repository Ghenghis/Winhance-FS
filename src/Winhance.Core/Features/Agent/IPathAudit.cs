using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.Core.Features.Agent;

/// <summary>One place that still names a folder a pinned project used to be at.</summary>
/// <param name="Id">Stays the same from one audit to the next: made of the file and the field.</param>
/// <param name="Source">Whose place it is: <c>unity_hub</c>, <c>unity_history</c>, <c>godot</c>, <c>unreal</c>, <c>vscode</c>,
/// <c>rider</c>, <c>tool_settings</c>, <c>project_file</c>, <c>shortcut</c>, <c>link</c> or <c>scheduled_task</c>.</param>
/// <param name="Place">The file, registry value, link or task.</param>
/// <param name="Field">Where in it; empty when it is the whole item.</param>
/// <param name="State"><c>moved</c>, <c>held_by_other_drive</c> (its letter is another drive now), <c>offline</c> or
/// <c>uncertain</c> (it may be meant for something else).</param>
/// <param name="Before">The old folder as it is written there. Never the rest of the value, which may be private.</param>
/// <param name="After">What it would become; null when nothing is proposed.</param>
/// <param name="Problem">What is wrong, in a sentence.</param>
public sealed record BrokenPath(string Id, string Source, string Place, string Field, string State, string Before, string? After, string Problem)
{
    /// <summary>Gets the pinned project whose own file it is; null for an app's list or a Windows item.</summary>
    public string? InProjectId { get; init; }

    /// <summary>Gets why nothing is proposed; null when a fix is.</summary>
    public string? WhyNoFix { get; init; }
}

/// <summary>A pinned project with something to fix.</summary>
public sealed record AffectedProject(string ProjectId, string Name);

/// <summary>An asset a project uses and does not have at that place any more. Only told, never changed.</summary>
/// <param name="Id">The Unity GUID, the Godot UID or the path it is used by.</param>
/// <param name="Kind"><c>unity_guid</c>, <c>godot_uid</c> or <c>file_alias</c> (a path, a local package or a link).</param>
/// <param name="State"><c>moved_inside</c>, <c>in_other_project</c> or <c>unknown</c>.</param>
/// <param name="UsedBy">Some of the files that use it, relative to the project.</param>
/// <param name="Uses">How many files use it.</param>
public sealed record MissingAsset(string Id, string Kind, string State, IReadOnlyList<string> UsedBy, int Uses)
{
    /// <summary>Gets where it is now: relative to the project, or a full path when it is in another one.</summary>
    public string? FoundAt { get; init; }

    public string? FoundInProjectId { get; init; }

    public string? Suggestion { get; init; }
}

/// <summary>What is left of a Unity project, from its own files.</summary>
/// <param name="Kind"><c>authoring</c> (it has scenes to work on), <c>scripts_only</c> or <c>no_content</c>.</param>
/// <param name="Scenes">Scenes with content under Assets.</param>
/// <param name="SceneStubs">Scenes that are only Git LFS pointers: their content was never downloaded.</param>
public sealed record UnityFacts(string Kind, string? EditorVersion, int Scenes, int SceneStubs, int Scripts)
{
    /// <summary>Gets the scenes of the build settings, in build order.</summary>
    public IReadOnlyList<string> BuildScenes { get; init; } = Array.Empty<string>();

    /// <summary>Gets the scenes of the build settings that are not there under that path or GUID.</summary>
    public IReadOnlyList<string> MissingBuildScenes { get; init; } = Array.Empty<string>();

    /// <summary>Gets the editor version Unity Hub remembers for this project, when it is another one.</summary>
    public string? HubVersion { get; init; }
}

/// <summary>Everything one audit found.</summary>
public sealed record PathAuditReport(
    KnownProject Project,
    ProjectState State,
    string? Problem,
    IReadOnlyList<BrokenPath> Broken,
    IReadOnlyList<AffectedProject> Affected,
    IReadOnlyList<MissingAsset> Assets,
    UnityFacts? Unity)
{
    /// <summary>Gets the typed edits, one step for each file or row that is written whole; empty when nothing can be fixed.</summary>
    public IReadOnlyList<RepairStep> Steps { get; init; } = Array.Empty<RepairStep>();

    /// <summary>Gets the drives the audit was made on and their attachment numbers.</summary>
    public IReadOnlyDictionary<string, int> Volumes { get; init; } = new Dictionary<string, int>();

    /// <summary>Gets what could not be looked at, so that an empty list is not taken for "all is well".</summary>
    public IReadOnlyList<string> NotChecked { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether everything was looked at and nothing names an old folder.</summary>
    public bool IsAllClear => Broken.Count == 0 && NotChecked.Count == 0;
}

/// <summary>
/// Finds what a pinned project left behind when its drive changed letter or its folder moved (agent contract WF-16,
/// WF-18, WF-46). Looks only at a fixed list of places; changes nothing.
/// </summary>
public interface IPathAudit
{
    /// <summary>Looks at every place; null when no project has that id. Throws <see cref="System.IO.DriveNotFoundException"/>
    /// when a drive came or went meanwhile.</summary>
    Task<PathAuditReport?> AuditAsync(string projectId, IAgentJobProgress? progress = null, CancellationToken cancellationToken = default);

    /// <summary>Saves the audit's edits as a <c>patch_refs</c> plan for the user's review; null when there are none.</summary>
    RepairPlan? Propose(PathAuditReport report, string? principal = null);
}

/// <summary>A task of the Windows Task Scheduler, as its XML describes it.</summary>
public sealed record ScheduledTaskText(string Name, string Xml, DateTime? NextRun);

/// <summary>A value of Unity's own list of recent projects in the registry, exactly as stored.</summary>
/// <param name="Type">E.g. <c>REG_BINARY</c>.</param>
public sealed record UnityHistoryValue(string Name, string Type, byte[] Data);

/// <summary>What the path audit reads outside project folders (this PC, or a made-up home in tests).</summary>
public interface IPathSources
{
    string AppData { get; }

    string LocalAppData { get; }

    string UserProfile { get; }

    /// <summary>Gets the folders shortcuts are looked for in: desktop, Start menu and taskbar.</summary>
    IReadOnlyList<string> ShortcutFolders { get; }

    /// <summary>Gets a value indicating whether Windows lists every scheduled task. Without administrator rights it leaves
    /// out the ones this user may not read (a backup that runs as SYSTEM, for example) and does not say so.</summary>
    bool SeesAllTasks { get; }

    /// <summary>The scheduled tasks Windows lists. Throws <see cref="InvalidOperationException"/> when it does not list any.</summary>
    IReadOnlyList<ScheduledTaskText> Tasks();

    IReadOnlyList<UnityHistoryValue> UnityHistory();

    /// <summary>Whether a program is running. A name ending in <c>*</c> stands for every name that starts so.</summary>
    bool IsRunning(string program);

    /// <summary>An environment variable that moves an app's settings; null when it is not set (or not known here).</summary>
    string? Variable(string name) => null;
}
