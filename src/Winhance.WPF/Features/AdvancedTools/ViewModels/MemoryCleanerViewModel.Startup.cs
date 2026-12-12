using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>One startup item in the Startup section: what it is, what it cost on the last boot, its trend, its switch.</summary>
public sealed class StartupRow
{
    public StartupRow(StartupItemReport report)
    {
        Report = report;
    }

    public StartupItemReport Report { get; }

    public string Key => Report.Item.Key;

    public string Name => Report.Item.Name;

    public bool IsNew => Report.IsNew;

    public bool Enabled => Report.Item.Enabled;

    public bool CanToggle => Report.Item.CanToggle;

    public string Publisher => Report.Item.Publisher ?? MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_Unknown", "unknown");

    public string StateText => Enabled ? MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_On", "On") : MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_Off", "Off");

    public string ToggleText => Enabled ? MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_TurnOff", "Turn off") : MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_TurnOn", "Turn on");

    public string StartedText => Report.LastBoot is { State: StartupCostState.Measured, StartedAfterSignIn: { } t } ? MemoryCleanerViewModel.StartupDelay(t) : string.Empty;

    public string CpuText => Report.LastBoot is { State: StartupCostState.Measured, CpuTime: { } cpu } ? $"{cpu.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture)} s" : string.Empty;

    public string MemoryText => Report.LastBoot is { State: StartupCostState.Measured, PeakMemory: { } m } ? MemoryCleanerViewModel.Size((ulong)Math.Max(0, m)) : string.Empty;

    /// <summary>"Measured", or why not ("Not running when measured", "Runs through a Windows host", ...).</summary>
    public string CostState => MemoryCleanerViewModel.CostStateText(Report.LastBoot);

    public string TrendText => Report.Trend switch
    {
        StartupTrend.Heavier => MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_Heavier", "heavier than before"),
        StartupTrend.Lighter => MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_Lighter", "lighter than before"),
        StartupTrend.Steady => MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_Steady", "steady"),
        _ => string.Empty,
    };

    /// <summary>Plan G11: whether its program was used after it started on the last boot ("never used (3 h watched)").</summary>
    public string UseText => MemoryCleanerViewModel.UseText(Report.LastUse);

    /// <summary>Costs time at boot (measured) and was never used: worth turning off.</summary>
    public bool NeverUsed => Report.LastBoot is { State: StartupCostState.Measured } && Report.LastUse is { Verdict: StartupUseVerdict.NotUsed };

    /// <summary>Gets the tooltip: command, where it is kept, what it is, and its cost on each kept boot.</summary>
    public string Tip
    {
        get
        {
            var lines = new List<string> { Report.Item.Command, Report.Item.Location };
            if (Report.Item.Description is { Length: > 0 } d)
            {
                lines.Add(d);
            }

            var boots = Report.Boots.Where(b => b.State == StartupCostState.Measured).ToList();
            if (boots.Count > 0)
            {
                lines.Add(string.Format(
                    CultureInfo.CurrentCulture,
                    MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_BootsTip", "Measured on {0} boot(s): {1}"),
                    boots.Count,
                    string.Join("; ", boots.Select(b => $"{(b.StartedAfterSignIn is { } t ? MemoryCleanerViewModel.StartupDelay(t) : "?")}, {(b.PeakMemory is { } m ? MemoryCleanerViewModel.Size((ulong)Math.Max(0, m)) : "?")}"))));
            }

            if (Report.LastUse is { } use)
            {
                lines.Add(MemoryCleanerViewModel.UseDetail(use));
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public override string ToString() => $"{Name}: {StateText}, {CostState}" + (UseText.Length > 0 ? $", {UseText}" : string.Empty);
}

/// <summary>One logged turn-off, turn-on or revert, with Revert when it can be put back.</summary>
public sealed class StartupChangeRow
{
    public StartupChangeRow(StartupChange change)
    {
        Change = change;
    }

    public StartupChange Change { get; }

    public string Id => Change.Id;

    public bool CanRevert => Change.Done && !Change.Reverted;

    public string Text
    {
        get
        {
            var what = Change.RevertOf != null
                ? MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_Reverted", "put back")
                : Change.Enable
                    ? MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_TurnedOn", "turned on")
                    : MemoryCleanerViewModel.StartupText("MemoryCleaner_Startup_TurnedOff", "turned off");
            return $"{Change.TimeUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)}  {Change.Name} {what}: {Change.Result}";
        }
    }

    public override string ToString() => Text;
}

/// <summary>
/// Startup section (2.2, plan Z12, G11): every startup item with what it cost on the last boot (measured from its own
/// process: start after sign-in, CPU time, peak memory), its trend over the kept boots, a "new" badge, and a switch that
/// works the way Task Manager's does, with Revert. Nothing here runs by itself; the watch measures in the background.
/// </summary>
public partial class MemoryCleanerViewModel
{
    private IStartupWatchService? _startupWatch;

    /// <summary>Gets the startup watch (set by the app; none in design mode and most tests).</summary>
    public IStartupWatchService? StartupWatch
    {
        get => _startupWatch;
        init
        {
            _startupWatch = value;
            if (value != null)
            {
                value.Changed += (_, _) => Dispatch(FillStartup);
            }
        }
    }

    [ObservableProperty]
    private bool _isStartupSection;

    [ObservableProperty]
    private string _startupSummary = string.Empty;

    [ObservableProperty]
    private string _startupProblem = string.Empty;

    [ObservableProperty]
    private bool _hasStartupChanges;

    public ObservableCollection<StartupRow> StartupRows { get; } = new();

    public ObservableCollection<StartupChangeRow> StartupChanges { get; } = new();

    partial void OnIsStartupSectionChanged(bool value)
    {
        if (value)
        {
            FillStartup();
            _ = RefreshStartupAsync();
        }
    }

    /// <summary>Lists the items again (and measures this boot when it is due).</summary>
    [RelayCommand]
    private async Task RefreshStartupAsync()
    {
        if (StartupWatch == null)
        {
            StartupSummary = StartupText("MemoryCleaner_Startup_NotAvailable", "The startup watch is not available here.");
            return;
        }

        try
        {
            await StartupWatch.CheckNowAsync();
        }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.IO.IOException)
        {
            StatusMessage = string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_CheckFailed", "Startup items could not be read: {0}"), ex.Message);
        }

        FillStartup();
    }

    /// <summary>Turns the item off or on (the user's click; never automatic).</summary>
    [RelayCommand]
    private async Task ToggleStartupAsync(StartupRow? row)
    {
        if (StartupWatch == null || row is not { CanToggle: true })
        {
            return;
        }

        StatusMessage = StartupText("MemoryCleaner_Startup_Changing", "Changing...");
        var result = await StartupWatch.SetEnabledAsync(row.Key, !row.Enabled);
        StatusMessage = result.Message;
        FillStartup();
    }

    /// <summary>Puts back what a logged change replaced.</summary>
    [RelayCommand]
    private async Task RevertStartupAsync(StartupChangeRow? row)
    {
        if (StartupWatch == null || row is not { CanRevert: true })
        {
            return;
        }

        StatusMessage = StartupText("MemoryCleaner_Startup_Changing", "Changing...");
        var result = await StartupWatch.RevertAsync(row.Id);
        StatusMessage = result.Message;
        FillStartup();
    }

    /// <summary>Shows the watch's last report: new items first, then the costliest.</summary>
    internal void FillStartup()
    {
        var report = StartupWatch?.Current ?? StartupWatchReport.Empty;
        StartupRows.Clear();
        foreach (var item in report.Items
            .OrderByDescending(r => r.IsNew)
            .ThenByDescending(r => r.LastBoot?.PeakMemory ?? -1)
            .ThenBy(r => r.Item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            StartupRows.Add(new StartupRow(item));
        }

        StartupChanges.Clear();
        foreach (var change in report.Changes.AsEnumerable().Reverse().Take(20))
        {
            StartupChanges.Add(new StartupChangeRow(change));
        }

        HasStartupChanges = StartupChanges.Count > 0;
        StartupSummary = StartupSummaryText(report);
        StartupProblem = report.Problem ?? string.Empty;
    }

    internal static string StartupSummaryText(StartupWatchReport report)
    {
        if (report.Checked == null)
        {
            return StartupText("MemoryCleaner_Startup_NotChecked", "Not checked yet.");
        }

        var on = report.Items.Count(i => i.Item.Enabled);
        var text = string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_Count", "{0} startup items, {1} on."), report.Items.Count, on);
        if (report.Boots.Count == 0)
        {
            return text + " " + StartupText("MemoryCleaner_Startup_NoBootYet", "No boot measured yet: a boot is measured three minutes after sign-in while Winhance runs.");
        }

        var last = report.Boots[^1];
        var measured = last.Costs.Values.Count(c => c.State == StartupCostState.Measured);
        text += " " + string.Format(
            CultureInfo.CurrentCulture,
            StartupText("MemoryCleaner_Startup_LastBoot", "Last boot (sign-in {0}): {1} items measured; {2} boot(s) kept."),
            last.SignInUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            measured,
            report.Boots.Count);
        if (last.BootDuration is { } boot)
        {
            text += " " + string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_WindowsBoot", "Windows took {0} s to boot."), boot.TotalSeconds.ToString("0", CultureInfo.CurrentCulture));
        }

        // Plan G11: "costs 4 s at boot, never used".
        var unused = report.Items
            .Where(i => i.Item.Enabled && i.LastBoot is { State: StartupCostState.Measured } && i.LastUse is { Verdict: StartupUseVerdict.NotUsed })
            .ToList();
        if (unused.Count > 0)
        {
            text += " " + string.Format(
                CultureInfo.CurrentCulture,
                StartupText("MemoryCleaner_Startup_NeverUsedSummary", "Started at boot but never used since: {0}."),
                string.Join(", ", unused.Select(i => i.LastBoot!.CpuTime is { } cpu
                    ? string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_NeverUsedItem", "{0} (costs {1} s CPU at boot)"), i.Item.Name, cpu.TotalSeconds.ToString("0.0", CultureInfo.CurrentCulture))
                    : i.Item.Name)));
        }

        return text;
    }

    /// <summary>Plan G11: one short verdict for the list.</summary>
    internal static string UseText(StartupUse? use) => use?.Verdict switch
    {
        null => string.Empty,
        StartupUseVerdict.Used => string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_Used", "used: {0} in front"), Minutes(use.ForegroundTime)),
        StartupUseVerdict.BackgroundOnly => use.HadWindow
            ? StartupText("MemoryCleaner_Startup_WindowNeverFront", "showed a window, never in front")
            : string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_BackgroundOnly", "worked in the background only ({0} s CPU)"), use.CpuAfterStart.TotalSeconds.ToString("0", CultureInfo.CurrentCulture)),
        StartupUseVerdict.NotUsed => string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_NeverUsed", "never used ({0} watched)"), Minutes(use.Watched)),
        _ => string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_Watching", "watching ({0} so far)"), Minutes(use.Watched)),
    };

    /// <summary>Plan G11: the figures behind the verdict, for the tooltip.</summary>
    internal static string UseDetail(StartupUse use) => string.Format(
        CultureInfo.CurrentCulture,
        StartupText("MemoryCleaner_Startup_UseDetail", "Since its start on the last boot: watched {0}, in front {1}, {2}, {3} s CPU after its first minutes."),
        Minutes(use.Watched),
        Minutes(use.ForegroundTime),
        use.HadWindow ? StartupText("MemoryCleaner_Startup_HadWindow", "showed a window") : StartupText("MemoryCleaner_Startup_NoWindow", "no window"),
        use.CpuAfterStart.TotalSeconds.ToString("0", CultureInfo.CurrentCulture));

    /// <summary>"45 min", "3 h 10 min".</summary>
    internal static string Minutes(TimeSpan t) => t.TotalHours >= 1
        ? string.Format(CultureInfo.CurrentCulture, "{0} h {1} min", (int)t.TotalHours, t.Minutes)
        : string.Format(CultureInfo.CurrentCulture, "{0} min", (int)t.TotalMinutes);

    internal static string CostStateText(StartupCost? cost) => cost?.State switch
    {
        StartupCostState.Measured => StartupText("MemoryCleaner_Startup_Measured", "measured"),
        StartupCostState.NotRunning => StartupText("MemoryCleaner_Startup_NotRunning", "not running when measured (finished, failed, or never started)"),
        StartupCostState.NoProgram => StartupText("MemoryCleaner_Startup_NoProgram", "cannot be measured: it runs through a Windows host or a script"),
        StartupCostState.NoAccess => StartupText("MemoryCleaner_Startup_NoAccess", "cannot be measured: Windows would not let it be read"),
        StartupCostState.Disabled => StartupText("MemoryCleaner_Startup_DisabledThen", "off on that boot"),
        _ => StartupText("MemoryCleaner_Startup_NotMeasured", "not measured yet"),
    };

    /// <summary>"12 s after sign-in", "3 s before sign-in".</summary>
    internal static string StartupDelay(TimeSpan t) => t < TimeSpan.Zero
        ? string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_BeforeSignIn", "{0} s before sign-in"), (-t.TotalSeconds).ToString("0", CultureInfo.CurrentCulture))
        : string.Format(CultureInfo.CurrentCulture, StartupText("MemoryCleaner_Startup_AfterSignIn", "{0} s after sign-in"), t.TotalSeconds.ToString("0", CultureInfo.CurrentCulture));

    /// <summary>Plan C9: text from the language file; the English text when no language is loaded (tests).</summary>
    internal static string StartupText(string key, string english)
    {
        var text = Winhance.WPF.Features.Common.Services.LocalizationManager.Instance[key];
        return string.IsNullOrEmpty(text) || text.StartsWith('[') ? english : text;
    }
}
