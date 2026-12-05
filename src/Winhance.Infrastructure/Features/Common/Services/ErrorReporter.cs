using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>An error the app survived, as shown in the notice under the page (plan B11).</summary>
/// <param name="Message">What failed, in one line.</param>
/// <param name="Count">How many errors were reported since the notice was last dismissed.</param>
/// <param name="Crash">The app closed unexpectedly last time (found at start).</param>
public sealed record ErrorNotice(string Message, int Count, bool Crash);

/// <summary>
/// 2.0 (plan B11): unhandled errors in one place. Each is logged and kept (the last 20); one notice under the page
/// says what failed and that the app kept running, with Save report and Dismiss (no window pops up). Save report
/// writes a zip of the app's own logs, the errors and system facts, never the contents of the user's files. A crash
/// that ends the process (a native engine fault cannot be caught) is found at the next start through a marker that
/// only a normal exit removes.
/// </summary>
public sealed class ErrorReporter
{
    private const int Kept = 20;
    private static readonly Lazy<ErrorReporter> SharedInstance = new(() => new ErrorReporter());
    private readonly object _gate = new();
    private readonly List<(DateTime When, string Source, Exception Error)> _errors = new();
    private readonly string _dataDir;
    private readonly string _logDir;
    private int _sinceDismiss;
    private ErrorNotice? _notice;

    public ErrorReporter(string? dataDir = null, string? logDir = null)
    {
        _dataDir = dataDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance");
        _logDir = logDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Winhance", "Logs");
    }

    /// <summary>Gets the app's reporter (the exception handlers start before the service container).</summary>
    public static ErrorReporter Shared => SharedInstance.Value;

    /// <summary>Raised when the notice changes (shown, counted up, dismissed). May come from any thread.</summary>
    public event EventHandler? Changed;

    public ErrorNotice? Notice
    {
        get
        {
            lock (_gate)
            {
                return _notice;
            }
        }
    }

    public IReadOnlyList<(DateTime When, string Source, Exception Error)> Errors
    {
        get
        {
            lock (_gate)
            {
                return _errors.ToList();
            }
        }
    }

    private string Marker => Path.Combine(_dataDir, "running.marker");

    /// <summary>Gets where Save report writes its zip files.</summary>
    public string ReportDir => Path.Combine(_dataDir, "Reports");

    /// <summary>Records an error the app survived and shows (or counts up) the notice.</summary>
    public void Report(Exception error, string source)
    {
        ArgumentNullException.ThrowIfNull(error);
        lock (_gate)
        {
            _errors.Add((DateTime.Now, source, error));
            if (_errors.Count > Kept)
            {
                _errors.RemoveAt(0);
            }

            _sinceDismiss++;
            _notice = new ErrorNotice($"{Describe(error)} ({source})", _sinceDismiss, _notice?.Crash ?? false);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Dismiss()
    {
        lock (_gate)
        {
            _notice = null;
            _sinceDismiss = 0;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Called at start: when the marker of the last run is still there, that run did not end normally and a notice
    /// says so. Then marks this run.
    /// </summary>
    public bool CheckLastRun()
    {
        var crashed = File.Exists(Marker);
        if (crashed)
        {
            lock (_gate)
            {
                _notice = new ErrorNotice("Winhance closed unexpectedly last time", 1, Crash: true);
                _sinceDismiss = 1;
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }

        try
        {
            Directory.CreateDirectory(_dataDir);
            File.WriteAllText(Marker, $"{Environment.ProcessId} {DateTime.Now:O}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without the marker the next start cannot tell; nothing else depends on it.
        }

        return crashed;
    }

    /// <summary>Called on a normal exit.</summary>
    public void MarkCleanExit()
    {
        try
        {
            File.Delete(Marker);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    /// <summary>
    /// Writes a zip with report.txt (version, Windows, the errors with their stacks) and the app's newest log files.
    /// No file the user owns is read. Returns the zip's path.
    /// </summary>
    public string SaveReport()
    {
        Directory.CreateDirectory(ReportDir);
        var zip = Path.Combine(ReportDir, $"winhance-report-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        using var archive = ZipFile.Open(zip, ZipArchiveMode.Create);
        var entry = archive.CreateEntry("report.txt");
        using (var w = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
        {
            w.Write(ReportText());
        }

        foreach (var log in NewestLogs(3))
        {
            try
            {
                using var source = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var target = archive.CreateEntry("logs/" + Path.GetFileName(log)).Open();
                source.CopyTo(target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // a log that cannot be read is left out
            }
        }

        return zip;
    }

    internal string ReportText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("Winhance-FS error report (no file contents are included)");
        sb.AppendLine($"Created: {DateTime.Now:O}");
        sb.AppendLine($"Version: {typeof(ErrorReporter).Assembly.GetName().Version}");
        sb.AppendLine($"Windows: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($".NET: {RuntimeInformation.FrameworkDescription}");
        var notice = Notice;
        if (notice?.Crash == true)
        {
            sb.AppendLine("The previous run closed unexpectedly.");
        }

        var errors = Errors;
        sb.AppendLine($"Errors this run: {errors.Count}");
        foreach (var (when, source, error) in errors)
        {
            sb.AppendLine();
            sb.AppendLine($"[{when:O}] {source}");
            sb.AppendLine(error.ToString());
        }

        return sb.ToString();
    }

    private IEnumerable<string> NewestLogs(int count)
    {
        try
        {
            return Directory.Exists(_logDir)
                ? new DirectoryInfo(_logDir).GetFiles("*.log").Concat(new DirectoryInfo(_logDir).GetFiles("*.txt"))
                    .OrderByDescending(f => f.LastWriteTimeUtc).Take(count).Select(f => f.FullName).ToList()
                : Enumerable.Empty<string>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Enumerable.Empty<string>();
        }
    }

    /// <summary>The error in one plain line: its message, or its kind when it has none.</summary>
    internal static string Describe(Exception error)
    {
        var e = error is AggregateException { InnerExceptions.Count: 1 } a ? a.InnerExceptions[0] : error;
        var message = e.Message.ReplaceLineEndings(" ").Trim();
        if (message.Length > 160)
        {
            message = message[..157] + "...";
        }

        return string.IsNullOrEmpty(message) ? e.GetType().Name : message;
    }
}
