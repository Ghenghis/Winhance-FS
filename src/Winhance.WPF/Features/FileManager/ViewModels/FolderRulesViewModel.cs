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
/// Plan D9: watch-folder rules on the Smart Organizer page. The editor makes a rule (folder, condition, action); every
/// new rule starts as a dry run whose list ("would move 3 files") is shown before it can act. Accept turns it on: it
/// acts now on the listed files and quietly in the background afterwards. The log has Undo per action and Undo all.
/// </summary>
public sealed partial class FolderRulesViewModel : ObservableObject
{
    private readonly IFolderRulesService? _service;
    private readonly Action<Action> _dispatch;

    /// <summary>The actions the editor offers.</summary>
    public static IReadOnlyList<FolderRuleActionOption> Actions { get; } = new[]
    {
        new FolderRuleActionOption(FolderRuleAction.MoveTo, "Move to folder"),
        new FolderRuleActionOption(FolderRuleAction.CopyTo, "Copy to folder"),
        new FolderRuleActionOption(FolderRuleAction.RecycleBin, "Send to the Recycle Bin"),
    };

    [ObservableProperty]
    private string _newName = string.Empty;

    [ObservableProperty]
    private string _newFolder = string.Empty;

    [ObservableProperty]
    private string _newTypes = string.Empty;

    [ObservableProperty]
    private string _newPattern = string.Empty;

    [ObservableProperty]
    private string _newOlderThanDays = string.Empty;

    [ObservableProperty]
    private string _newLargerThanMb = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NeedsTarget))]
    private FolderRuleActionOption _newAction = Actions[0];

    [ObservableProperty]
    private string _newTarget = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(AcceptCommand), nameof(DryRunCommand), nameof(TurnOffCommand), nameof(RemoveCommand))]
    private FolderRuleRow? _selectedRule;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddRuleCommand), nameof(AcceptCommand), nameof(DryRunCommand), nameof(TurnOffCommand), nameof(RemoveCommand), nameof(UndoCommand), nameof(UndoAllCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private bool _isExpanded;

    public FolderRulesViewModel(IFolderRulesService? service, Action<Action>? dispatch = null)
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

    /// <summary>Gets a value indicating whether the action needs a folder to move or copy to.</summary>
    public bool NeedsTarget => NewAction.Action != FolderRuleAction.RecycleBin;

    public bool HasSelection => SelectedRule != null;

    public ObservableCollection<FolderRuleRow> Rules { get; } = new();

    /// <summary>What the selected rule's dry run would do.</summary>
    public ObservableCollection<FolderRulePlannedRow> DryRunFiles { get; } = new();

    /// <summary>The log, newest first.</summary>
    public ObservableCollection<FolderRuleLogRow> Log { get; } = new();

    /// <summary>Gets or sets how a folder is picked (tests replace the dialog).</summary>
    internal Func<string, string?> PickFolder { get; set; } = title =>
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    };

    /// <summary>Reads rules, the selected dry run and the log from the service.</summary>
    public void Refresh()
    {
        if (_service == null)
        {
            return;
        }

        var selected = SelectedRule?.Rule.Id;
        Rules.Clear();
        foreach (var rule in _service.Rules)
        {
            Rules.Add(new FolderRuleRow(rule, _service.DryRun(rule.Id).Count));
        }

        SelectedRule = Rules.FirstOrDefault(r => r.Rule.Id == selected) ?? Rules.FirstOrDefault(r => r.Rule.State == FolderRuleState.DryRun) ?? Rules.FirstOrDefault();
        Log.Clear();
        foreach (var entry in _service.Log)
        {
            Log.Add(new FolderRuleLogRow(entry));
        }

        ShowDryRun();
        UndoCommand.NotifyCanExecuteChanged();
        UndoAllCommand.NotifyCanExecuteChanged();
        if (Rules.Any(r => r.Rule.State == FolderRuleState.DryRun))
        {
            IsExpanded = true;
        }
    }

    partial void OnSelectedRuleChanged(FolderRuleRow? value) => ShowDryRun();

    private void ShowDryRun()
    {
        DryRunFiles.Clear();
        if (_service == null || SelectedRule == null)
        {
            return;
        }

        foreach (var p in _service.DryRun(SelectedRule.Rule.Id))
        {
            DryRunFiles.Add(new FolderRulePlannedRow(p));
        }
    }

    [RelayCommand]
    private void BrowseFolder()
    {
        if (PickFolder("Choose the folder the rule watches") is { } folder)
        {
            NewFolder = folder;
        }
    }

    [RelayCommand]
    private void BrowseTarget()
    {
        if (PickFolder("Choose the folder files go to") is { } folder)
        {
            NewTarget = folder;
        }
    }

    /// <summary>The editor's rule, or why it cannot be made.</summary>
    internal (FolderRuleDraft? Draft, string? Problem) Draft()
    {
        int? days = null;
        if (!string.IsNullOrWhiteSpace(NewOlderThanDays))
        {
            if (!int.TryParse(NewOlderThanDays.Trim(), NumberStyles.Integer, CultureInfo.CurrentCulture, out var d) || d < 0)
            {
                return (null, "\"Older than\" takes a whole number of days.");
            }

            days = d;
        }

        long? bytes = null;
        if (!string.IsNullOrWhiteSpace(NewLargerThanMb))
        {
            if (!double.TryParse(NewLargerThanMb.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var mb) || mb < 0)
            {
                return (null, "\"Larger than\" takes a size in MB.");
            }

            bytes = (long)(mb * 1024 * 1024);
        }

        var types = NewTypes.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries).ToList();
        var condition = new FolderRuleCondition
        {
            Types = types,
            NamePattern = string.IsNullOrWhiteSpace(NewPattern) ? null : NewPattern.Trim(),
            OlderThanDays = days,
            LargerThanBytes = bytes,
        };
        var name = string.IsNullOrWhiteSpace(NewName) ? AutoName(condition, NewAction, NewFolder, NewTarget) : NewName.Trim();
        var draft = new FolderRuleDraft(name, NewFolder.Trim().Trim('"'), condition, NewAction.Action, NeedsTarget ? NewTarget.Trim().Trim('"') : null);
        return (draft, _service?.Check(draft));
    }

    private bool CanEdit() => !IsBusy && _service != null;

    [RelayCommand(CanExecute = nameof(CanEdit))]
    private async Task AddRuleAsync()
    {
        var (draft, problem) = Draft();
        if (draft == null || problem != null)
        {
            StatusMessage = problem ?? "The rule is not complete.";
            return;
        }

        await RunAsync(async () =>
        {
            var rule = await _service!.AddAsync(draft);
            var count = _service.DryRun(rule.Id).Count;
            _dispatch(() =>
            {
                NewName = NewTypes = NewPattern = NewOlderThanDays = NewLargerThanMb = string.Empty;
                Refresh();
                SelectedRule = Rules.FirstOrDefault(r => r.Rule.Id == rule.Id);
                StatusMessage = $"\"{rule.Name}\" is in a dry run: it {FolderRuleRow.Would(rule.Action)} {count} file(s) now; nothing happens until you accept it.";
            });
        });
    }

    private bool CanAccept() => !IsBusy && SelectedRule is { Rule.State: FolderRuleState.DryRun };

    [RelayCommand(CanExecute = nameof(CanAccept))]
    private Task AcceptAsync()
    {
        var row = SelectedRule!;
        return RunAsync(async () =>
        {
            var acted = await _service!.AcceptAsync(row.Rule.Id);
            _dispatch(() => StatusMessage = acted is { } n
                ? $"\"{row.Name}\" is on: {n} file(s) handled now; it keeps working quietly in the background. Each action can be undone below."
                : "That rule is not in a dry run.");
        });
    }

    private bool CanDryRun() => !IsBusy && SelectedRule != null;

    [RelayCommand(CanExecute = nameof(CanDryRun))]
    private Task DryRunAsync()
    {
        var row = SelectedRule!;
        return RunAsync(async () =>
        {
            var planned = await _service!.RunDryRunAsync(row.Rule.Id);
            _dispatch(() => StatusMessage = $"Dry run of \"{row.Name}\": it {FolderRuleRow.Would(row.Rule.Action)} {planned.Count} file(s) now; nothing was changed.");
        });
    }

    private bool CanTurnOff() => !IsBusy && SelectedRule is { Rule.State: not FolderRuleState.Off };

    [RelayCommand(CanExecute = nameof(CanTurnOff))]
    private Task TurnOffAsync()
    {
        var row = SelectedRule!;
        return RunAsync(async () =>
        {
            await _service!.TurnOffAsync(row.Rule.Id);
            _dispatch(() => StatusMessage = $"\"{row.Name}\" is off. What it did can still be undone below.");
        });
    }

    private bool CanRemove() => !IsBusy && SelectedRule != null;

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private Task RemoveAsync()
    {
        var row = SelectedRule!;
        return RunAsync(async () =>
        {
            await _service!.RemoveAsync(row.Rule.Id);
            _dispatch(() => StatusMessage = $"\"{row.Name}\" was removed. What it did can still be undone below.");
        });
    }

    private bool CanUndo(FolderRuleLogRow? row) => !IsBusy && row is { CanUndo: true };

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task UndoAsync(FolderRuleLogRow? row)
    {
        if (row == null)
        {
            return Task.CompletedTask;
        }

        return RunAsync(async () =>
        {
            var result = await _service!.UndoAsync(row.Entry.Id);
            _dispatch(() => StatusMessage = result.Ok ? $"Undone: {row.Name} is back as it was." : result.Problems[0]);
        });
    }

    private bool CanUndoAll() => !IsBusy && Log.Any(l => l.CanUndo);

    [RelayCommand(CanExecute = nameof(CanUndoAll))]
    private Task UndoAllAsync() =>
        RunAsync(async () =>
        {
            var result = await _service!.UndoAllAsync();
            _dispatch(() => StatusMessage = result.Ok
                ? $"{result.Restored} action(s) undone."
                : $"{result.Restored} action(s) undone; {result.Problems.Count} stayed: {result.Problems[0]}");
        });

    private async Task RunAsync(Func<Task> action)
    {
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        try
        {
            // Files are moved and the log saved off the UI thread, so the page keeps drawing meanwhile.
            await Task.Run(action);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OperationCanceledException)
        {
            StatusMessage = $"Folder rules: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
            Refresh();
        }
    }

    /// <summary>A name from the rule itself ("pdf files in Downloads → PDF").</summary>
    internal static string AutoName(FolderRuleCondition condition, FolderRuleActionOption action, string folder, string target)
    {
        var what = condition.Types.Count > 0 ? string.Join(", ", condition.Types) + " files" : !string.IsNullOrWhiteSpace(condition.NamePattern) ? condition.NamePattern!.Trim() : "Files";
        var from = Path.GetFileName(folder.Trim().TrimEnd('\\'));
        var to = action.Action == FolderRuleAction.RecycleBin ? "Recycle Bin" : Path.GetFileName(target.Trim().TrimEnd('\\'));
        return $"{what} in {from} → {to}";
    }
}

/// <summary>An action in the editor's list.</summary>
public sealed record FolderRuleActionOption(FolderRuleAction Action, string Label)
{
    public override string ToString() => Label;
}

/// <summary>A rule in the list.</summary>
public sealed class FolderRuleRow
{
    public FolderRuleRow(FolderRule rule, int dryRunCount)
    {
        Rule = rule;
        DryRunCount = dryRunCount;
    }

    public FolderRule Rule { get; }

    public int DryRunCount { get; }

    public string Name => Rule.Name;

    /// <summary>Gets what the rule does, in a line ("pdf in C:\Downloads → move to C:\Documents\PDF").</summary>
    public string Summary
    {
        get
        {
            var c = Rule.Condition;
            var parts = new List<string>();
            if (c.Types.Count > 0)
            {
                parts.Add(string.Join(", ", c.Types));
            }

            if (!string.IsNullOrWhiteSpace(c.NamePattern))
            {
                parts.Add($"named {c.NamePattern}");
            }

            if (c.OlderThanDays is { } days)
            {
                parts.Add($"older than {days} day(s)");
            }

            if (c.LargerThanBytes is { } bytes)
            {
                parts.Add($"larger than {DownloadsTidyViewModel.FormatSize(bytes)}");
            }

            var action = Rule.Action switch
            {
                FolderRuleAction.MoveTo => $"move to {Rule.Target}",
                FolderRuleAction.CopyTo => $"copy to {Rule.Target}",
                _ => "send to the Recycle Bin",
            };
            return $"{string.Join(", ", parts)} in {Rule.Folder} → {action}";
        }
    }

    /// <summary>Gets where the rule is ("Dry run: would move 3 files", "On", "Off").</summary>
    public string StateText => Rule.State switch
    {
        FolderRuleState.DryRun => $"Dry run: {Would(Rule.Action)} {DryRunCount} file(s)",
        FolderRuleState.On => "On",
        _ => "Off",
    };

    internal static string Would(FolderRuleAction action) => action switch
    {
        FolderRuleAction.MoveTo => "would move",
        FolderRuleAction.CopyTo => "would copy",
        _ => "would send to the Recycle Bin",
    };
}

/// <summary>A file in a dry run.</summary>
public sealed class FolderRulePlannedRow
{
    public FolderRulePlannedRow(FolderRulePlanned planned) => Planned = planned;

    public FolderRulePlanned Planned { get; }

    public string Name => Path.GetFileName(Planned.SourcePath);

    public string Destination => Planned.DestinationPath ?? "Recycle Bin";

    public string SizeDisplay => DownloadsTidyViewModel.FormatSize(Planned.Size);
}

/// <summary>An action in the log.</summary>
public sealed class FolderRuleLogRow
{
    public FolderRuleLogRow(FolderRuleEntry entry) => Entry = entry;

    public FolderRuleEntry Entry { get; }

    public string Name => Path.GetFileName(Entry.SourcePath);

    public string RuleName => Entry.RuleName;

    public string What => Entry.Action switch
    {
        FolderRuleAction.MoveTo => $"Moved to {Entry.DestinationPath}",
        FolderRuleAction.CopyTo => $"Copied to {Entry.DestinationPath}",
        _ => "Sent to the Recycle Bin",
    };

    public string When => Entry.AtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    public bool IsUndone => Entry.UndoneUtc != null;

    public bool CanUndo => Entry.UndoneUtc == null;
}
