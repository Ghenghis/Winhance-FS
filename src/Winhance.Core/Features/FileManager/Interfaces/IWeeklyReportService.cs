using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Winhance.Core.Features.FileManager.Interfaces;

/// <summary>Where a line of the weekly report has its detail.</summary>
public enum WeeklyReportLink
{
    /// <summary>No page has more on it.</summary>
    None,

    /// <summary>Space Recovery, Drive Atlas (Space watch forecasts).</summary>
    DriveAtlas,

    /// <summary>Space Recovery, Cleanup suggestions.</summary>
    CleanupSuggestions,

    /// <summary>Duplicate Finder ("New downloads you already have").</summary>
    DuplicateFinder,

    /// <summary>Forensics, Deleted files ("Recently deleted").</summary>
    RecentlyDeleted,

    /// <summary>Smart Organizer, Downloads tidy.</summary>
    DownloadsTidy,

    /// <summary>Search, "Catalogued drives".</summary>
    DriveCatalogs,

    /// <summary>Advanced Tools, Memory Cleaner (memory history, leaks, Autopilot).</summary>
    MemoryCleaner,
}

/// <summary>One line of a section: what happened, in a sentence, and where its detail is.</summary>
public sealed record WeeklyReportLine(string Text, WeeklyReportLink Link = WeeklyReportLink.None);

/// <summary>One part of the report, from one source.</summary>
/// <param name="Id">The source's <see cref="IWeeklyReportSource.Id"/>.</param>
/// <param name="Lines">What it found in the week; empty when nothing happened.</param>
public sealed record WeeklyReportSection(string Id, string Title, IReadOnlyList<WeeklyReportLine> Lines)
{
    /// <summary>Why the source could not be read this time, or null when it was.</summary>
    public string? Problem { get; init; }
}

/// <summary>What Winhance found and did in one week.</summary>
/// <param name="FromUtc">Start of the week (UTC).</param>
/// <param name="ToUtc">End of the week (UTC): when the report was built.</param>
/// <param name="Scheduled">Built by the weekly schedule (true) or by "Build now" (false).</param>
public sealed record WeeklyReport(DateTime FromUtc, DateTime ToUtc, bool Scheduled, IReadOnlyList<WeeklyReportSection> Sections);

/// <summary>
/// A feature's part of the weekly report (plan Z14, G14): each feature that finds or does something by itself has
/// an adapter that says, in a few lines, what it found or did between two times. Sources are independent: one that
/// fails or has nothing does not change the others. Autopilot (Z10) adds its own source.
/// </summary>
public interface IWeeklyReportSource
{
    /// <summary>A short stable name ("space", "leaks").</summary>
    string Id { get; }

    /// <summary>The section title ("Drive space").</summary>
    string Title { get; }

    /// <summary>Sections are shown in this order, lowest first.</summary>
    int Order { get; }

    /// <summary>What the feature found or did between <paramref name="fromUtc"/> and <paramref name="toUtc"/>.</summary>
    Task<IReadOnlyList<WeeklyReportLine>> GetLinesAsync(DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken = default);
}

/// <summary>
/// The weekly report (plan Z14, G14): once a week, hidden and silent, the last 7 days of every automatic feature in
/// one page (space returned, leaks found, copies found, deleted files, Downloads tidy, new drive catalogs, and what
/// Autopilot did and undid), kept for 8 weeks. One quiet notice when a new report is ready.
/// </summary>
public interface IWeeklyReportService
{
    /// <summary>How many weekly reports are kept.</summary>
    public const int Keep = 8;

    /// <summary>Gets the reports, newest first: up to <see cref="Keep"/> weekly ones and the last one built by hand.</summary>
    IReadOnlyList<WeeklyReport> Reports { get; }

    /// <summary>Gets why the reports could not be saved, or null when the last save worked.</summary>
    string? SaveProblem { get; }

    /// <summary>Raised when a report is added. May come from any thread.</summary>
    event EventHandler? Changed;

    /// <summary>Builds a report for the last 7 days now (it replaces the last one built by hand).</summary>
    Task<WeeklyReport> BuildNowAsync(CancellationToken cancellationToken = default);
}
