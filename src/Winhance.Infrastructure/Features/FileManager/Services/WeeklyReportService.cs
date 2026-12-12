using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="WeeklyReportService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the app is shown before the first look.</param>
/// <param name="Interval">How often it looks whether a report is due.</param>
/// <param name="SourceLimit">How long one source may take before its section says so.</param>
public sealed record WeeklyReportTimings(TimeSpan StartDelay, TimeSpan Interval, TimeSpan SourceLimit)
{
    /// <summary>Five minutes after start, then every hour; two minutes per source.</summary>
    public static WeeklyReportTimings Default { get; } = new(TimeSpan.FromMinutes(5), TimeSpan.FromHours(1), TimeSpan.FromMinutes(2));
}

/// <summary>
/// The weekly report (2.2, plan Z14, G14). Windows has nothing like it: once a week, hidden and silent, every
/// <see cref="IWeeklyReportSource"/> (Space watch, clean-ups, leaks, Duplicate watch, deleted files, Downloads tidy,
/// drive catalogs, and Autopilot once it is there) says what it found or did in the last 7 days. A source that fails
/// or is slow gets a line saying so; the others are not touched. The last 8 weekly reports (and the last one built
/// with "Build now") are kept in <c>%LOCALAPPDATA%\Winhance\weekly-reports.json</c> (<see cref="SettingsFile"/>).
/// A report is due when the newest weekly one is 7 days old; the app looks every hour while it runs. One quiet notice
/// (<see cref="NoticeKind.WeeklyReportReady"/>) once the new report is saved. <c>WINHANCE_WEEKLY_REPORT=0</c> turns the
/// schedule off ("Build now" still works).
/// </summary>
public sealed class WeeklyReportService : IWeeklyReportService, IHostedService, IDisposable
{
    public static readonly TimeSpan Week = TimeSpan.FromDays(7);

    private readonly IReadOnlyList<IWeeklyReportSource> _sources;
    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly WeeklyReportTimings _timings;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly string _file;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<bool> _enabled;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private List<WeeklyReport>? _reports;
    private bool _unsaved;
    private WeeklyReport? _noticeDue;
    private Task? _loop;
    private int _disposed;

    public WeeklyReportService(
        IEnumerable<IWeeklyReportSource> sources,
        INoticeService? notices,
        ILogService? log = null,
        WeeklyReportTimings? timings = null,
        IBackgroundWork? work = null,
        string? file = null,
        Func<DateTime>? utcNow = null,
        Func<bool>? enabled = null,
        IAutomaticFeatures? features = null)
    {
        _features = features;
        _sources = (sources ?? throw new ArgumentNullException(nameof(sources))).OrderBy(s => s.Order).ThenBy(s => s.Id, StringComparer.Ordinal).ToList();
        _notices = notices;
        _log = log;
        _timings = timings ?? WeeklyReportTimings.Default;
        _work = work;
        _file = file ?? DefaultPath;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _enabled = enabled ?? (() => Enabled);
    }

    /// <summary>Gets a value indicating whether the weekly schedule runs (<c>WINHANCE_WEEKLY_REPORT=0</c> turns it off).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_WEEKLY_REPORT") is not "0";

    /// <summary>Gets <c>%LOCALAPPDATA%\Winhance\weekly-reports.json</c>, or the file in <c>WINHANCE_WEEKLY_REPORT_FILE</c>.</summary>
    public static string DefaultPath =>
        Environment.GetEnvironmentVariable("WINHANCE_WEEKLY_REPORT_FILE") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "weekly-reports.json");

    public event EventHandler? Changed;

    public IReadOnlyList<WeeklyReport> Reports
    {
        get
        {
            lock (_gate)
            {
                return Loaded().ToList();
            }
        }
    }

    public string? SaveProblem { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_enabled() && _loop == null)
        {
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _stop.Cancel();
        if (_loop != null)
        {
            try
            {
                await _loop.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
            {
                // stopping
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                if (_work != null)
                {
                    await _work.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                }

                try
                {
                    if (_features?.IsOn(AutomaticFeatureIds.WeeklyReport) != false)
                    {
                        await BuildIfDueAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A background job never shows an error; the next look tries again.
                    _log?.Log(LogLevel.Warning, $"Weekly report: {ex.Message}");
                }

                if (_work is { IsPaused: true })
                {
                    continue; // paused during the build: built again right after Resume
                }

                await Task.Delay(_timings.Interval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>Whether a weekly report is due: none was built in the last 7 days (one dated in the future, after the
    /// clock was set back, does not count).</summary>
    public bool IsDue(DateTime utcNow)
    {
        lock (_gate)
        {
            return !Loaded().Any(r => r.Scheduled && r.ToUtc > utcNow - Week && r.ToUtc <= utcNow + TimeSpan.FromHours(1));
        }
    }

    /// <summary>Builds the weekly report when it is due; saves a report that could not be saved before and posts its
    /// notice once it is saved. Returns the new report, or null.</summary>
    public async Task<WeeklyReport?> BuildIfDueAsync(CancellationToken cancellationToken = default)
    {
        if (_unsaved)
        {
            await _one.WaitAsync(cancellationToken).ConfigureAwait(false);
            bool cleared;
            try
            {
                var had = SaveProblem != null;
                SaveAndNotify();
                cleared = had && SaveProblem == null;
            }
            finally
            {
                _one.Release();
            }

            if (cleared)
            {
                Changed?.Invoke(this, EventArgs.Empty); // the page stops showing the save warning
            }
        }

        if (!IsDue(_utcNow()))
        {
            return null;
        }

        try
        {
            return await BuildAsync(scheduled: true, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Paused (by the user or while a game is in front): nothing is kept; it is built again after Resume.
            return null;
        }
    }

    public async Task<WeeklyReport> BuildNowAsync(CancellationToken cancellationToken = default) =>
        (await BuildAsync(scheduled: false, cancellationToken).ConfigureAwait(false))!;

    private async Task<WeeklyReport?> BuildAsync(bool scheduled, CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var to = _utcNow();
            if (scheduled && !IsDue(to))
            {
                return null; // built while this call waited
            }

            var from = to - Week;

            // A scheduled build is background work: it shows in the status strip and stops when work is paused.
            using var job = scheduled ? _work?.Begin("Weekly report") : null;
            using var paused = job == null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, job.Paused);
            var token = paused?.Token ?? ct;
            var sections = new List<WeeklyReportSection>();
            foreach (var source in _sources)
            {
                sections.Add(await ReadAsync(source, from, to, token).ConfigureAwait(false));
            }

            var report = new WeeklyReport(from, to, scheduled, sections);
            lock (_gate)
            {
                var list = Loaded();
                list.RemoveAll(r => !r.Scheduled); // a newer report replaces the one built by hand
                list.Add(report);
                Prune(list);
            }

            _log?.Log(LogLevel.Info, $"Weekly report built ({(scheduled ? "weekly" : "by hand")}): {sections.Count(s => s.Lines.Count > 0)} of {sections.Count} sections have news.");
            _unsaved = true;
            if (scheduled)
            {
                _noticeDue = report;
            }

            SaveAndNotify();
            Changed?.Invoke(this, EventArgs.Empty);
            return report;
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>One source's section; a source that throws or takes too long gets a section that says so.</summary>
    private async Task<WeeklyReportSection> ReadAsync(IWeeklyReportSource source, DateTime from, DateTime to, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var lines = await Task.Run(() => source.GetLinesAsync(from, to, limit.Token), limit.Token)
                .WaitAsync(_timings.SourceLimit, ct).ConfigureAwait(false);
            return new WeeklyReportSection(source.Id, source.Title, lines?.ToList() ?? new List<WeeklyReportLine>());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            limit.Cancel();
            var problem = ex is TimeoutException ? "It took too long to read." : $"It could not be read: {ex.Message}";
            _log?.Log(LogLevel.Warning, $"Weekly report: {source.Title}: {problem}");
            return new WeeklyReportSection(source.Id, source.Title, Array.Empty<WeeklyReportLine>()) { Problem = problem };
        }
    }

    /// <summary>Saves the list (under <see cref="_one"/>); once saved, posts the notice of a new weekly report.</summary>
    private void SaveAndNotify()
    {
        string json;
        lock (_gate)
        {
            json = ToJson(Loaded());
        }

        try
        {
            SettingsFile.Save(_file, json);
            _unsaved = false;
            SaveProblem = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; the next hourly look saves it again. Its notice waits for the save.
            SaveProblem = ex.Message;
            _log?.Log(LogLevel.Warning, $"Weekly report: could not save {Path.GetFileName(_file)}: {ex.Message}");
            return;
        }

        if (_noticeDue is { } report)
        {
            _noticeDue = null;
            var news = report.Sections.Where(s => s.Lines.Count > 0).Select(s => s.Title).ToList();
            var failed = report.Sections.Count(s => s.Problem != null);

            // A week is quiet only when every part could be read; a part that could not is said, never "nothing".
            var text = news.Count > 0
                ? "The last 7 days: " + string.Join(", ", news) + "."
                : failed == 0
                    ? "A quiet week: nothing to report."
                    : failed == report.Sections.Count
                        ? "None of its parts could be read this time."
                        : $"Nothing to report from what could be read; {failed} of {report.Sections.Count} parts could not be read.";
            if (news.Count > 0 && failed > 0)
            {
                text += $" {failed} part(s) could not be read.";
            }

            _notices?.Post(new Notice(
                NoticeKind.WeeklyReportReady,
                INoticeService.TitleOf(NoticeKind.WeeklyReportReady),
                text + " Space Recovery → Weekly report shows it.",
                Week));
        }
    }

    /// <summary>Newest first; the newest <see cref="IWeeklyReportService.Keep"/> weekly reports and the last one built
    /// by hand.</summary>
    private static void Prune(List<WeeklyReport> list)
    {
        list.Sort((a, b) => b.ToUtc.CompareTo(a.ToUtc));
        var weekly = 0;
        var byHand = 0;
        list.RemoveAll(r => r.Scheduled ? ++weekly > IWeeklyReportService.Keep : ++byHand > 1);
    }

    private List<WeeklyReport> Loaded()
    {
        if (_reports == null)
        {
            _reports = SettingsFile.Load(_file, Parse, _log) ?? new List<WeeklyReport>();
            Prune(_reports);
        }

        return _reports;
    }

    // ---- File: {"version":1,"reports":[{"from":..., "to":..., "scheduled":true, "sections":[{"id","title","problem","lines":[{"text","link"}]}]}]}
    // Links are kept by name: a link this version does not know reads as None.

    internal static string ToJson(IEnumerable<WeeklyReport> reports) => JsonSerializer.Serialize(new FileDto
    {
        Version = 1,
        Reports = reports.Select(r => new ReportDto
        {
            From = DateTime.SpecifyKind(r.FromUtc, DateTimeKind.Utc),
            To = DateTime.SpecifyKind(r.ToUtc, DateTimeKind.Utc),
            Scheduled = r.Scheduled,
            Sections = r.Sections.Select(s => new SectionDto
            {
                Id = s.Id,
                Title = s.Title,
                Problem = s.Problem,
                Lines = s.Lines.Select(l => new LineDto { Text = l.Text, Link = l.Link.ToString() }).ToList(),
            }).ToList(),
        }).ToList(),
    });

    /// <summary>Reads <see cref="ToJson"/>'s text; null (or a throw) for text that is not a report file.</summary>
    internal static List<WeeklyReport>? Parse(string text)
    {
        if (JsonSerializer.Deserialize<FileDto>(text) is not { Reports: { } reports })
        {
            return null;
        }

        return reports.Select(r => new WeeklyReport(
            DateTime.SpecifyKind(r.From.ToUniversalTime(), DateTimeKind.Utc),
            DateTime.SpecifyKind(r.To.ToUniversalTime(), DateTimeKind.Utc),
            r.Scheduled,
            (r.Sections ?? new List<SectionDto>()).Select(s => new WeeklyReportSection(
                s.Id ?? string.Empty,
                s.Title ?? string.Empty,
                (s.Lines ?? new List<LineDto>()).Select(l => new WeeklyReportLine(
                    l.Text ?? string.Empty,
                    Enum.TryParse<WeeklyReportLink>(l.Link, out var link) && Enum.IsDefined(link) ? link : WeeklyReportLink.None)).ToList())
            {
                Problem = s.Problem,
            }).ToList())).ToList();
    }

    private sealed class FileDto
    {
        public int Version { get; set; }

        public List<ReportDto>? Reports { get; set; }
    }

    private sealed class ReportDto
    {
        public DateTime From { get; set; }

        public DateTime To { get; set; }

        public bool Scheduled { get; set; }

        public List<SectionDto>? Sections { get; set; }
    }

    private sealed class SectionDto
    {
        public string? Id { get; set; }

        public string? Title { get; set; }

        public string? Problem { get; set; }

        public List<LineDto>? Lines { get; set; }
    }

    private sealed class LineDto
    {
        public string? Text { get; set; }

        public string? Link { get; set; }
    }

    /// <summary>Safe to call more than once (registered as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
    }
}
