using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>One problem found, with what it is.</summary>
public sealed class ProblemRow
{
    public ProblemRow(FoundProblem problem)
    {
        Problem = problem;
    }

    public FoundProblem Problem { get; }

    public string Path => Problem.Path;

    public bool CanRecycle => Problem.CanRecycle;

    public string Detail => Problem.Kind switch
    {
        ProblemKind.LongPath => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_LongDetail", "{0} characters; {1} item(s) at or under it"), Problem.Size, Problem.Count.ToString("N0", CultureInfo.CurrentCulture)),
        ProblemKind.CaseClash => string.Join("  ·  ", Problem.Names ?? Array.Empty<string>()),
        ProblemKind.EmptyFolders => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_EmptyDetail", "{0} empty folder(s), no file"), Problem.Count.ToString("N0", CultureInfo.CurrentCulture)),
        ProblemKind.BrokenShortcut => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_ShortcutDetail", "points to {0}, which is gone"), Problem.Target),
        ProblemKind.FutureDate => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_FutureDetail", "modified {0}"), Problem.ModifiedUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)),
        ProblemKind.ZeroByte => DriveAtlasViewModel.T("FM_Problems_ZeroDetail", "0 bytes"),
        ProblemKind.CrowdedFolder => string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_CrowdedDetail", "{0} files directly inside"), Problem.Count.ToString("N0", CultureInfo.CurrentCulture)),
        _ => string.Empty,
    };

    public string Tip => $"{Path}: {Detail}";

    public override string ToString() => Tip;
}

/// <summary>The problems of one kind: what they are, why they matter, and the safe fix (or what to do instead).</summary>
public sealed class ProblemGroupRow
{
    public ProblemGroupRow(ProblemGroup group)
    {
        Group = group;
        Items = new ObservableCollection<ProblemRow>(group.Items.Select(i => new ProblemRow(i)));
    }

    public ProblemGroup Group { get; }

    public ProblemKind Kind => Group.Kind;

    public ObservableCollection<ProblemRow> Items { get; }

    public string Title => AtlasProblemsViewModel.TitleOf(Kind);

    public string Explanation => AtlasProblemsViewModel.ExplanationOf(Kind);

    public string CountText => Group.Total > Items.Count
        ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_CountOf", "{0} of {1} shown"), Items.Count.ToString("N0", CultureInfo.CurrentCulture), Group.Total.ToString("N0", CultureInfo.CurrentCulture))
        : Items.Count.ToString("N0", CultureInfo.CurrentCulture);

    public bool CanRecycle => Items.Count > 0 && Items[0].CanRecycle;

    public string Tip => $"{Title}: {CountText}. {Explanation}";

    public override string ToString() => Tip;
}

/// <summary>
/// Problem finders (plan H10) in the Drive Atlas: paths too long, names that differ only by case, empty folder trees,
/// broken shortcuts, future dates, zero-byte files and folders with over 100,000 files, from the search index (or by
/// walking a folder the index does not hold). Empty folder trees, broken shortcuts and empty files can go to the Recycle
/// Bin (asking first, with Undo); the others are explained.
/// </summary>
public sealed partial class AtlasProblemsViewModel : ObservableObject
{
    private readonly IProblemFinderService? _finder;
    private readonly IFileTransferService? _transfers;
    private readonly IFileUndoService? _undo;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _folder = string.Empty;

    [ObservableProperty]
    private string _status = DriveAtlasViewModel.T("FM_Problems_Intro", "Finds what Windows does not point out. Leave the folder empty to look through the whole search index.");

    public AtlasProblemsViewModel(IProblemFinderService? finder, IFileTransferService? transfers, IFileUndoService? undo)
    {
        _finder = finder;
        _transfers = transfers;
        _undo = undo;
    }

    public ObservableCollection<ProblemGroupRow> Groups { get; } = new();

    /// <summary>Asks before removing (replaced in tests).</summary>
    internal Func<string, bool> Confirm { get; set; } = message =>
        System.Windows.MessageBox.Show(message, DriveAtlasViewModel.T("FM_Problems_ConfirmTitle", "Send to Recycle Bin"), System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question) == System.Windows.MessageBoxResult.Yes;

    /// <summary>Shows an item in Explorer (replaced in tests).</summary>
    internal Action<string> ShowInExplorer { get; set; } = path => Winhance.WPF.Features.Common.Utilities.Explorer.Select(path);

    internal static string TitleOf(ProblemKind kind) => kind switch
    {
        ProblemKind.LongPath => DriveAtlasViewModel.T("FM_Problems_LongTitle", "Paths too long"),
        ProblemKind.CaseClash => DriveAtlasViewModel.T("FM_Problems_CaseTitle", "Names that differ only by case"),
        ProblemKind.EmptyFolders => DriveAtlasViewModel.T("FM_Problems_EmptyTitle", "Empty folder trees"),
        ProblemKind.BrokenShortcut => DriveAtlasViewModel.T("FM_Problems_ShortcutTitle", "Broken shortcuts"),
        ProblemKind.FutureDate => DriveAtlasViewModel.T("FM_Problems_FutureTitle", "Dates in the future"),
        ProblemKind.ZeroByte => DriveAtlasViewModel.T("FM_Problems_ZeroTitle", "Empty (zero-byte) files"),
        ProblemKind.CrowdedFolder => DriveAtlasViewModel.T("FM_Problems_CrowdedTitle", "Folders with over 100,000 files"),
        _ => kind.ToString(),
    };

    internal static string ExplanationOf(ProblemKind kind) => kind switch
    {
        ProblemKind.LongPath => DriveAtlasViewModel.T("FM_Problems_LongWhy", "Paths of 260 characters or more break many programs: copies, backups, installers and some Explorer actions fail. Shorten folder names or move the folder higher up. Nothing is removed here."),
        ProblemKind.CaseClash => DriveAtlasViewModel.T("FM_Problems_CaseWhy", "Only case-sensitive folders (used by WSL and Git) can hold these. Most Windows programs see only one of the names and may open or overwrite the wrong file. Rename one of them. Nothing is removed here."),
        ProblemKind.EmptyFolders => DriveAtlasViewModel.T("FM_Problems_EmptyWhy", "Folder trees with not a single file anywhere inside. Safe to send to the Recycle Bin: it is checked again first, and Undo brings them back. Places Windows and programs keep for themselves are left out."),
        ProblemKind.BrokenShortcut => DriveAtlasViewModel.T("FM_Problems_ShortcutWhy", "Shortcuts whose target is gone (on a drive that is connected). Safe to send to the Recycle Bin; Undo brings them back."),
        ProblemKind.FutureDate => DriveAtlasViewModel.T("FM_Problems_FutureWhy", "Files dated more than a day ahead, usually from a camera or PC with a wrong clock. Backups and \"newest first\" lists put them in the wrong place. Nothing is removed; open the folder to check the files."),
        ProblemKind.ZeroByte => DriveAtlasViewModel.T("FM_Problems_ZeroWhy", "Files with nothing in them, often left by failed downloads or copies. Files kept empty on purpose (.gitkeep, lock files) and Windows' own places are left out. Safe to send to the Recycle Bin; Undo brings them back."),
        ProblemKind.CrowdedFolder => DriveAtlasViewModel.T("FM_Problems_CrowdedWhy", "Folders with over 100,000 files directly inside are slow to open in Explorer and in many programs. Split them into subfolders. Nothing is removed here."),
        _ => string.Empty,
    };

    [RelayCommand]
    private async Task FindAsync()
    {
        if (_finder == null)
        {
            Status = DriveAtlasViewModel.T("FM_Problems_NoService", "The problem finders are not available.");
            return;
        }

        IsBusy = true;
        try
        {
            var scan = await _finder.FindAsync(string.IsNullOrWhiteSpace(Folder) ? null : Folder.Trim());
            Groups.Clear();
            foreach (var g in scan.Groups.Where(g => g.Items.Count > 0))
            {
                Groups.Add(new ProblemGroupRow(g));
            }

            Status = StatusOf(scan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Status = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal static string StatusOf(ProblemScan scan)
    {
        if (scan.Note != null)
        {
            return scan.Note;
        }

        var where = scan.Scope ?? DriveAtlasViewModel.T("FM_Problems_WholeIndex", "the whole search index");
        var found = scan.Groups.Sum(g => g.Total);
        var how = scan.FromIndex
            ? DriveAtlasViewModel.T("FM_Problems_FromIndex", "read from the search index")
            : DriveAtlasViewModel.T("FM_Problems_Walked", "the folder was read from disk");
        var text = found == 0
            ? string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_NoneFound", "No problems found in {0} ({1}, {2} ms)."), where, how, scan.Milliseconds)
            : string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_Found", "{0} problem(s) found in {1} ({2}, {3} ms)."), found.ToString("N0", CultureInfo.CurrentCulture), where, how, scan.Milliseconds);
        return scan.Complete ? text : text + " " + DriveAtlasViewModel.T("FM_Problems_Incomplete", "Some sizes and dates are not in the index yet, so empty files and future dates may be missed.");
    }

    [RelayCommand]
    private void Open(ProblemRow? row)
    {
        if (row == null)
        {
            return;
        }

        try
        {
            ShowInExplorer(row.Path);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            Status = ex.Message;
        }
    }

    /// <summary>Sends one item to the Recycle Bin (asks first, checks again first, with Undo).</summary>
    [RelayCommand]
    private Task RecycleAsync(ProblemRow? row) => row == null ? Task.CompletedTask : RecycleRowsAsync(new[] { row });

    /// <summary>Sends every listed item of a group to the Recycle Bin (asks first, checks each again first, with Undo).</summary>
    [RelayCommand]
    private Task RecycleAllAsync(ProblemGroupRow? group) => group == null ? Task.CompletedTask : RecycleRowsAsync(group.Items.ToList());

    private async Task RecycleRowsAsync(IReadOnlyList<ProblemRow> rows)
    {
        if (_finder == null || _transfers == null)
        {
            Status = DriveAtlasViewModel.T("FM_Problems_NoRecycle", "The Recycle Bin is not available.");
            return;
        }

        var fixable = rows.Where(r => r.CanRecycle).ToList();
        if (fixable.Count == 0)
        {
            Status = DriveAtlasViewModel.T("FM_Problems_NothingToFix", "These are explained, not removed.");
            return;
        }

        var still = fixable.Where(r => _finder.StillThere(r.Problem)).ToList();
        var changed = fixable.Count - still.Count;
        if (still.Count == 0)
        {
            Remove(fixable);
            Status = DriveAtlasViewModel.T("FM_Problems_AllChanged", "Nothing was removed: the items changed since they were found (a file was added, a target came back, or they are gone).");
            return;
        }

        var list = string.Join("\n", still.Take(8).Select(r => r.Path)) + (still.Count > 8 ? $"\n… (+{still.Count - 8})" : string.Empty);
        var question = string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_Problems_Confirm", "Send {0} item(s) to the Recycle Bin?\n\n{1}\n\nUndo (Ctrl+Z) in the File Browser brings them back."),
            still.Count,
            list);
        if (!Confirm(question))
        {
            Status = DriveAtlasViewModel.T("FM_Problems_Kept", "Nothing was removed.");
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _transfers.RecycleAsync(still.Select(r => r.Path).ToList());
            if (result.Undo != null)
            {
                _undo?.Record(result.Undo);
            }

            var failed = result.Errors.Count;
            Remove(fixable.Where(r => !still.Contains(r) || !Directory.Exists(r.Path) && !File.Exists(r.Path)).ToList());
            Status = string.Format(
                CultureInfo.CurrentCulture,
                DriveAtlasViewModel.T("FM_Problems_Recycled", "Sent {0} item(s) to the Recycle Bin."),
                still.Count - failed)
                + (failed > 0 ? " " + result.Errors[0] : string.Empty)
                + (changed > 0 ? " " + string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_Problems_SkippedChanged", "{0} item(s) had changed and were left alone."), changed) : string.Empty);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Remove(IReadOnlyCollection<ProblemRow> rows)
    {
        foreach (var group in Groups.ToList())
        {
            foreach (var r in rows)
            {
                group.Items.Remove(r);
            }

            if (group.Items.Count == 0)
            {
                Groups.Remove(group);
            }
        }
    }
}
