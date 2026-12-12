using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.FileManager.Services;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>A period the timeline looks back over.</summary>
public sealed record TimelinePeriod(TimeSpan Span, string Title)
{
    public override string ToString() => Title;
}

/// <summary>"Downloads grew 40 GB this month" and the files that did it.</summary>
public sealed class TimelineFolderRow
{
    public TimelineFolderRow(TimelineFolder folder, TimeSpan period)
    {
        Folder = folder;
        Sentence = SpaceTimelineService.Sentence(folder, period);
        Files = folder.Files.Select(f => new GrownFileRow(f)).ToList();
    }

    public TimelineFolder Folder { get; }

    public string Path => Folder.Folder;

    public string Sentence { get; }

    public IReadOnlyList<GrownFileRow> Files { get; }

    public string SourceText => Folder.Files.Count == 0
        ? DriveAtlasViewModel.T("FM_Timeline_NoFiles", "the files are not known: the Activity log does not reach back and the index lists none")
        : Folder.FilesFromActivity
            ? DriveAtlasViewModel.T("FM_Timeline_FromActivity", "files from the Activity log")
            : DriveAtlasViewModel.T("FM_Timeline_FromIndex", "largest files changed in the period, from the search index");

    public override string ToString() => $"{Sentence} ({Path})";
}

/// <summary>One kind's change in a week: a coloured chip.</summary>
public sealed record TimelineKindChip(string Kind, string Title, Brush Brush, string Text);

/// <summary>One week: the total change and the change per kind.</summary>
public sealed class TimelineWeekRow
{
    public TimelineWeekRow(TimelineWeek week)
    {
        Week = week;
        Kinds = week.Kinds.Take(6).Select(k => new TimelineKindChip(
            k.Kind,
            DriveAtlasViewModel.TitleOf(k.Kind),
            DriveAtlasViewModel.BrushOf(k.Kind),
            $"{DriveAtlasViewModel.TitleOf(k.Kind)} {Signed(k.Size)}")).ToList();
    }

    public TimelineWeek Week { get; }

    public string WeekText => string.Format(
        CultureInfo.CurrentCulture,
        DriveAtlasViewModel.T("FM_Timeline_Week", "{0} to {1}"),
        Week.StartUtc.ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture),
        Week.EndUtc.ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture));

    public string TotalText => Signed(Week.Total);

    public IReadOnlyList<TimelineKindChip> Kinds { get; }

    public string Tip => $"{WeekText}: {TotalText}" + (Kinds.Count > 0 ? "; " + string.Join(", ", Kinds.Select(k => k.Text)) : string.Empty);

    internal static string Signed(long bytes) => (bytes < 0 ? "-" : "+") + FileItemViewModel.FormatBytes(Math.Abs(bytes));

    public override string ToString() => Tip;
}

/// <summary>
/// Timeline (plan H7): where space went, per week and per kind, and the folders that grew in the chosen period with
/// the files that made them grow, from small daily readings of the index and the Activity log.
/// </summary>
public sealed partial class AtlasTimelineViewModel : ObservableObject
{
    private readonly ISpaceTimelineService? _service;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _status = DriveAtlasViewModel.T("FM_Timeline_Intro", "Where space went, per week and per kind, and which folders grew, with the files.");

    [ObservableProperty]
    private TimelinePeriod _period;

    public AtlasTimelineViewModel(ISpaceTimelineService? service)
    {
        _service = service;
        Periods = new[]
        {
            new TimelinePeriod(TimeSpan.FromDays(7), DriveAtlasViewModel.T("FM_Timeline_ThisWeek", "This week")),
            new TimelinePeriod(TimeSpan.FromDays(30), DriveAtlasViewModel.T("FM_Timeline_ThisMonth", "This month")),
            new TimelinePeriod(TimeSpan.FromDays(90), DriveAtlasViewModel.T("FM_Timeline_ThreeMonths", "Last 3 months")),
        };
        _period = Periods[1];
    }

    public IReadOnlyList<TimelinePeriod> Periods { get; }

    public ObservableCollection<TimelineFolderRow> Folders { get; } = new();

    public ObservableCollection<TimelineWeekRow> Weeks { get; } = new();

    public bool Loaded { get; private set; }

    partial void OnPeriodChanged(TimelinePeriod value)
    {
        if (Loaded)
        {
            RefreshCommand.Execute(null);
        }
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        if (_service == null)
        {
            Status = DriveAtlasViewModel.T("FM_Timeline_NoService", "The timeline is not available.");
            return;
        }

        IsBusy = true;
        try
        {
            var timeline = await _service.ReadAsync(Period.Span);
            Folders.Clear();
            foreach (var f in timeline.Folders)
            {
                Folders.Add(new TimelineFolderRow(f, timeline.Period));
            }

            Weeks.Clear();
            foreach (var w in timeline.Weeks)
            {
                Weeks.Add(new TimelineWeekRow(w));
            }

            Status = StatusOf(timeline);
            Loaded = true;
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

    internal static string StatusOf(SpaceTimeline timeline)
    {
        if (timeline.FromUtc is { } from && timeline.ToUtc is { } to)
        {
            var text = string.Format(
                CultureInfo.CurrentCulture,
                DriveAtlasViewModel.T("FM_Timeline_Between", "Compared {0} with {1} ({2} readings kept)."),
                from.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
                to.ToLocalTime().ToString("d", CultureInfo.CurrentCulture),
                timeline.Snapshots);
            return timeline.Note is { } note ? text + " " + note : text;
        }

        return timeline.Note ?? string.Empty;
    }
}
