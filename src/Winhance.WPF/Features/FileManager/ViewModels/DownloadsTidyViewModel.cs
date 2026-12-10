using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>
/// 2.1 (plan Z9, D9): Downloads tidy on the Smart Organizer page. The switch starts a one-day dry run; when it is over
/// the report (each file and where it would go) waits for Accept or Cancel; the move log has Undo per file and Undo
/// all. The switch turns it off at any time.
/// </summary>
public sealed partial class DownloadsTidyViewModel : ObservableObject
{
    private readonly IDownloadsTidyService? _service;
    private readonly Action<Action> _dispatch;
    private bool _syncing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOff), nameof(IsTrial), nameof(IsTrialReady), nameof(IsOn), nameof(HasReport))]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(CancelTrialCommand))]
    private DownloadsTidyState _state;

    [ObservableProperty]
    private bool _isSwitchedOn;

    [ObservableProperty]
    private string? _trialEndsDisplay;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(CancelTrialCommand), nameof(UndoCommand), nameof(UndoAllCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    /// <summary>Gets or sets whether the panel is open; it opens by itself for the dry run and its report.</summary>
    [ObservableProperty]
    private bool _isExpanded;

    public DownloadsTidyViewModel(IDownloadsTidyService? service, Action<Action>? dispatch = null)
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
            _service.Changed += (_, _) => _dispatch(Refresh);
            Refresh();
        }
    }

    /// <summary>Gets a value indicating whether the feature is there (no service in design view and some tests).</summary>
    public bool IsAvailable => _service != null;

    /// <summary>Gets the watched Downloads folder.</summary>
    public string Folder => _service?.Folder ?? string.Empty;

    public bool IsOff => State == DownloadsTidyState.Off;

    public bool IsTrial => State == DownloadsTidyState.Trial;

    public bool IsTrialReady => State == DownloadsTidyState.TrialReady;

    public bool IsOn => State == DownloadsTidyState.On;

    /// <summary>Gets a value indicating whether the dry-run report is shown (during and after the dry run).</summary>
    public bool HasReport => State is DownloadsTidyState.Trial or DownloadsTidyState.TrialReady;

    /// <summary>What the dry run would move.</summary>
    public ObservableCollection<DownloadsTidyReportRow> Report { get; } = new();

    /// <summary>The move log, newest first.</summary>
    public ObservableCollection<DownloadsTidyMoveRow> Moves { get; } = new();

    /// <summary>Reads state, report and log from the service.</summary>
    public void Refresh()
    {
        if (_service == null)
        {
            return;
        }

        _syncing = true;
        try
        {
            State = _service.State;
            IsSwitchedOn = State != DownloadsTidyState.Off;
            TrialEndsDisplay = _service.TrialEndsUtc?.ToLocalTime().ToString("g");
        }
        finally
        {
            _syncing = false;
        }

        Report.Clear();
        foreach (var p in _service.TrialReport)
        {
            Report.Add(new DownloadsTidyReportRow(p));
        }

        Moves.Clear();
        foreach (var m in _service.Moves)
        {
            Moves.Add(new DownloadsTidyMoveRow(m));
        }

        UndoCommand.NotifyCanExecuteChanged();
        UndoAllCommand.NotifyCanExecuteChanged();
    }

    partial void OnStateChanged(DownloadsTidyState value)
    {
        if (value is DownloadsTidyState.Trial or DownloadsTidyState.TrialReady)
        {
            IsExpanded = true;
        }
    }

    /// <summary>The switch: on starts the dry run, off turns it off (from any state).</summary>
    partial void OnIsSwitchedOnChanged(bool value)
    {
        if (_syncing || _service == null)
        {
            return;
        }

        _ = value ? RunAsync(() => _service.StartTrialAsync(), "Dry run started: for a day nothing is moved; the report fills in as downloads arrive.")
                  : RunAsync(() => _service.TurnOffAsync(), "Downloads tidy is off. The moves below can still be undone.");
    }

    private bool CanAccept() => !IsBusy && IsTrialReady;

    [RelayCommand(CanExecute = nameof(CanAccept))]
    private Task AcceptAsync() =>
        RunAsync(async () =>
        {
            if (!await _service!.AcceptAsync())
            {
                StatusMessage = "The dry run is not over yet.";
            }
        }, "Accepted: new downloads are now sorted into folders by kind.");

    private bool CanCancelTrial() => !IsBusy && HasReport;

    [RelayCommand(CanExecute = nameof(CanCancelTrial))]
    private Task CancelTrialAsync() => RunAsync(() => _service!.TurnOffAsync(), "Dry run cancelled; Downloads tidy is off and nothing was moved.");

    private bool CanUndo(DownloadsTidyMoveRow? row) => !IsBusy && row is { CanUndo: true };

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private async Task UndoAsync(DownloadsTidyMoveRow? row)
    {
        if (row == null || _service == null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await Task.Run(() => _service.UndoAsync(row.Move.Id));
            StatusMessage = result.Ok ? $"{row.Name} is back in Downloads." : result.Problems[0];
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private bool CanUndoAll() => !IsBusy && Moves.Any(m => m.CanUndo);

    [RelayCommand(CanExecute = nameof(CanUndoAll))]
    private async Task UndoAllAsync()
    {
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            var result = await Task.Run(() => _service.UndoAllAsync());
            StatusMessage = result.Ok
                ? $"{result.Restored} file(s) moved back to Downloads."
                : $"{result.Restored} file(s) moved back; {result.Problems.Count} stayed: {result.Problems[0]}";
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    private async Task RunAsync(Func<Task> action, string done)
    {
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        var before = StatusMessage;
        try
        {
            // Moving files and saving the log run off the UI thread, so the page keeps drawing meanwhile.
            await Task.Run(action);

            // Said only once the action (and its save) finished, unless the action said something itself.
            if (StatusMessage == before)
            {
                StatusMessage = done;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            StatusMessage = $"Downloads tidy: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    internal static string FormatSize(long bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double size = bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }

        return unit == 0 ? $"{bytes} B" : $"{size:0.#} {units[unit]}";
    }
}

/// <summary>A file in the dry-run report.</summary>
public sealed class DownloadsTidyReportRow
{
    public DownloadsTidyReportRow(DownloadsTidyPlanned planned) => Planned = planned;

    public DownloadsTidyPlanned Planned { get; }

    public string Name => Path.GetFileName(Planned.SourcePath);

    public string Folder => Planned.Folder;

    /// <summary>Gets where it would go, relative to Downloads ("Documents\report (1).pdf").</summary>
    public string Destination => Path.Combine(Planned.Folder, Path.GetFileName(Planned.DestinationPath));

    public string SizeDisplay => DownloadsTidyViewModel.FormatSize(Planned.Size);

    public string SeenDisplay => Planned.SeenUtc.ToLocalTime().ToString("g");
}

/// <summary>A move in the log.</summary>
public sealed class DownloadsTidyMoveRow
{
    public DownloadsTidyMoveRow(DownloadsTidyMove move) => Move = move;

    public DownloadsTidyMove Move { get; }

    public string Name => Path.GetFileName(Move.SourcePath);

    /// <summary>Gets where it went, relative to Downloads ("Documents\report (1).pdf").</summary>
    public string Destination => Path.Combine(Move.Folder, Path.GetFileName(Move.DestinationPath));

    public string SizeDisplay => DownloadsTidyViewModel.FormatSize(Move.Size);

    public string MovedDisplay => Move.MovedUtc.ToLocalTime().ToString("g");

    public bool IsUndone => Move.UndoneUtc != null;

    public bool CanUndo => Move.UndoneUtc == null;
}
