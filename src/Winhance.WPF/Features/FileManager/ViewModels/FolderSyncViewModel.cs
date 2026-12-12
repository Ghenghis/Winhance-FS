using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>
/// Plan D9: "Compare and sync folders" on the Smart Organizer page. Two folders side by side (only left, only right,
/// different, same; by size and date or by content), then a one-way sync left → right: the preview lists every file
/// it would copy or replace, Sync runs exactly that list, replaced files go to the Recycle Bin, and each sync can be
/// undone from the list below.
/// </summary>
public sealed partial class FolderSyncViewModel : ObservableObject
{
    private readonly IFolderSyncService? _service;
    private readonly Action<Action> _dispatch;
    private FolderCompareReport? _report;

    /// <summary>How files are compared.</summary>
    public static IReadOnlyList<FolderCompareOption> CompareOptions { get; } = new[]
    {
        new FolderCompareOption(FolderCompareBy.SizeAndDate, "Size and date (fast)"),
        new FolderCompareOption(FolderCompareBy.Content, "Content (reads the files)"),
    };

    [ObservableProperty]
    private string _left = string.Empty;

    [ObservableProperty]
    private string _right = string.Empty;

    [ObservableProperty]
    private FolderCompareOption _compareBy = CompareOptions[0];

    [ObservableProperty]
    private bool _showSame;

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPlan))]
    [NotifyCanExecuteChangedFor(nameof(SyncCommand))]
    private FolderSyncPlan? _plan;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CompareCommand), nameof(PreviewCommand), nameof(SyncCommand), nameof(UndoCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isExpanded;

    public FolderSyncViewModel(IFolderSyncService? service, Action<Action>? dispatch = null)
    {
        _service = service;
        _dispatch = dispatch ?? (a =>
        {
            var d = Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess())
            {
                a();
            }
            else
            {
                d.BeginInvoke(a);
            }
        });
        if (_service != null)
        {
            _service.Changed += (_, _) => _dispatch(RefreshRuns);
            RefreshRuns();
        }
    }

    /// <summary>Gets a value indicating whether the feature is there.</summary>
    public bool IsAvailable => _service != null;

    public bool HasPlan => Plan != null;

    /// <summary>The comparison, side by side.</summary>
    public ObservableCollection<FolderCompareRowView> Rows { get; } = new();

    /// <summary>The sync preview.</summary>
    public ObservableCollection<FolderSyncStepView> Steps { get; } = new();

    /// <summary>Syncs that ran, newest first.</summary>
    public ObservableCollection<FolderSyncRunView> Runs { get; } = new();

    /// <summary>Gets or sets how a folder is picked (tests replace the dialog).</summary>
    internal Func<string, string?> PickFolder { get; set; } = title =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    partial void OnShowSameChanged(bool value) => ShowRows();

    partial void OnLeftChanged(string value) => Forget();

    partial void OnRightChanged(string value) => Forget();

    partial void OnCompareByChanged(FolderCompareOption value) => Forget();

    [RelayCommand]
    private void BrowseLeft()
    {
        if (PickFolder("Choose the left folder (the one copied from)") is { } folder)
        {
            Left = folder;
        }
    }

    [RelayCommand]
    private void BrowseRight()
    {
        if (PickFolder("Choose the right folder (the one copied to)") is { } folder)
        {
            Right = folder;
        }
    }

    private bool CanWork() => !IsBusy && _service != null;

    [RelayCommand(CanExecute = nameof(CanWork))]
    private async Task CompareAsync()
    {
        if (string.IsNullOrWhiteSpace(Left) || string.IsNullOrWhiteSpace(Right))
        {
            StatusMessage = "Choose both folders first.";
            return;
        }

        IsBusy = true;
        StatusMessage = "Comparing...";
        try
        {
            var left = Left.Trim().Trim('"');
            var right = Right.Trim().Trim('"');
            var by = CompareBy.By;
            var report = await Task.Run(() => _service!.CompareAsync(left, right, by));
            _report = report;
            Plan = null;
            Steps.Clear();
            ShowRows();
            Summary = $"{report.OnlyLeft:N0} only left · {report.OnlyRight:N0} only right · {report.Different:N0} different · {report.Same:N0} same";
            StatusMessage = report.OnlyLeft + report.Different == 0
                ? "Everything on the left is on the right too; nothing to sync."
                : "Click Preview sync to see what a one-way sync left → right would do.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanWork))]
    private void Preview()
    {
        if (_report == null)
        {
            StatusMessage = "Compare the folders first.";
            return;
        }

        var plan = _service!.PlanLeftToRight(_report);
        Steps.Clear();
        foreach (var step in plan.Steps)
        {
            Steps.Add(new FolderSyncStepView(step));
        }

        Plan = plan.Steps.Count == 0 ? null : plan;
        var copies = plan.Steps.Count(s => s.Kind == FolderSyncStepKind.Copy);
        var replaces = plan.Steps.Count - copies;
        StatusMessage = plan.Steps.Count == 0
            ? "Nothing to sync: the right folder already has everything the left one has."
            : $"Sync would copy {copies} file(s) and replace {replaces} ({DownloadsTidyViewModel.FormatSize(plan.Bytes)}); replaced files go to the Recycle Bin, files only on the right stay. Click Sync to run exactly this list.";
    }

    private bool CanSync() => !IsBusy && Plan != null;

    [RelayCommand(CanExecute = nameof(CanSync))]
    private async Task SyncAsync()
    {
        var plan = Plan!;
        IsBusy = true;
        StatusMessage = "Syncing...";
        try
        {
            var outcome = await Task.Run(() => _service!.SyncAsync(plan));
            Plan = null;
            Steps.Clear();
            StatusMessage = outcome.Problems.Count == 0
                ? $"Synced: {outcome.Run.Done.Count} file(s) written. It can be undone below."
                : $"Synced {outcome.Run.Done.Count} file(s); {outcome.Problems.Count} left as they were: {outcome.Problems[0]}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }

        // Shows the folders as they are now (keeping what the sync said).
        if (_report != null)
        {
            var said = StatusMessage;
            await CompareAsync();
            StatusMessage = said;
        }
    }

    private bool CanUndo(FolderSyncRunView? run) => !IsBusy && run is { CanUndo: true };

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync(FolderSyncRunView? run)
    {
        if (run == null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await Task.Run(() => _service!.UndoAsync(run.Run.Id));
            StatusMessage = result.Ok
                ? $"Sync undone: {result.Undone} file(s) put back as they were."
                : $"{result.Undone} file(s) put back; {result.Problems.Count} stayed: {result.Problems[0]}";
        }
        finally
        {
            IsBusy = false;
            RefreshRuns();
        }
    }

    private void Forget()
    {
        _report = null;
        Plan = null;
        Rows.Clear();
        Steps.Clear();
        Summary = string.Empty;
    }

    private void ShowRows()
    {
        Rows.Clear();
        if (_report == null)
        {
            return;
        }

        foreach (var row in _report.Rows.Where(r => ShowSame || r.State != FolderCompareState.Same))
        {
            Rows.Add(new FolderCompareRowView(row));
        }
    }

    private void RefreshRuns()
    {
        if (_service == null)
        {
            return;
        }

        Runs.Clear();
        foreach (var run in _service.Runs)
        {
            Runs.Add(new FolderSyncRunView(run));
        }

        UndoCommand.NotifyCanExecuteChanged();
    }
}

/// <summary>A compare method in the list.</summary>
public sealed record FolderCompareOption(FolderCompareBy By, string Label)
{
    public override string ToString() => Label;
}

/// <summary>One file of the comparison, left and right side by side.</summary>
public sealed class FolderCompareRowView
{
    public FolderCompareRowView(FolderCompareRow row) => Row = row;

    public FolderCompareRow Row { get; }

    public string Path => Row.RelativePath;

    public string LeftSize => Row.LeftSize is { } s ? DownloadsTidyViewModel.FormatSize(s) : string.Empty;

    public string LeftDate => Row.LeftModified?.ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;

    public string RightSize => Row.RightSize is { } s ? DownloadsTidyViewModel.FormatSize(s) : string.Empty;

    public string RightDate => Row.RightModified?.ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;

    public string State => Row.State switch
    {
        FolderCompareState.OnlyLeft => "Only left",
        FolderCompareState.OnlyRight => "Only right",
        FolderCompareState.Different => "Different",
        _ => "Same",
    };
}

/// <summary>One step of the sync preview.</summary>
public sealed class FolderSyncStepView
{
    public FolderSyncStepView(FolderSyncStep step) => Step = step;

    public FolderSyncStep Step { get; }

    public string Path => Step.RelativePath;

    public string What => Step.Kind == FolderSyncStepKind.Copy ? "Copy to the right" : "Replace on the right (old file to the Recycle Bin)";

    public string SizeDisplay => DownloadsTidyViewModel.FormatSize(Step.Size);
}

/// <summary>A sync in the list.</summary>
public sealed class FolderSyncRunView
{
    public FolderSyncRunView(FolderSyncRun run) => Run = run;

    public FolderSyncRun Run { get; }

    public string Folders => $"{Run.Left} → {Run.Right}";

    public string What => $"{Run.Done.Count(d => d.Kind == FolderSyncStepKind.Copy)} copied, {Run.Done.Count(d => d.Kind == FolderSyncStepKind.Replace)} replaced";

    public string When => Run.AtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public bool IsUndone => Run.UndoneUtc != null;

    public bool CanUndo => Run.UndoneUtc == null && Run.Done.Count > 0;
}
