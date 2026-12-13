using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>
/// Plan Z17: turns what each automatic feature already announces (its Changed event and current state) into the one
/// line the Automatic page shows as its last result. Features that report for themselves (search inside files, the
/// index self-check, self-maintenance, health watch) are not listed here. Every service is optional. Registered as a
/// hosted service so it is made (and follows) when the app starts; it stops following when the app stops.
/// </summary>
public sealed class AutomaticFeatureReporter : IHostedService, IDisposable
{
    private readonly IAutomaticFeatures _features;
    private readonly ILogService? _log;
    private readonly List<Action> _detach = new();

    public AutomaticFeatureReporter(IAutomaticFeatures features, ILogService? log = null)
    {
        _features = features ?? throw new ArgumentNullException(nameof(features));
        _log = log;
    }

    /// <summary>Starts following the given services (each may be null).</summary>
    public AutomaticFeatureReporter Follow(
        ISpaceWatchService? space = null,
        IDuplicateWatchService? duplicates = null,
        IDeletedFileWatch? deleted = null,
        IDriveCatalogService? catalog = null,
        IDownloadsTidyService? tidy = null,
        IAutopilotService? autopilot = null,
        IForegroundState? foreground = null,
        IStartupWatchService? startup = null,
        IRansomwareTripwire? tripwire = null,
        IWeeklyReportService? weekly = null,
        IMemoryHistoryService? history = null,
        IFolderRulesService? rules = null)
    {
        if (rules != null)
        {
            On(h => rules.Changed += h, h => rules.Changed -= h, AutomaticFeatureIds.FolderRules, () => Rules(rules));
        }

        if (space != null)
        {
            On(h => space.Changed += h, h => space.Changed -= h, AutomaticFeatureIds.SpaceWatch,
                () => space.Current.Checked == null ? null : SpaceWatchService.Summary(space.Current));
        }

        if (duplicates != null)
        {
            On(h => duplicates.Changed += h, h => duplicates.Changed -= h, AutomaticFeatureIds.DuplicateWatch,
                () => Duplicates(duplicates.GetFound().Count));
        }

        if (deleted != null)
        {
            On(h => deleted.Changed += h, h => deleted.Changed -= h, AutomaticFeatureIds.DeletedWatch,
                () => deleted.Current.Checked == null ? null : Deleted(deleted.Current));
        }

        if (catalog != null)
        {
            On(h => catalog.CatalogsChanged += h, h => catalog.CatalogsChanged -= h, AutomaticFeatureIds.DriveCatalog,
                () => Catalogs(catalog.Catalogs));
        }

        if (tidy != null)
        {
            On(h => tidy.Changed += h, h => tidy.Changed -= h, AutomaticFeatureIds.DownloadsTidy, () => Tidy(tidy));
        }

        if (autopilot != null)
        {
            On(h => autopilot.Changed += h, h => autopilot.Changed -= h, AutomaticFeatureIds.Autopilot,
                () => string.IsNullOrWhiteSpace(autopilot.Status) ? null : autopilot.Status);
        }

        if (foreground != null)
        {
            On(h => foreground.Changed += h, h => foreground.Changed -= h, AutomaticFeatureIds.ForegroundBoost,
                () => foreground.IsHeavyInFront && foreground.Program is { } p
                    ? $"Holding background work back while {p.Name} is in front"
                    : "Nothing heavy in front; background work runs as usual");
        }

        if (startup != null)
        {
            On(h => startup.Changed += h, h => startup.Changed -= h, AutomaticFeatureIds.StartupWatch,
                () => startup.Current.Checked == null ? null : Startup(startup.Current));
        }

        if (tripwire != null)
        {
            On(h => tripwire.Changed += h, h => tripwire.Changed -= h, AutomaticFeatureIds.Tripwire,
                () => Tripwire(tripwire.IsWatching, tripwire.Folders.Count, tripwire.GetIncidents().Count));
        }

        if (weekly != null)
        {
            On(h => weekly.Changed += h, h => weekly.Changed -= h, AutomaticFeatureIds.WeeklyReport,
                () => weekly.Reports.FirstOrDefault() is { } r
                    ? string.Format(CultureInfo.CurrentCulture, "Latest report: {0:d} to {1:d}", r.FromUtc.ToLocalTime(), r.ToUtc.ToLocalTime())
                    : null);
        }

        if (history != null)
        {
            On(h => history.Sampled += h, h => history.Sampled -= h, AutomaticFeatureIds.MemoryHistory, () => History(history.GetStatus()));
        }

        return this;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var d in _detach)
        {
            d();
        }

        _detach.Clear();
    }

    internal static string Duplicates(int listed) => listed switch
    {
        0 => "No new download is a copy of a file you have",
        1 => "1 download you already have is listed",
        _ => $"{listed} downloads you already have are listed",
    };

    internal static string Deleted(RecentlyDeletedList list)
    {
        var files = list.Files.Count == 1 ? "1 file" : $"{list.Files.Count:N0} files";
        var problems = list.Problems.Count > 0 ? $"; {list.Problems.Count} drive(s) could not be read" : string.Empty;
        return $"{files} deleted in the last {IDeletedFileWatch.Days} days listed{problems}";
    }

    internal static string Catalogs(IReadOnlyList<DriveCatalog> catalogs)
    {
        if (catalogs.Count == 0)
        {
            return "No drive catalogued yet; plug in a USB drive";
        }

        var building = catalogs.FirstOrDefault(c => c.IsBuilding);
        var drives = catalogs.Count == 1 ? "1 drive catalogued" : $"{catalogs.Count} drives catalogued";
        return building != null ? $"{drives}; cataloguing {building.Label} now" : drives;
    }

    /// <summary>Plan D9: how many rules act, how many wait in a dry run, and what they did.</summary>
    internal static string Rules(IFolderRulesService rules)
    {
        var all = rules.Rules;
        if (all.Count == 0)
        {
            return "No rule yet; add one in Smart Organizer";
        }

        var on = all.Count(r => r.State == FolderRuleState.On);
        var dry = all.Count(r => r.State == FolderRuleState.DryRun);
        var done = rules.Log.Count(e => e.UndoneUtc == null);
        var parts = new List<string> { on == 1 ? "1 rule on" : $"{on} rules on" };
        if (dry > 0)
        {
            parts.Add(dry == 1 ? "1 dry run waits for you" : $"{dry} dry runs wait for you");
        }

        parts.Add(done == 1 ? "1 file handled (it can be undone)" : $"{done} files handled (each can be undone)");
        return string.Join("; ", parts);
    }

    internal static string Tidy(IDownloadsTidyService tidy) => tidy.State switch
    {
        DownloadsTidyState.Trial => $"One-day trial: would move {tidy.TrialReport.Count} file(s) so far; nothing moved",
        DownloadsTidyState.TrialReady => $"Trial over: {tidy.TrialReport.Count} planned move(s) wait for you",
        DownloadsTidyState.On => tidy.Moves.Count == 1 ? "1 download sorted (it can be undone)" : $"{tidy.Moves.Count} downloads sorted (each can be undone)",
        _ => "Waiting for you to start its one-day trial",
    };

    internal static string Startup(StartupWatchReport report)
    {
        if (report.Problem is { Length: > 0 } problem)
        {
            return problem;
        }

        var items = report.Items.Count == 1 ? "1 startup item" : $"{report.Items.Count} startup items";
        return report.Boots.Count > 0 ? $"{items}; the last start was measured" : $"{items}; the next start will be measured";
    }

    internal static string Tripwire(bool watching, int folders, int incidents)
    {
        if (!watching)
        {
            return "Not watching";
        }

        var alerts = incidents switch
        {
            0 => "no alerts",
            1 => "1 alert",
            _ => $"{incidents} alerts",
        };
        return $"Watching {folders} folder(s); {alerts}";
    }

    internal static string History(MemoryHistoryStatus status)
    {
        if (!status.Recording)
        {
            return "Not recording";
        }

        if (status.HeldForBattery)
        {
            return "Held while on battery";
        }

        var kept = status.Oldest is { } oldest && status.Newest is { } newest
            ? $"{Math.Max(1, (int)Math.Round((newest - oldest).TotalDays)):N0} day(s) kept"
            : "started";
        return $"Recording every 30 s; {kept}, {status.FileBytes / (1024.0 * 1024):0.#} MB";
    }

    private void On(Action<EventHandler> add, Action<EventHandler> remove, string id, Func<string?> line)
    {
        void Handler(object? sender, EventArgs e) => Report(id, line);
        add(Handler);
        _detach.Add(() => remove(Handler));
        Report(id, line); // the state at start, when there is one
    }

    private void Report(string id, Func<string?> line)
    {
        try
        {
            if (line() is { Length: > 0 } text)
            {
                _features.Report(id, text);
            }
        }
        catch (Exception ex)
        {
            // A summary never breaks the feature that raised the event.
            _log?.Log(LogLevel.Warning, $"Automatic features: could not summarise {id}: {ex.Message}");
        }
    }
}
