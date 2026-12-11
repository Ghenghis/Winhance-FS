using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.FileManager.ViewModels;

/// <summary>
/// 2.2 (plan Z14, G14): the weekly report in Space Recovery. The newest report is shown; earlier weeks are in the
/// week list. Each line with more detail opens the page that has it. "Build now" builds a report for the last 7 days.
/// </summary>
public sealed partial class WeeklyReportViewModel : ObservableObject
{
    private readonly IWeeklyReportService? _service;
    private readonly Action<Action> _dispatch;

    [ObservableProperty]
    private WeeklyReportWeekRow? _selectedWeek;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BuildNowCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string? _saveProblem;

    public WeeklyReportViewModel(IWeeklyReportService? service, Action<Action>? dispatch = null)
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
        }
    }

    /// <summary>Gets a value indicating whether the report is there (no service in design view and some tests).</summary>
    public bool IsAvailable => _service != null;

    /// <summary>Opens the page a line links to (set by the File Manager).</summary>
    public Action<WeeklyReportLink>? Open { get; set; }

    /// <summary>The reports, newest first.</summary>
    public ObservableCollection<WeeklyReportWeekRow> Weeks { get; } = new();

    /// <summary>The sections of the selected week.</summary>
    public ObservableCollection<WeeklyReportSectionRow> Sections { get; } = new();

    /// <summary>Gets whether there is no report yet (the first is built a few minutes after the first start).</summary>
    public bool IsEmpty => Weeks.Count == 0;

    /// <summary>Reads the reports again, keeping the selected week when it is still there.</summary>
    public void Refresh()
    {
        var reports = _service?.Reports ?? Array.Empty<WeeklyReport>();
        var selected = SelectedWeek?.Report;
        Weeks.Clear();
        foreach (var report in reports)
        {
            Weeks.Add(new WeeklyReportWeekRow(report));
        }

        SelectedWeek = Weeks.FirstOrDefault(w => selected != null && w.Report.ToUtc == selected.ToUtc && w.Report.Scheduled == selected.Scheduled)
            ?? Weeks.FirstOrDefault();
        SaveProblem = _service?.SaveProblem;
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnSelectedWeekChanged(WeeklyReportWeekRow? value)
    {
        Sections.Clear();
        foreach (var section in value?.Report.Sections ?? Array.Empty<WeeklyReportSection>())
        {
            Sections.Add(new WeeklyReportSectionRow(section));
        }
    }

    private bool CanBuild() => _service != null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanBuild))]
    private async Task BuildNowAsync()
    {
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Building the report for the last 7 days...";
        try
        {
            var report = await _service.BuildNowAsync();
            Refresh();
            SelectedWeek = Weeks.FirstOrDefault(w => ReferenceEquals(w.Report, report)) ?? SelectedWeek;
            StatusMessage = _service.SaveProblem is { } problem
                ? $"The report was built but could not be saved: {problem}"
                : "The report for the last 7 days was built.";
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            StatusMessage = $"The report could not be built: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void OpenLine(WeeklyReportLineRow? line)
    {
        if (line is { HasLink: true })
        {
            Open?.Invoke(line.Line.Link);
        }
    }
}

/// <summary>One report in the week list: "1 Dec to 8 Dec".</summary>
public sealed class WeeklyReportWeekRow
{
    public WeeklyReportWeekRow(WeeklyReport report) => Report = report;

    public WeeklyReport Report { get; }

    /// <summary>"Mon 1 Dec to Mon 8 Dec" (local dates).</summary>
    public string Dates => $"{Day(Report.FromUtc)} – {Day(Report.ToUtc)}";

    /// <summary>Built by "Build now" rather than by the weekly schedule.</summary>
    public bool IsByHand => !Report.Scheduled;

    private static string Day(DateTime utc) =>
        DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture);
}

/// <summary>One section of the selected report.</summary>
public sealed class WeeklyReportSectionRow
{
    public WeeklyReportSectionRow(WeeklyReportSection section)
    {
        Section = section;
        Lines = section.Lines.Select(l => new WeeklyReportLineRow(l)).ToList();
    }

    public WeeklyReportSection Section { get; }

    public string Title => Section.Title;

    public IReadOnlyList<WeeklyReportLineRow> Lines { get; }

    public string? Problem => Section.Problem;

    public bool HasProblem => Section.Problem != null;

    /// <summary>Nothing happened (and the source was read).</summary>
    public bool IsQuiet => Lines.Count == 0 && !HasProblem;
}

/// <summary>One line; a line with a link opens the page with its detail.</summary>
public sealed class WeeklyReportLineRow
{
    public WeeklyReportLineRow(WeeklyReportLine line) => Line = line;

    public WeeklyReportLine Line { get; }

    public string Text => Line.Text;

    public bool HasLink => Line.Link != WeeklyReportLink.None;
}
