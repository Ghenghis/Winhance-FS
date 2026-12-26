using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Winhance.Core.Features.Agent;

// ---------------------------------------------------------------- Tools (WF-39)

public enum ToolState
{
    /// <summary>It is there, and it is the version the project asks for (or the project asks for none).</summary>
    Ok,

    /// <summary>Another version than the project asks for would run.</summary>
    Conflict,

    /// <summary>The project needs it and it is not there.</summary>
    Missing,

    /// <summary>It is there, but what it is cannot be told without running it, which is never done.</summary>
    Unknown,
}

/// <summary>A version a project asks for, and the file that asks.</summary>
public sealed record ToolPin(string File, string Wants);

/// <summary>One copy of a tool on this PC.</summary>
/// <param name="Version">Null when it cannot be told without running it.</param>
public sealed record ToolCopy(string Path, string? Version);

/// <summary>One tool: the copy PATH finds first, and whether it is the right one.</summary>
/// <param name="Tool">"node", "python", "dotnet", "rust", "java", "git" or "git-lfs".</param>
public sealed record ToolFinding(string Tool, string Name, ToolState State)
{
    /// <summary>Gets the file that runs when the name is typed; null when none is found.</summary>
    public string? Path { get; init; }

    public string? Version { get; init; }

    /// <summary>Gets the copies further down PATH, which this one hides.</summary>
    public IReadOnlyList<ToolCopy> Hidden { get; init; } = Array.Empty<ToolCopy>();

    public ToolPin? Pin { get; init; }

    /// <summary>Gets what is wrong or not known, in a sentence.</summary>
    public string? Reason { get; init; }

    /// <summary>Gets one thing to try that can be undone. Winhance never does it by itself.</summary>
    public string? Suggestion { get; init; }
}

/// <summary>A tool that is not what it was at the last check.</summary>
public sealed record ToolDrift(string Tool, string Was, string Now);

/// <summary>An installed game editor.</summary>
/// <param name="Engine">"Unity", "Godot" or "Unreal".</param>
/// <param name="Path">Its program file, or its folder for Unreal.</param>
public sealed record EngineEditor(string Engine, string Version, string Path);

// ---------------------------------------------------------------- Export (WF-47)

public enum PreflightState
{
    Ok,

    /// <summary>The export would fail or go to the wrong place: do not start it.</summary>
    Stop,

    /// <summary>It could not be told. Never the same as ready.</summary>
    Unknown,
}

/// <param name="Id">"editor", "template", "packages", "staging" or "destination".</param>
/// <param name="Next">What to do about it; null when it is fine.</param>
public sealed record PreflightCheck(string Id, PreflightState State, string Detail, string? Next = null);

/// <summary>Whether one export can start, found out before anything long runs.</summary>
/// <param name="Target">The platform or preset, e.g. "Web".</param>
public sealed record ExportPreflight(string Engine, string Target, IReadOnlyList<PreflightCheck> Checks)
{
    /// <summary>Gets the drive the export is meant for, whichever drive has its letter now; null until that is certain.</summary>
    public string? VolumeId { get; init; }

    public PreflightState State =>
        Checks.Any(c => c.State == PreflightState.Stop) ? PreflightState.Stop
        : Checks.Count == 0 || Checks.Any(c => c.State == PreflightState.Unknown) ? PreflightState.Unknown
        : PreflightState.Ok;
}

/// <summary>The tools, editors and exports of one project.</summary>
public sealed record ToolchainReport(IReadOnlyList<ToolFinding> Tools, IReadOnlyList<EngineEditor> Editors, IReadOnlyList<ExportPreflight> Exports, IReadOnlyList<ToolDrift> Drift)
{
    /// <summary>Gets what could not be looked at.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

// ---------------------------------------------------------------- Gates (WF-43, WF-49)

public enum GateState
{
    Passed,
    Failed,

    /// <summary>No test proves it. It counts as not passed.</summary>
    Missing,

    /// <summary>It passed, but something it depends on changed since.</summary>
    Stale,
}

/// <summary>One gate of a game: what must work in plain boxes before anyone works on how it looks.</summary>
/// <param name="Id">"input", "controls", "camera", "geometry", "collision", "physics" or "loop".</param>
public sealed record GateResult(string Id, GateState State, int Tests, int Failures, string Reason)
{
    /// <summary>Gets the files or tools that changed since it passed.</summary>
    public IReadOnlyList<string> Changed { get; init; } = Array.Empty<string>();

    public string? ReceiptId { get; init; }

    /// <summary>Gets a fingerprint of the result and of what it depended on. A review holds for this evidence only.</summary>
    public string Evidence { get; init; } = string.Empty;

    /// <summary>Gets what the user said about this evidence; <see cref="FeedbackState.Pending"/> until they say something.</summary>
    public FeedbackState Review { get; init; }
}

/// <summary>What the gates and the user's review allow (kit scenarios CASE-33 to CASE-36).</summary>
/// <param name="Decision">"hold_art", "provisional_continue", "continue", "reopen_affected" or "not_a_game".</param>
/// <param name="Blocked">The work that must wait ("visual_polish"). Anything else may go on.</param>
/// <param name="Reopened">The parts the user asked to change.</param>
public sealed record GateDecision(string Decision, IReadOnlyList<string> Blocked, IReadOnlyList<string> Reopened)
{
    public bool Allows(string work) => !Blocked.Contains(work, StringComparer.Ordinal);
}

// ---------------------------------------------------------------- Feedback (WF-49)

public enum FeedbackState
{
    /// <summary>The user has not decided. It stays so however long it takes.</summary>
    Pending,
    Accepted,

    /// <summary>The user asked for changes.</summary>
    Changes,
}

/// <summary>Something for the user to look at and decide.</summary>
/// <param name="Affects">The gates it is about, and "visual_polish" for how it looks.</param>
public sealed record FeedbackItem(string Id, string ProjectId, string Text, IReadOnlyList<string> Affects, DateTime CreatedUtc)
{
    /// <summary>Gets the screenshots and clips it is about (links; the files are not copied).</summary>
    public IReadOnlyList<string> Links { get; init; } = Array.Empty<string>();

    public FeedbackState State { get; init; }

    public DateTime? DecidedUtc { get; init; }

    public string Note { get; init; } = string.Empty;

    /// <summary>Gets when the user let harmless work go on without deciding. This is not an approval.</summary>
    public DateTime? ContinuedUtc { get; init; }

    /// <summary>Gets the evidence each gate had when the user decided.</summary>
    public IReadOnlyDictionary<string, string> Reviewed { get; init; } = new Dictionary<string, string>();
}

/// <summary>The feedback of each project, kept on this PC. Only the user decides, and only by saying so.</summary>
public interface IFeedbackInbox
{
    /// <summary>The project's items, newest first.</summary>
    IReadOnlyList<FeedbackItem> Of(string projectId);

    FeedbackItem Add(string projectId, string text, IReadOnlyList<string> affects, IReadOnlyList<string> links);

    /// <summary>Saves the user's decision for the evidence as it is now; null when the item is gone.</summary>
    FeedbackItem? Decide(string projectId, string id, FeedbackState decision, string note, IReadOnlyDictionary<string, string> evidence);

    /// <summary>Lets harmless work go on while the item waits. It stays pending.</summary>
    FeedbackItem? ContinueMeanwhile(string projectId, string id);

    bool Remove(string projectId, string id);
}

// ---------------------------------------------------------------- Replays (WF-44)

public enum ReplayState
{
    /// <summary>It was played again and ended the same, on what is there now.</summary>
    Valid,

    /// <summary>It was played again and ended differently.</summary>
    Failed,

    /// <summary>A controller or the engine changed since. Record or play it again.</summary>
    Stale,

    /// <summary>It was recorded but never played again, so it proves nothing yet.</summary>
    Unplayed,

    /// <summary>It lacks what makes a replay repeatable (seed, step, build or inputs in order).</summary>
    Unusable,
}

/// <summary>A recorded input trace (<c>*.replay.json</c> in the project).</summary>
/// <param name="File">Relative to the project.</param>
public sealed record ReplayResult(string Name, string File, ReplayState State, string Reason)
{
    public string Engine { get; init; } = string.Empty;

    public string Build { get; init; } = string.Empty;

    public long? Seed { get; init; }

    public double StepMs { get; init; }

    public double DurationMs { get; init; }

    public int Inputs { get; init; }

    public IReadOnlyList<string> Gates { get; init; } = Array.Empty<string>();

    /// <summary>Gets the short pictures and clips that belong to it, relative to the project.</summary>
    public IReadOnlyList<string> Samples { get; init; } = Array.Empty<string>();

    public IReadOnlyList<string> Changed { get; init; } = Array.Empty<string>();

    public string? ReceiptId { get; init; }
}

// ---------------------------------------------------------------- Performance (WF-48)

/// <summary>One measured run (<c>*.perf.json</c>, or a CSV of frame times).</summary>
/// <param name="File">Relative to the project.</param>
public sealed record PerformanceCapture(string File, string Name, DateTime CapturedUtc)
{
    public string? Gpu { get; init; }

    public string? Cpu { get; init; }

    public string? Route { get; init; }

    public string? Resolution { get; init; }

    public string? Quality { get; init; }

    public string? Driver { get; init; }

    public string? Build { get; init; }

    /// <summary>Gets the name of the replay that drove the run, if one did.</summary>
    public string? Replay { get; init; }

    public int Frames { get; init; }

    public double AverageMs { get; init; }

    public double P95Ms { get; init; }

    public double P99Ms { get; init; }

    /// <summary>Gets the most memory used; null when it was not measured.</summary>
    public double? PeakMemoryMb { get; init; }

    /// <summary>Gets how long streaming held frames up in all; null when it was not measured.</summary>
    public double? StallMs { get; init; }

    /// <summary>Gets why it cannot be used; null when it can.</summary>
    public string? Problem { get; init; }
}

/// <param name="Name">"average_frame", "p95_frame", "p99_frame", "peak_memory" or "streaming_stalls".</param>
public sealed record PerformanceMetric(string Name, double Before, double After, string Unit, bool Worse);

/// <summary>Two runs compared.</summary>
/// <param name="Verdict">"pass", "regression", "partial", "stale" or "incomparable"; "none" without two runs.</param>
public sealed record PerformanceComparison(string Verdict, PerformanceCapture? Before, PerformanceCapture? After, IReadOnlyList<PerformanceMetric> Metrics, IReadOnlyList<string> Reasons)
{
    public string? ReceiptId { get; init; }
}

// ---------------------------------------------------------------- Application smoke (WF-42)

/// <summary>A crash or hang Windows recorded.</summary>
/// <param name="Module">The part it happened in, without a path.</param>
public sealed record AppCrash(DateTime TimeUtc, string Kind, string Module, string Code);

/// <summary>What the last try of the app shows. Winhance does not start it.</summary>
/// <param name="State">"passed", "failed", "unknown" or "not_set_up".</param>
public sealed record AppSmokeResult(string State, string Reason)
{
    public bool Launched { get; init; }

    public bool WindowSeen { get; init; }

    public IReadOnlyList<AppCrash> Crashes { get; init; } = Array.Empty<AppCrash>();

    public int LogErrors { get; init; }

    public int Screenshots { get; init; }

    public string? ReceiptId { get; init; }
}

// ---------------------------------------------------------------- Assets (WF-45)

/// <summary>A model, texture, sound or animation of the project.</summary>
/// <param name="File">Relative to the project.</param>
/// <param name="Kind">"model", "texture", "sound", "animation" or "engine".</param>
public sealed record AssetRecord(string File, string Kind, long Size)
{
    /// <summary>Gets where it came from; null when nothing says so.</summary>
    public string? Source { get; init; }

    /// <summary>Gets the licence, or the file that states it; null when nothing says so.</summary>
    public string? Licence { get; init; }

    /// <summary>Gets what was changed on it, or that it changed since it was recorded.</summary>
    public string? Changes { get; init; }

    /// <summary>Gets the project files that use it.</summary>
    public IReadOnlyList<string> UsedBy { get; init; } = Array.Empty<string>();

    /// <summary>Gets a value indicating whether it is in a folder that is usually emptied without asking.</summary>
    public bool InCache { get; init; }

    /// <summary>Gets a value indicating whether it must be kept. Only a cached copy of a file that is also elsewhere in
    /// the project is not.</summary>
    public bool Protected { get; init; } = true;

    public string ProtectedBecause { get; init; } = string.Empty;
}

/// <param name="Complete">False when some files could not be read, so a use may be missing here.</param>
public sealed record AssetReport(IReadOnlyList<AssetRecord> Assets, bool Complete, string? Problem);

// ---------------------------------------------------------------- All of it for one project

/// <summary>What the user recorded about an asset.</summary>
/// <param name="File">Relative to the project.</param>
/// <param name="Fingerprint">The file's content when it was recorded.</param>
public sealed record AssetNote(string File, string Source, string Licence, string Changes, string? Fingerprint);

/// <summary>What the user chose for a project's checks. The app saves it; assistants cannot.</summary>
public sealed record ProjectSetup(string ProjectId)
{
    /// <summary>The platforms a Unity or Unreal project can be exported for.</summary>
    public static readonly IReadOnlyList<string> ExportTargets = new[] { "Windows", "Linux", "macOS", "Android", "iOS", "Web" };

    /// <summary>Gets the app to look at after a try, and the drive it was on when it was chosen.</summary>
    public string? AppExe { get; init; }

    public string? AppVolumeId { get; init; }

    public string? AppLog { get; init; }

    /// <summary>Gets the folder with the app's screenshots.</summary>
    public string? AppSamples { get; init; }

    /// <summary>Gets the platform a Unity or Unreal project is exported for.</summary>
    public string? ExportTarget { get; init; }

    /// <summary>Gets the drive the export goes to, and the folder on it.</summary>
    public string? ExportVolumeId { get; init; }

    public string? ExportFolder { get; init; }

    /// <summary>Gets the run new runs are compared with, relative to the project.</summary>
    public string? PerformanceBaseline { get; init; }

    public IReadOnlyList<AssetNote> Assets { get; init; } = Array.Empty<AssetNote>();
}

public interface IProjectSetups
{
    ProjectSetup Of(string projectId);

    void Save(ProjectSetup setup);

    /// <summary>Records where an asset comes from, with the content it has now (so a later change is noticed).</summary>
    /// <param name="root">Where the project is now.</param>
    void Record(string projectId, string root, AssetNote note);
}

/// <summary>The gates of a project and everything that speaks for or against them.</summary>
public sealed record GateSummary(IReadOnlyList<GateResult> Gates, GateDecision Decision)
{
    public IReadOnlyList<ReplayResult> Replays { get; init; } = Array.Empty<ReplayResult>();

    public IReadOnlyList<PerformanceCapture> Captures { get; init; } = Array.Empty<PerformanceCapture>();

    public PerformanceComparison Performance { get; init; } = new("none", null, null, Array.Empty<PerformanceMetric>(), Array.Empty<string>());

    public AppSmokeResult App { get; init; } = new("not_set_up", string.Empty);

    public AssetReport Assets { get; init; } = new(Array.Empty<AssetRecord>(), true, null);

    public IReadOnlyList<FeedbackItem> Feedback { get; init; } = Array.Empty<FeedbackItem>();

    /// <summary>Gets what could not be read or matched.</summary>
    public IReadOnlyList<string> Notes { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Checks one pinned project (agent contract WF-39, WF-42 to WF-45, WF-47 to WF-49). It reads files, version resources
/// and Windows' crash records. It starts no program, and none of the project's code runs.
/// </summary>
/// <remarks>Every method throws <see cref="InvalidOperationException"/> when the project cannot be worked on now, and
/// <see cref="System.IO.DirectoryNotFoundException"/> when its drive went away meanwhile.</remarks>
public interface IProjectChecks
{
    ToolchainReport Tools(string projectId, CancellationToken cancellationToken = default);

    GateSummary Gates(string projectId, CancellationToken cancellationToken = default);

    /// <summary>Compares two runs of the project by their files.</summary>
    PerformanceComparison Compare(string projectId, string before, string after, CancellationToken cancellationToken = default);
}
