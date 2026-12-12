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

/// <summary>One drive on the all-drives dashboard: its meter, how full it is and how much it grew this week.</summary>
public sealed class DashboardDriveRow
{
    /// <summary>A change smaller than this reads as "held" (as in the weekly report).</summary>
    public const long Unchanged = 100L * 1024 * 1024;

    public DashboardDriveRow(DriveUse use, bool indexed)
    {
        Use = use;
        Indexed = indexed;
    }

    public DriveUse Use { get; }

    /// <summary>Gets whether the search index holds this drive (its kinds can be shown).</summary>
    public bool Indexed { get; }

    public string Root => Use.Root;

    public string Title => Use.Label.Length > 0 ? $"{Use.Root.TrimEnd('\\')} {Use.Label}" : Use.Root.TrimEnd('\\');

    public string KindText => Use.Removable
        ? DriveAtlasViewModel.T("FM_AtlasDrives_Removable", "removable")
        : DriveAtlasViewModel.T("FM_AtlasDrives_Fixed", "fixed");

    public string UsedText => string.Format(
        CultureInfo.CurrentCulture,
        DriveAtlasViewModel.T("FM_AtlasDrives_Used", "{0} used of {1} ({2}) · {3} free"),
        FileItemViewModel.FormatBytes(Use.Used),
        FileItemViewModel.FormatBytes(Use.Total),
        Use.UsedShare.ToString("P0", CultureInfo.CurrentCulture),
        FileItemViewModel.FormatBytes(Use.Free));

    /// <summary>"+5.1 GB since Sat 5 Dec", "held since ...", or that there is no earlier reading yet.</summary>
    public string GrowthText => GrowthOf(Use);

    /// <summary>Gets whether the drive grew noticeably (shown in the accent colour).</summary>
    public bool IsGrowing => Use.Grown is > Unchanged;

    public string IndexedText => Indexed
        ? DriveAtlasViewModel.T("FM_AtlasDrives_Indexed", "indexed: click to see its kinds of file")
        : DriveAtlasViewModel.T("FM_AtlasDrives_NotIndexed", "not indexed: sizes from Windows");

    public IReadOnlyList<MeterPart> Meter => new[]
    {
        new MeterPart(Use.UsedShare, DriveAtlasViewModel.FullnessBrush(Use.UsedShare), UsedText),
        new MeterPart(1 - Use.UsedShare, System.Windows.Media.Brushes.Transparent, DriveAtlasViewModel.T("FM_AtlasDrives_Free", "Free")),
    };

    public string Tip => $"{Title} ({KindText}): {UsedText}; {GrowthText}; {IndexedText}";

    internal static string GrowthOf(DriveUse use)
    {
        if (use.Grown is not { } grown || use.SinceUtc is not { } since)
        {
            return DriveAtlasViewModel.T("FM_AtlasDrives_NoWeekYet", "growth shows once there is a reading from an earlier day");
        }

        var day = since.ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture);
        if (Math.Abs(grown) < Unchanged)
        {
            return string.Format(CultureInfo.CurrentCulture, DriveAtlasViewModel.T("FM_AtlasDrives_HeldSince", "held since {0}"), day);
        }

        return string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_AtlasDrives_GrewSince", "{0} since {1}"),
            (grown > 0 ? "+" : "-") + FileItemViewModel.FormatBytes(Math.Abs(grown)),
            day);
    }

    public override string ToString() => Tip;
}

/// <summary>
/// All drives side by side (plan H4): every fixed and removable drive, fullest first, indexed or not, with the
/// week's growth. One screen answers "where is my space"; an indexed drive opens its kinds of file.
/// </summary>
public sealed partial class AtlasDashboardViewModel : ObservableObject
{
    private readonly IDriveDashboardService? _service;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _summary = DriveAtlasViewModel.T("FM_AtlasDrives_Intro", "Every drive side by side, fullest first, with how much it grew since last week.");

    public AtlasDashboardViewModel(IDriveDashboardService? service)
    {
        _service = service;
    }

    public ObservableCollection<DashboardDriveRow> Drives { get; } = new();

    /// <summary>Gets or sets the indexed roots (set by the Drive Atlas).</summary>
    public Func<IReadOnlyCollection<string>> IndexedRoots { get; set; } = () => Array.Empty<string>();

    /// <summary>Gets or sets what opens an indexed drive's kinds (set by the Drive Atlas).</summary>
    public Action<string>? OpenDrive { get; set; }

    /// <summary>Gets a value indicating whether the drives were read at least once.</summary>
    public bool Loaded { get; private set; }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_service == null)
        {
            Summary = DriveAtlasViewModel.T("FM_AtlasDrives_NoService", "The drive list is not available.");
            return;
        }

        IsBusy = true;
        try
        {
            var drives = await _service.ReadAsync();
            var indexed = IndexedRoots();
            Drives.Clear();
            foreach (var d in drives)
            {
                Drives.Add(new DashboardDriveRow(d, indexed.Any(r => string.Equals(Path.GetPathRoot(r), d.Root, StringComparison.OrdinalIgnoreCase))));
            }

            Summary = SummaryOf(drives);
            Loaded = true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Summary = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Opens an indexed drive's kinds of file; an unindexed drive says how to add it.</summary>
    [RelayCommand]
    private void Open(DashboardDriveRow? row)
    {
        if (row == null)
        {
            return;
        }

        if (row.Indexed && OpenDrive != null)
        {
            OpenDrive(row.Root);
            return;
        }

        Summary = string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_AtlasDrives_AddToIndex", "{0} is not in the search index: add it in File Manager → Search to see its kinds of file."),
            row.Root.TrimEnd('\\'));
    }

    /// <summary>"4 drives: 1.2 TB free of 3.5 TB. Fullest: C: (87%). Grew most since last week: D: +20 GB."</summary>
    internal static string SummaryOf(IReadOnlyList<DriveUse> drives)
    {
        if (drives.Count == 0)
        {
            return DriveAtlasViewModel.T("FM_AtlasDrives_None", "Windows lists no fixed or removable drive that is ready.");
        }

        var text = string.Format(
            CultureInfo.CurrentCulture,
            DriveAtlasViewModel.T("FM_AtlasDrives_Summary", "{0} drives: {1} free of {2}. Fullest: {3} ({4})."),
            drives.Count,
            FileItemViewModel.FormatBytes(drives.Sum(d => d.Free)),
            FileItemViewModel.FormatBytes(drives.Sum(d => d.Total)),
            drives[0].Root.TrimEnd('\\'),
            drives[0].UsedShare.ToString("P0", CultureInfo.CurrentCulture));
        var grew = drives.Where(d => d.Grown is > DashboardDriveRow.Unchanged).OrderByDescending(d => d.Grown).FirstOrDefault();
        if (grew != null)
        {
            text += " " + string.Format(
                CultureInfo.CurrentCulture,
                DriveAtlasViewModel.T("FM_AtlasDrives_GrewMost", "Grew most since last week: {0} +{1}."),
                grew.Root.TrimEnd('\\'),
                FileItemViewModel.FormatBytes(grew.Grown!.Value));
        }

        return text;
    }
}
