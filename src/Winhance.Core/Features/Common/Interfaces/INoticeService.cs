using System;
using System.Collections.Generic;

namespace Winhance.Core.Features.Common.Interfaces;

/// <summary>The few things worth a notice (plan C12); routine updates never are.</summary>
public enum NoticeKind
{
    /// <summary>The file-name search index finished building.</summary>
    SearchIndexBuilt,

    /// <summary>The search-inside-files index finished building.</summary>
    ContentIndexBuilt,

    /// <summary>A clean-up (temp folders, cleanup suggestions) finished.</summary>
    CleanFinished,

    /// <summary>Deleted files were recovered.</summary>
    FilesRecovered,

    /// <summary>Space watch: a drive will be full within days at its current rate.</summary>
    SpaceRunningOut,

    /// <summary>Space watch: a folder grew by gigabytes in a day.</summary>
    FolderGrewFast,

    /// <summary>A new download is a byte-for-byte copy of a file already on the PC (plan Z6).</summary>
    DuplicateDownload,

    /// <summary>The one-day dry run of Downloads tidy is over and its report is ready to accept.</summary>
    DownloadsTidyTrialReady,

    /// <summary>The weekly report (plan Z14) for the last 7 days is ready.</summary>
    WeeklyReportReady,

    /// <summary>Ransomware tripwire: many files were rewritten with random-looking contents in a short time (plan Z13).</summary>
    MassRewrite,

    /// <summary>Startup watch: a program was added to what starts with Windows (plan Z12).</summary>
    NewStartupItem,

    /// <summary>An Autopilot rule finished its watch-only day and its report is ready (plan Z10, G6).</summary>
    AutopilotReportReady,

    /// <summary>Health watch: a drive shows signs of failing (plan Z16).</summary>
    DriveFailing,

    /// <summary>A new file matches a saved search whose alert is on (plan D13).</summary>
    SavedSearchMatch,

    /// <summary>An assistant (through the MCP server) proposes moves, renames or deletes to approve (plan D8).</summary>
    AssistantProposal,

    /// <summary>A coding agent in a pinned project is silent, stuck or waits for an answer (agent contract WF-29).</summary>
    AgentNeedsLook,
}

/// <summary>One notice: what finished, in a line, and how long it took (short jobs watched on screen need none).</summary>
public sealed record Notice(NoticeKind Kind, string Title, string Message, TimeSpan Elapsed)
{
    /// <summary>A file or folder the notice can open.</summary>
    public string? OpenPath { get; init; }

    /// <summary>Something in the app the notice opens instead of a path ("proposal:&lt;id&gt;", plan D8).</summary>
    public string? OpenInApp { get; init; }

    /// <summary>Bytes the work freed or brought back (a clean-up, a recovery), for the weekly report; null when not
    /// measured.</summary>
    public long? Bytes { get; init; }

    /// <summary>Items (files, folders) the work handled, for the weekly report; null when not counted.</summary>
    public int? Items { get; init; }
}

/// <summary>
/// Notices for work that finished while the user may have looked away (plan C12): shown under the page, never as
/// a pop-up, each kind can be turned off, and the choice is remembered.
/// </summary>
public interface INoticeService
{
    /// <summary>Raised for each notice of a kind that is turned on (on the thread that posted it).</summary>
    event EventHandler<Notice>? Posted;

    IReadOnlyList<NoticeKind> Kinds { get; }

    bool IsEnabled(NoticeKind kind);

    void SetEnabled(NoticeKind kind, bool enabled);

    void Post(Notice notice);

    /// <summary>"Search index built", ... for settings.</summary>
    static string TitleOf(NoticeKind kind) => kind switch
    {
        NoticeKind.SearchIndexBuilt => "Search index built",
        NoticeKind.ContentIndexBuilt => "Inside-files index built",
        NoticeKind.CleanFinished => "Clean-up finished",
        NoticeKind.FilesRecovered => "Deleted files recovered",
        NoticeKind.SpaceRunningOut => "Drive filling up",
        NoticeKind.FolderGrewFast => "Folder grew fast",
        NoticeKind.DuplicateDownload => "Download you already have",
        NoticeKind.DownloadsTidyTrialReady => "Downloads tidy report ready",
        NoticeKind.WeeklyReportReady => "Weekly report ready",
        NoticeKind.MassRewrite => "Files rewritten like ransomware",

        NoticeKind.NewStartupItem => "New startup item",
        NoticeKind.AutopilotReportReady => "Autopilot report ready",
        NoticeKind.DriveFailing => "Drive may be failing",
        NoticeKind.SavedSearchMatch => "New file matches a saved search",
        NoticeKind.AssistantProposal => "Assistant proposes changes",
        NoticeKind.AgentNeedsLook => "Coding agent needs a look",
        _ => kind.ToString(),
    };

    static string DescriptionOf(NoticeKind kind) => kind switch
    {
        NoticeKind.SearchIndexBuilt => "When a build of the file-name index you started finishes",
        NoticeKind.ContentIndexBuilt => "When a build of the search-inside-files index you started finishes",
        NoticeKind.CleanFinished => "When Clean Selected or cleanup suggestions finish",
        NoticeKind.FilesRecovered => "When Forensics finishes recovering deleted files",
        NoticeKind.SpaceRunningOut => "When a drive will be full within a week at the rate it is filling (at most once a day)",
        NoticeKind.FolderGrewFast => "When a folder grew by 5 GB or more in a day, with the files that did it (at most once a day)",
        NoticeKind.DuplicateDownload => "When a new file in Downloads is an exact copy of one already on the PC",
        NoticeKind.DownloadsTidyTrialReady => "When the one-day dry run of Downloads tidy ends and its report is ready",
        NoticeKind.WeeklyReportReady => "When the weekly report of what Winhance found and did is ready (once a week)",
        NoticeKind.MassRewrite => "When many files in Documents, Pictures, Desktop or Downloads are rewritten with random-looking contents within a minute, as ransomware does",

        NoticeKind.NewStartupItem => "When a program is added to what starts with Windows (once per program)",
        NoticeKind.AutopilotReportReady => "When an Autopilot rule finishes its watch-only day and its report is ready",
        NoticeKind.DriveFailing => "When a drive shows signs of failing (SMART, bad blocks, a damaged file system), with what to back up first (at most once in 3 days per drive)",
        NoticeKind.SavedSearchMatch => "When a new file matches a saved search you asked to be told about (Quick Access: right-click the search)",
        NoticeKind.AssistantProposal => "When an AI assistant connected to the Winhance-FS MCP server proposes moving, renaming or deleting files (nothing changes until you approve)",
        NoticeKind.AgentNeedsLook => "When a coding agent in a pinned project goes silent with locks, a lock runs out, tasks wait for each other or an evidence ledger is damaged (once each)",
        _ => string.Empty,
    };
}
