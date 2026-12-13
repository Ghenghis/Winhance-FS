using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>
/// History section (plan G3, G4): what the background recorder kept, a chart for any process, and the programs, handle
/// counts or kernel pools that grew steadily (leaks found by measurement). Recording runs hidden while the app is open.
/// </summary>
public partial class MemoryCleanerViewModel
{
    public static readonly string[] HistoryRanges = { "Last hour", "Last 6 hours", "Last 24 hours", "Last 7 days" };

    /// <summary>The background recorder (set by the app; none in design mode and most tests).</summary>
    public IMemoryHistoryService? History { get; init; }

    /// <summary>Plan G2: what each process and service is and whether ending it is safe.</summary>
    public IProgramKnowledgeService Knowledge { get; init; } = Winhance.Infrastructure.Features.AdvancedTools.Services.ProgramKnowledgeService.Shared;

    public IReadOnlyList<string> HistoryRangeChoices => HistoryRanges;

    [ObservableProperty]
    private bool _isHistorySection;

    [ObservableProperty]
    private bool _isHistoryEnabled = true;

    [ObservableProperty]
    private string _historyRange = HistoryRanges[1];

    [ObservableProperty]
    private string _historyStatus = string.Empty;

    [ObservableProperty]
    private string _leakSummary = string.Empty;

    /// <summary>One line on the Overview when something leaks (empty otherwise).</summary>
    [ObservableProperty]
    private string _leakNotice = string.Empty;

    [ObservableProperty]
    private HistoryRow? _selectedHistory;

    [ObservableProperty]
    private PointCollection _chartPoints = new();

    [ObservableProperty]
    private string _chartTitle = "Select a program to see its memory over time.";

    [ObservableProperty]
    private string _chartScale = string.Empty;

    /// <summary>Plan G10: the selected program's graphics memory, on its own scale (empty when it held none).</summary>
    [ObservableProperty]
    private PointCollection _gpuChartPoints = new();

    [ObservableProperty]
    private string _gpuChartScale = string.Empty;

    [ObservableProperty]
    private PointCollection _poolPoints = new();

    [ObservableProperty]
    private string _poolScale = string.Empty;

    public ObservableCollection<HistoryRow> HistoryRows { get; } = new();

    public ObservableCollection<LeakSuspect> Leaks { get; } = new();

    private MemoryHistoryRange? _range;
    private int _historyLoading;

    partial void OnIsHistorySectionChanged(bool value)
    {
        if (value)
        {
            _ = RefreshHistoryAsync();
        }
    }

    partial void OnHistoryRangeChanged(string value) => _ = RefreshHistoryAsync();

    partial void OnIsHistoryEnabledChanged(bool value)
    {
        SaveSettings();
        UpdateHistoryRecorder();
        UpdateGpuWatch();
        UpdateHistoryStatus();
    }

    partial void OnSelectedHistoryChanged(HistoryRow? value) => DrawChart();

    /// <summary>Starts or stops the recorder to match the switch (only once the app has started its background work).</summary>
    private void UpdateHistoryRecorder()
    {
        if (History == null || !_background)
        {
            return;
        }

        if (IsHistoryEnabled && !History.IsRecording)
        {
            History.Start();
            History.Sampled += OnHistorySampled;
        }
        else if (!IsHistoryEnabled && History.IsRecording)
        {
            History.Sampled -= OnHistorySampled;
            History.Stop();
        }
    }

    // While the History section is on screen it follows the recorder; otherwise nothing runs here.
    private void OnHistorySampled(object? sender, EventArgs e)
    {
        if (IsActive && IsHistorySection)
        {
            Dispatch(() => _ = RefreshHistoryAsync());
        }
    }

    public TimeSpan HistorySpan => HistoryRange switch
    {
        "Last hour" => TimeSpan.FromHours(1),
        "Last 24 hours" => TimeSpan.FromHours(24),
        "Last 7 days" => TimeSpan.FromDays(7),
        _ => TimeSpan.FromHours(6),
    };

    [RelayCommand]
    public async Task RefreshHistoryAsync()
    {
        if (History == null)
        {
            HistoryStatus = "History is not available here.";
            return;
        }

        if (Interlocked.Exchange(ref _historyLoading, 1) == 1)
        {
            return;
        }

        try
        {
            var to = Now();
            var range = await History.ReadAsync(to - HistorySpan, to);
            _range = range;
            ShowLeaks(History.FindLeaks(range));
            var leaking = Leaks.Where(l => l.Process != null).Select(l => (l.Process!.Id, l.Process.CreateTime)).ToHashSet();
            (int, long)? keep = SelectedHistory == null ? null : (SelectedHistory.Process.Id, SelectedHistory.Process.CreateTime);
            HistoryRows.Clear();
            var largest = range.Processes.Count == 0 ? 0UL : range.Processes.Max(h => h.Now);
            foreach (var h in range.Processes
                .OrderByDescending(h => leaking.Contains((h.Process.Id, h.Process.CreateTime)))
                .ThenByDescending(h => h.Now))
            {
                HistoryRows.Add(new HistoryRow(h, Leaks.FirstOrDefault(l => l.Process == h.Process), largest == 0 ? 0 : (double)h.Now / largest));
            }

            SelectedHistory = keep is { } k ? HistoryRows.FirstOrDefault(r => (r.Process.Id, r.Process.CreateTime) == k) : HistoryRows.FirstOrDefault();
            DrawChart();
            DrawPools();
            UpdateHistoryStatus();
        }
        catch (Exception ex)
        {
            HistoryStatus = $"History could not be read: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _historyLoading, 0);
        }
    }

    /// <summary>Checks the last 6 hours for leaks for the Overview's notice (quietly; nothing is shown when none).</summary>
    public async Task CheckLeaksAsync()
    {
        if (History == null)
        {
            return;
        }

        try
        {
            var to = Now();
            ShowLeaks(History.FindLeaks(await History.ReadAsync(to.AddHours(-6), to)));
        }
        catch (Exception)
        {
            // The notice stays as it was; the History section reports read errors.
        }
    }

    private void ShowLeaks(IReadOnlyList<LeakSuspect> leaks)
    {
        Leaks.Clear();
        foreach (var leak in leaks)
        {
            Leaks.Add(leak);
        }

        LeakSummary = leaks.Count == 0
            ? "No steady growth found: nothing looks like a leak in this period."
            : $"{leaks.Count} steady growth(s) found; they look like leaks.";
        LeakNotice = leaks.Count == 0
            ? string.Empty
            : leaks.Count == 1
                ? $"{leaks[0].Title}: it looks like a leak. See History."
                : $"{leaks.Count} programs or pools keep growing; they look like leaks. See History.";
    }

    private void UpdateHistoryStatus()
    {
        if (History == null)
        {
            return;
        }

        var s = History.GetStatus();
        var state = !IsHistoryEnabled
            ? "Off."
            : s.Recording
                ? $"Recording every {History.Interval.TotalSeconds:0} seconds in the background, while Winhance is open."
                : "On; recording starts with Winhance.";
        var kept = s.Oldest is { } oldest ? $" Kept since {oldest:d} ({Size((ulong)s.FileBytes)}, 7 days at most)." : string.Empty;
        var battery = s.HeldForBattery ? " On battery: samples wait in memory until the PC is plugged in." : string.Empty;
        var error = s.LastError != null ? $" Last problem: {s.LastError}" : string.Empty;
        HistoryStatus = state + kept + battery + error;
    }

    private void DrawChart()
    {
        if (SelectedHistory is not { } row || row.History.Points.Count < 2)
        {
            ChartPoints = new PointCollection();
            ChartScale = string.Empty;
            GpuChartPoints = new PointCollection();
            GpuChartScale = string.Empty;
            ChartTitle = SelectedHistory == null ? "Select a program to see its memory over time." : "Not enough samples yet for a chart.";
            return;
        }

        var points = row.History.Points;
        var (line, low, high) = Polyline(points.Select(p => (p.Time, (double)p.PrivateBytes)).ToList());
        ChartPoints = line;
        ChartTitle = $"{row.Name} ({row.Id}): memory over {Span(points[^1].Time - points[0].Time)}";
        ChartScale = $"{Size((ulong)low)} to {Size((ulong)high)}, {points[0].Time:g} to {points[^1].Time:t}";
        if (points.Any(p => p.GpuMemory > 0))
        {
            var (gpu, gpuLow, gpuHigh) = Polyline(points.Select(p => (p.Time, (double)p.GpuMemory)).ToList());
            GpuChartPoints = gpu;
            GpuChartScale = $"Graphics memory (green): {Size((ulong)gpuLow)} to {Size((ulong)gpuHigh)}";
        }
        else
        {
            GpuChartPoints = new PointCollection();
            GpuChartScale = string.Empty;
        }
    }

    private void DrawPools()
    {
        if (_range is not { System.Count: >= 2 } range)
        {
            PoolPoints = new PointCollection();
            PoolScale = string.Empty;
            return;
        }

        var (line, low, high) = Polyline(range.System.Select(p => (p.Time, (double)p.KernelPools)).ToList());
        PoolPoints = line;
        PoolScale = $"Kernel pools (driver memory): {Size((ulong)low)} to {Size((ulong)high)}";
    }

    /// <summary>
    /// A line for a 1000 x 200 canvas (stretched to fit): time across, value up, at most 600 points (the highest
    /// value of each slice, so a peak is never lost).
    /// </summary>
    public static (PointCollection Line, double Low, double High) Polyline(IReadOnlyList<(DateTime Time, double Value)> series)
    {
        var line = new PointCollection();
        if (series.Count == 0)
        {
            return (line, 0, 0);
        }

        var buckets = series.Count <= 600
            ? series
            : series.Select((p, i) => (p, i)).GroupBy(x => x.i * 600 / series.Count).Select(g => g.OrderByDescending(x => x.p.Value).First().p).ToList();
        var low = buckets.Min(p => p.Value);
        var high = buckets.Max(p => p.Value);
        var span = Math.Max(1, (buckets[^1].Time - buckets[0].Time).TotalSeconds);
        var height = high - low < 1 ? 1 : high - low;
        foreach (var (time, value) in buckets)
        {
            line.Add(new Point(1000 * (time - buckets[0].Time).TotalSeconds / span, 200 - (190 * (value - low) / height) - 5));
        }

        line.Freeze();
        return (line, low, high);
    }

    private static string Span(TimeSpan t) => t.TotalDays >= 1 ? $"{t.TotalDays:0.#} days" : t.TotalHours >= 1 ? $"{t.TotalHours:0.#} hours" : $"{t.TotalMinutes:0} minutes";
}

public sealed class HistoryRow
{
    public HistoryRow(ProcessHistory history, LeakSuspect? leak, double share = 0)
    {
        History = history;
        Leak = leak;
        (BarFill, BarRest) = MemoryCleanerViewModel.Bar(share);
    }

    /// <summary>Its memory now as a bar, relative to the largest recorded program.</summary>
    public GridLength BarFill { get; }

    public GridLength BarRest { get; }

    public ProcessHistory History { get; }

    public LeakSuspect? Leak { get; }

    public HistoryProcess Process => History.Process;

    public string Name => Process.Name;

    public int Id => Process.Id;

    public string NowText => MemoryCleanerViewModel.Size(History.Now);

    public string PeakText => MemoryCleanerViewModel.Size(History.Peak);

    /// <summary>Plan G10: graphics memory at the last sample; empty when none.</summary>
    public string GpuText => History.Points.Count == 0 || History.Points[^1].GpuMemory == 0 ? string.Empty : MemoryCleanerViewModel.Size(History.Points[^1].GpuMemory);

    public ulong GpuPeak => History.Points.Count == 0 ? 0 : History.Points.Max(p => p.GpuMemory);

    public string GrowthText
    {
        get
        {
            var g = History.GrowthPerHour;
            return Math.Abs(g) < 1024 * 1024 ? "steady" : (g > 0 ? "+" : "-") + MemoryCleanerViewModel.Size((ulong)Math.Abs(g)) + "/h";
        }
    }

    public string Status => Leak?.Kind switch
    {
        LeakKind.Memory => "Looks like a memory leak",
        LeakKind.Handles => "Looks like a handle leak",
        _ => string.Empty,
    };

    public string Tooltip => (Leak?.Detail ?? $"{History.Points.Count} samples")
        + (GpuPeak > 0 ? $"\nGraphics memory: {(GpuText.Length == 0 ? "none" : GpuText)} now, {MemoryCleanerViewModel.Size(GpuPeak)} at most" : string.Empty);
}
