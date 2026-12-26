using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>Ids of the automatic features (plan Z1 to Z16) shown on the Automatic page (Z17).</summary>
public static class AutomaticFeatureIds
{
    public const string ContentIndex = "content-index";        // Z1
    public const string IndexGuard = "index-guard";            // Z4
    public const string MemoryHistory = "memory-history";      // Z3
    public const string SpaceWatch = "space-watch";            // Z5
    public const string DuplicateWatch = "duplicate-watch";    // Z6
    public const string DriveCatalog = "drive-catalog";        // Z7
    public const string DeletedWatch = "deleted-watch";        // Z8
    public const string DownloadsTidy = "downloads-tidy";      // Z9
    public const string Autopilot = "autopilot";               // Z10
    public const string ForegroundBoost = "foreground-boost";  // Z11
    public const string StartupWatch = "startup-watch";        // Z12
    public const string Tripwire = "tripwire";                 // Z13
    public const string WeeklyReport = "weekly-report";        // Z14
    public const string SelfMaintenance = "self-maintenance";  // Z15
    public const string HealthWatch = "health-watch";          // Z16
    public const string FolderRules = "folder-rules";          // D9
    public const string SearchAlerts = "search-alerts";        // D13
    public const string AssistantProposals = "assistant-proposals"; // D8
    public const string AgentWatch = "agent-watch";             // agent contract WF-29

    /// <summary>Plan G15: the "Show tray icon" setting on the Automatic page (not a feature of its own; on unless
    /// turned off). Read and written with <see cref="IAutomaticFeatures.IsOn"/> and <see cref="IAutomaticFeatures.SetOn"/>.</summary>
    public const string TrayIcon = "tray-icon";
}

/// <summary>One automatic feature as the Automatic page shows it.</summary>
/// <param name="Id">One of <see cref="AutomaticFeatureIds"/>.</param>
/// <param name="Name">"Space watch".</param>
/// <param name="What">One line: what it does by itself.</param>
/// <param name="Where">Where its results are shown in the app ("Space Recovery → Drive Atlas").</param>
/// <param name="IsOn">Its switch.</param>
/// <param name="LastResult">What its last run found or did, in a line; null before the first run.</param>
/// <param name="LastRun">When it last ran (UTC); null before the first run.</param>
public sealed record AutomaticFeatureInfo(
    string Id,
    string Name,
    string What,
    string Where,
    bool IsOn,
    string? LastResult,
    DateTime? LastRun);

/// <summary>
/// Plan Z17 (C11, G15): every automatic feature in one place, each with a switch and its last result, and one pause
/// for all of them. Switches and last results are remembered across starts. A feature that is off skips its runs
/// (it does not stop work already running); a feature without a stored choice is on.
/// </summary>
public interface IAutomaticFeatures
{
    /// <summary>Every feature, in plan order.</summary>
    IReadOnlyList<AutomaticFeatureInfo> All { get; }

    /// <summary>Raised when a switch, a last result or the pause changes (on any thread).</summary>
    event EventHandler? Changed;

    /// <summary>Whether the feature's switch is on (an unknown id is on).</summary>
    bool IsOn(string id);

    /// <summary>Turns the feature on or off and remembers it.</summary>
    void SetOn(string id, bool on);

    /// <summary>Records what the feature's last run found or did (one line, shown on the page).</summary>
    void Report(string id, string result);

    /// <summary>When a timed pause of all background work ends (UTC), or null when there is none.</summary>
    DateTime? PausedUntil { get; }

    /// <summary>Pauses all background work for <paramref name="duration"/> (it resumes by itself after).</summary>
    void PauseFor(TimeSpan duration);

    /// <summary>Pauses all background work until <see cref="ResumeAll"/> (or the next start of the app).</summary>
    void PauseUntilResumed();

    /// <summary>Ends a pause (timed or not) now.</summary>
    void ResumeAll();
}
