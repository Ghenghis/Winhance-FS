using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>A program that keeps graphics memory while minimized, with Close and Restart (plan G10).</summary>
public sealed partial class GpuHolderRow : ObservableObject
{
    public GpuHolderRow(MinimizedGpuHolder holder, DateTime nowUtc)
    {
        Holder = holder;
        var minutes = Math.Max(0, (int)(nowUtc - holder.MinimizedSinceUtc).TotalMinutes);
        Text = $"{holder.Name} ({holder.ProcessId}): {MemoryCleanerViewModel.Size(holder.GpuMemory)} of graphics memory, minimized for {minutes} min"
            + (string.IsNullOrWhiteSpace(holder.WindowTitle) ? string.Empty : $" (\"{holder.WindowTitle}\")");
    }

    public MinimizedGpuHolder Holder { get; }

    public string Text { get; }

    [ObservableProperty]
    private string _result = string.Empty;

    [ObservableProperty]
    private bool _done;

    public override string ToString() => Text;
}

/// <summary>
/// Plan G10: graphics memory. The process list has a GPU memory column, the history chart a GPU memory line, and this
/// part lists programs that keep graphics memory while every window of theirs has been minimized for a while, with
/// Close and Restart (each asks first, as every action here that ends a program does).
/// </summary>
public partial class MemoryCleanerViewModel
{
    public static readonly int[] GpuMinuteChoices = { 5, 10, 15, 30, 60 };

    public static readonly int[] GpuThresholdChoices = { 128, 256, 512, 1024, 2048 };

    /// <summary>Notes which programs keep graphics memory while minimized (set by the app; none in most tests).</summary>
    public IGpuMemoryWatch? GpuWatch { get; init; }

    public int[] GpuMinuteOptions => GpuMinuteChoices;

    public int[] GpuThresholdOptions => GpuThresholdChoices;

    /// <summary>Minimized for at least this many minutes.</summary>
    [ObservableProperty]
    private int _gpuMinutes = 10;

    /// <summary>Holding at least this much graphics memory (MB).</summary>
    [ObservableProperty]
    private int _gpuThresholdMb = 256;

    [ObservableProperty]
    private string _gpuHolderSummary = string.Empty;

    [ObservableProperty]
    private bool _hasGpuWatch;

    public ObservableCollection<GpuHolderRow> GpuHolders { get; } = new();

    /// <summary>Restarts the graphics driver (Win+Ctrl+Shift+B; set by the app, a fake in tests).</summary>
    public IGraphicsDriverRestarter? GraphicsDriver { get; init; }

    /// <summary>Gets whether "Restart the graphics driver" is offered: programs hold graphics memory while minimized
    /// (closing or restarting them is offered first; a driver restart also frees what the driver itself kept).</summary>
    [ObservableProperty]
    private bool _isGraphicsDriverRestartOffered;

    partial void OnGpuMinutesChanged(int value)
    {
        SaveSettings();
        FillGpuHolders();
    }

    partial void OnGpuThresholdMbChanged(int value)
    {
        SaveSettings();
        FillGpuHolders();
    }

    /// <summary>Starts or stops the watch with the memory history switch (the same kind of quiet look, once a minute).</summary>
    private void UpdateGpuWatch()
    {
        UpdateServiceWatch(); // the service optimizer's hourly look (G8) runs with the history too
        if (GpuWatch == null || !_background)
        {
            return;
        }

        if (IsHistoryEnabled)
        {
            GpuWatch.Start();
        }
        else
        {
            GpuWatch.Stop();
        }
    }

    /// <summary>Takes a look now and lists what the watch found.</summary>
    [RelayCommand]
    public async Task FindGpuHoldersAsync()
    {
        if (GpuWatch == null)
        {
            return;
        }

        try
        {
            await Task.Run(GpuWatch.Sample);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.ExternalException or UnauthorizedAccessException)
        {
            GpuHolderSummary = $"Graphics memory could not be read: {ex.Message}";
            return;
        }

        FillGpuHolders();
    }

    /// <summary>Lists what the watch knows (no new look).</summary>
    public void FillGpuHolders()
    {
        HasGpuWatch = GpuWatch != null;
        if (GpuWatch == null)
        {
            return;
        }

        var found = GpuWatch.FindMinimizedHolders(TimeSpan.FromMinutes(GpuMinutes), (ulong)GpuThresholdMb * 1024 * 1024);
        GpuHolders.Clear();
        var now = Now().ToUniversalTime();
        foreach (var h in found)
        {
            GpuHolders.Add(new GpuHolderRow(h, now));
        }

        IsGraphicsDriverRestartOffered = GraphicsDriver != null && found.Count > 0;
        GpuHolderSummary = !GpuWatch.Available
            ? "Graphics memory cannot be read on this PC (no graphics driver with these counters)."
            : !GpuWatch.IsWatching
                ? "Not watching: it watches while memory history is on (History section)."
                : found.Count == 0
                    ? $"None: no program has kept {GpuThresholdMb} MB or more of graphics memory while minimized for {GpuMinutes} minutes."
                    : $"{found.Count} minimized program(s) hold {Size(found.Aggregate(0UL, (s, h) => s + h.GpuMemory))} of graphics memory.";
    }

    [RelayCommand]
    public async Task CloseGpuHolderAsync(GpuHolderRow? row)
    {
        if (_service == null || row == null || row.Done || IsBusy)
        {
            return;
        }

        var h = row.Holder;
        if (!ClaimAndConfirm("Close program", $"Close {h.Name} ({h.ProcessId})? It has been minimized and holds {Size(h.GpuMemory)} of graphics memory.\n\nUnsaved work in it is lost."))
        {
            return;
        }

        try
        {
            var r = await _service.EndProcessAsync(h.ProcessId, false, h.CreateTime);
            row.Result = r.Message;
            row.Done = r.Succeeded;
            StatusMessage = r.Message;
        }
        catch (Exception ex)
        {
            row.Result = $"Failed: {ex.Message}";
            StatusMessage = row.Result;
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshProcessesQuietlyAsync();
    }

    [RelayCommand]
    public async Task RestartGpuHolderAsync(GpuHolderRow? row)
    {
        if (_service == null || row == null || row.Done || IsBusy)
        {
            return;
        }

        var h = row.Holder;
        if (!ClaimAndConfirm("Restart program", $"Restart {h.Name} ({h.ProcessId})? It is ended and started again as it was, which gives back its {Size(h.GpuMemory)} of graphics memory.\n\nUnsaved work in it is lost."))
        {
            return;
        }

        try
        {
            var r = await _service.RestartProcessAsync(h.ProcessId, h.CreateTime);
            row.Result = r.Message;
            row.Done = r.Succeeded;
            StatusMessage = r.Message;
        }
        catch (Exception ex)
        {
            row.Result = $"Failed: {ex.Message}";
            StatusMessage = row.Result;
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshProcessesQuietlyAsync();
    }

    /// <summary>Plan G10: restarts the graphics driver, after asking and saying the screen will flash.</summary>
    [RelayCommand]
    public async Task RestartGraphicsDriverAsync()
    {
        if (GraphicsDriver == null || IsBusy)
        {
            return;
        }

        if (!ClaimAndConfirm("Restart the graphics driver", "Restart the graphics driver? This is what Win+Ctrl+Shift+B does.\n\n" +
                "The screen goes black for a moment and flashes, then comes back in a few seconds. Programs keep running and " +
                "nothing is closed, but a game or video in full screen may stutter or need a click to show its picture again.\n\n" +
                "It gives back graphics memory the driver still holds."))
        {
            return;
        }

        try
        {
            var r = await GraphicsDriver.RestartAsync();
            GpuHolderSummary = r.Message;
            StatusMessage = r.Message;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            StatusMessage = $"The graphics driver could not be restarted: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }
}
