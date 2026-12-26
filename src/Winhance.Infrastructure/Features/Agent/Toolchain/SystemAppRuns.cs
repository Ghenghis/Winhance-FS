using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using Winhance.Core.Features.Agent;

namespace Winhance.Infrastructure.Features.Agent.Toolchain;

/// <summary>Reads an app's open runs, and its crashes from Windows' error reports and the Application log.</summary>
public sealed class SystemAppRuns : IAppRunSource
{
    private const int MostRecords = 300;

    private readonly IReadOnlyList<string> _reports;
    private readonly bool _readLog;

    public SystemAppRuns()
        : this(new[] { Environment.SpecialFolder.CommonApplicationData, Environment.SpecialFolder.LocalApplicationData }.Select(f => Path.Combine(Environment.GetFolderPath(f), "Microsoft", "Windows", "WER")).ToList(), readLog: true)
    {
    }

    /// <param name="reports">The folders that hold ReportArchive and ReportQueue.</param>
    internal SystemAppRuns(IReadOnlyList<string> reports, bool readLog)
    {
        _reports = reports;
        _readLog = readLog;
    }

    public IReadOnlyList<AppRun> Running(string exe)
    {
        var found = new List<AppRun>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (process)
            {
                try
                {
                    if (string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(new AppRun(process.StartTime.ToUniversalTime(), process.MainWindowHandle != IntPtr.Zero));
                    }
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or NotSupportedException)
                {
                    // It ended, or Windows does not let us see which file it is.
                }
            }
        }

        return found;
    }

    public IReadOnlyList<AppCrash>? Crashes(string exe, DateTime sinceUtc)
    {
        var fromLog = _readLog ? Log(exe, sinceUtc) : null;
        var fromReports = Reports(exe, sinceUtc);
        if (fromLog == null && fromReports == null)
        {
            return null;
        }

        // One crash is usually in both places, a few seconds apart.
        var found = new List<AppCrash>();
        foreach (var crash in (fromLog ?? new()).Concat(fromReports ?? new()).OrderBy(c => c.TimeUtc))
        {
            if (!found.Exists(c => c.Kind == crash.Kind && crash.TimeUtc - c.TimeUtc < TimeSpan.FromSeconds(30)))
            {
                found.Add(crash);
            }
        }

        return found;
    }

    /// <summary>Events 1000 (crash) and 1002 (hang) of the Application log; null when it cannot be read.</summary>
    private static List<AppCrash>? Log(string exe, DateTime sinceUtc)
    {
        var found = new List<AppCrash>();
        try
        {
            var since = sinceUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            var query = new EventLogQuery("Application", PathType.LogName, $"*[System[Provider[@Name='Application Error' or @Name='Application Hang'] and (EventID=1000 or EventID=1002) and TimeCreated[@SystemTime>='{since}']]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            for (var i = 0; i < MostRecords && reader.ReadEvent() is { } record; i++)
            {
                using (record)
                {
                    var values = record.Properties.Select(p => p.Value?.ToString() ?? string.Empty).ToList();
                    if (Crash(record.Id, values, exe, (record.TimeCreated ?? DateTime.MinValue).ToUniversalTime()) is { } crash)
                    {
                        found.Add(crash);
                    }
                }
            }

            return found;
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>One event as a crash of this program; null when it is about another one.</summary>
    internal static AppCrash? Crash(int id, IReadOnlyList<string> values, string exe, DateTime timeUtc)
    {
        var name = values.ElementAtOrDefault(0) ?? string.Empty;
        var path = values.ElementAtOrDefault(id == 1000 ? 10 : 5) ?? string.Empty;
        return !Is(exe, name, path) ? null
            : id == 1000 ? new AppCrash(timeUtc, "crash", Path.GetFileName(values.ElementAtOrDefault(3) ?? string.Empty), values.ElementAtOrDefault(6) ?? string.Empty)
            : new AppCrash(timeUtc, "hang", string.Empty, string.Empty);
    }

    /// <summary>Windows' own error reports; null when none of the folders can be read.</summary>
    private List<AppCrash>? Reports(string exe, DateTime sinceUtc)
    {
        List<AppCrash>? found = null;
        foreach (var folder in _reports.SelectMany(r => new[] { Path.Combine(r, "ReportArchive"), Path.Combine(r, "ReportQueue") }))
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                var reports = new DirectoryInfo(folder).GetDirectories().Where(d => d.LastWriteTimeUtc >= sinceUtc).OrderByDescending(d => d.LastWriteTimeUtc).Take(MostRecords).ToList();
                found ??= new List<AppCrash>();
                found.AddRange(reports.Select(r => Report(ProjectFiles.Text(Path.Combine(r.FullName, "Report.wer"), 256 * 1024), exe)).OfType<AppCrash>().Where(c => c.TimeUtc >= sinceUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // This folder is for administrators; the other places still count.
            }
        }

        return found;
    }

    /// <summary>One Report.wer as a crash of this program; null when it is about another one.</summary>
    internal static AppCrash? Report(string? text, string exe)
    {
        var facts = (text ?? string.Empty).Split('\n').Select(l => l.Trim().Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.OrdinalIgnoreCase);
        var signature = Enumerable.Range(0, 12).Select(i => (Name: facts.GetValueOrDefault($"Sig[{i}].Name", string.Empty), Value: facts.GetValueOrDefault($"Sig[{i}].Value", string.Empty))).ToList();
        string Sig(string name) => signature.FirstOrDefault(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value ?? string.Empty;
        var kind = facts.GetValueOrDefault("EventType", string.Empty);
        var isHang = kind.StartsWith("AppHang", StringComparison.OrdinalIgnoreCase);
        var isCrash = kind is "APPCRASH" or "BEX" or "BEX64" or "InPageError" or "MoAppCrash" || kind.StartsWith("CLR20", StringComparison.Ordinal);
        return (!isHang && !isCrash) || !Is(exe, signature[0].Value ?? string.Empty, facts.GetValueOrDefault("AppPath", string.Empty))
            || !long.TryParse(facts.GetValueOrDefault("EventTime"), NumberStyles.None, CultureInfo.InvariantCulture, out var time) || time > DateTime.MaxValue.ToFileTimeUtc()
            ? null
            : new AppCrash(DateTime.FromFileTimeUtc(time), isHang ? "hang" : "crash", Path.GetFileName(Sig("Fault Module Name")), Sig("Exception Code"));
    }

    /// <summary>Whether a record is about this very file. One without a path counts by its name.</summary>
    private static bool Is(string exe, string name, string path) =>
        path.Length > 0 ? path.Equals(exe, StringComparison.OrdinalIgnoreCase) : Path.GetFileName(name).Equals(Path.GetFileName(exe), StringComparison.OrdinalIgnoreCase);
}
