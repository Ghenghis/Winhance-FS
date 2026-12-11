using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.AdvancedTools.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="TripwireService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the window is shown before watching starts.</param>
/// <param name="Settle">A changed file is read this long after its last change (a write in progress settles).</param>
/// <param name="Poll">How often changed files are looked at.</param>
public sealed record TripwireTimings(TimeSpan StartDelay, TimeSpan Settle, TimeSpan Poll)
{
    /// <summary>10 s after start; a file is read a quarter second after its last change.</summary>
    public static TripwireTimings Default { get; } = new(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));
}

/// <summary>What the watcher saw happen to a file.</summary>
internal enum TripwireChangeKind
{
    Created,
    Changed,
    Renamed,
    Deleted,
}

/// <summary>One change seen in a watched folder.</summary>
internal sealed record TripwireChange(TripwireChangeKind Kind, string Path, string? OldPath = null);

/// <summary>
/// Ransomware tripwire (plan Z13, D12). Watches Documents, Pictures, Desktop and Downloads (with subfolders) with
/// <see cref="FileSystemWatcher"/>: it sees a change the moment it happens, while the writer may still hold the file
/// (which attribution needs), and works without the file-name index. When the watcher's buffer overflows (thousands of
/// changes at once) the live index's Activity log fills the gap when it is running, otherwise the folders are walked
/// for files changed within the window. Each changed document is read once it settles (the first 4 KB): when its
/// format promises text or a known header and it now holds random-looking bytes with no known header, it counts;
/// a document renamed to an unknown extension counts too. Twenty distinct files within a minute (see
/// <see cref="TripwireThresholds"/>) raise one alarm: a notice naming the folder, the count and the program, and the
/// list in Forensics with "End this program", which only the user can press. Reading, copying, and normal saves never
/// count (zip, jpg and Office files keep their headers). Silent: no window, no question.
/// <c>WINHANCE_TRIPWIRE=0</c> turns it off.
/// </summary>
public sealed class TripwireService : IRansomwareTripwire, IHostedService, IDisposable
{
    /// <summary>At most this many changed files wait to be read at once (a flood beyond it is looked up by a walk).</summary>
    public const int MaxPending = 5000;

    /// <summary>At most this many files are asked of the Restart Manager per alarm.</summary>
    public const int MaxHolderLookups = 40;

    /// <summary>A file that cannot be read (held exclusively) is tried this many times.</summary>
    public const int MaxReadAttempts = 4;

    /// <summary>A folder walk after a watcher overflow stops after this many files.</summary>
    public const int MaxWalk = 20_000;

    /// <summary>Work nobody watched: the notice bar shows it even when Winhance is in front.</summary>
    internal static readonly TimeSpan NoticeElapsed = TimeSpan.FromMinutes(1);

    private static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini", "thumbs.db", ".ds_store",
    };

    private readonly INoticeService? _notices;
    private readonly ILogService? _log;
    private readonly IBackgroundWork? _work;
    private readonly INexusIndexerService? _index;
    private readonly ITripwireWriters _writers;
    private readonly Func<int, long, CancellationToken, Task<(bool Ok, string Message)>>? _end;
    private readonly Func<int, bool> _windowsProtected;
    private readonly TripwireThresholds _t;
    private readonly TripwireTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly bool _enabled;
    private readonly object _gate = new();
    private readonly Dictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _created = new(StringComparer.OrdinalIgnoreCase);
    private readonly TripwireWindow _window;
    private readonly List<Incident> _incidents = new();
    private readonly Dictionary<(int, long), (TripwireProgram Program, int Files)> _holders = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly CancellationTokenSource _stop = new();
    private IReadOnlyList<WriterCount>? _ioBefore;
    private int _holderLookups;
    private int _overflow;
    private int _nextId;
    private Task? _loop;
    private int _disposed;
    private bool _watching;

    /// <param name="notices">Where the alarm's notice goes.</param>
    /// <param name="log">The app log.</param>
    /// <param name="memory">Ends a program when the user presses "End this program" (its own guards apply too).</param>
    /// <param name="index">The live index, whose Activity log fills the gap after a watcher overflow.</param>
    /// <param name="folders">The folders to watch; the user's Documents, Pictures, Desktop and Downloads when null.</param>
    /// <param name="logFile">The tripwire's own record of alarms and ends; <see cref="DefaultLogFile"/> when null.</param>
    /// <param name="enabled">Whether <see cref="StartAsync"/> starts watching; <see cref="Enabled"/> when null.</param>
    public TripwireService(
        INoticeService? notices = null,
        ILogService? log = null,
        IMemoryCleanerService? memory = null,
        INexusIndexerService? index = null,
        IReadOnlyList<string>? folders = null,
        string? logFile = null,
        TripwireThresholds? thresholds = null,
        TripwireTimings? timings = null,
        IBackgroundWork? work = null,
        Func<DateTime>? clock = null,
        bool? enabled = null)
        : this(notices, log, index, folders, logFile, thresholds, timings, work, clock, enabled, null, EnderFor(memory), null)
    {
    }

    internal TripwireService(
        INoticeService? notices,
        ILogService? log,
        INexusIndexerService? index,
        IReadOnlyList<string>? folders,
        string? logFile,
        TripwireThresholds? thresholds,
        TripwireTimings? timings,
        IBackgroundWork? work,
        Func<DateTime>? clock,
        bool? enabled,
        ITripwireWriters? writers,
        Func<int, long, CancellationToken, Task<(bool Ok, string Message)>>? end,
        Func<int, bool>? windowsProtected)
    {
        _notices = notices;
        _log = log;
        _index = index;
        _work = work;
        _t = thresholds ?? TripwireThresholds.Default;
        _timings = timings ?? TripwireTimings.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
        _enabled = enabled ?? Enabled;
        _writers = writers ?? new TripwireWriters();
        _end = end;
        _windowsProtected = windowsProtected ?? MemoryCleanerService.IsWindowsProtected;
        _window = new TripwireWindow(_t);
        Folders = folders ?? DefaultFolders();
        LogFile = logFile ?? DefaultLogFile;
    }

    /// <inheritdoc/>
    public event EventHandler? Changed;

    /// <summary>Gets a value indicating whether the tripwire runs (<c>WINHANCE_TRIPWIRE=0</c> turns it off).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_TRIPWIRE") is not "0";

    /// <summary>Gets the default record of alarms: <c>WINHANCE_TRIPWIRE_LOG</c>, or tripwire.log under %LOCALAPPDATA%\Winhance.</summary>
    public static string DefaultLogFile =>
        Environment.GetEnvironmentVariable("WINHANCE_TRIPWIRE_LOG") is { Length: > 0 } custom
            ? custom
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "tripwire.log");

    /// <inheritdoc/>
    public IReadOnlyList<string> Folders { get; }

    /// <summary>Gets the tripwire's record of alarms and ends.</summary>
    public string LogFile { get; }

    /// <inheritdoc/>
    public bool IsWatching => Volatile.Read(ref _watching);

    /// <summary>Gets how many changed files wait to be read (tests).</summary>
    internal int PendingCount
    {
        get
        {
            lock (_gate)
            {
                return _pending.Count;
            }
        }
    }

    /// <inheritdoc/>
    public IReadOnlyList<TripwireIncident> GetIncidents()
    {
        lock (_gate)
        {
            return _incidents.Where(i => !i.Dismissed).OrderByDescending(i => i.Id).Select(i => i.Snapshot()).ToList();
        }
    }

    /// <inheritdoc/>
    public void Dismiss(int incidentId)
    {
        lock (_gate)
        {
            var incident = _incidents.FirstOrDefault(i => i.Id == incidentId);
            if (incident == null || incident.Dismissed)
            {
                return;
            }

            incident.Dismissed = true;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <inheritdoc/>
    public string? CannotEnd(int incidentId)
    {
        TripwireProgram? program;
        TripwireEndResult? ended;
        lock (_gate)
        {
            var incident = _incidents.FirstOrDefault(i => i.Id == incidentId);
            if (incident == null)
            {
                return "this alarm is gone";
            }

            (program, ended) = (incident.Program, incident.Ended);
        }

        if (program == null)
        {
            return "the program was not found; look for an unknown program in Memory Cleaner or Task Manager";
        }

        if (ended?.Ended == true)
        {
            return "it was ended";
        }

        return _end == null ? "ending programs is not available" : CannotEndReason(program.Name, program.ProcessId, _windowsProtected);
    }

    /// <summary>Why a program may not be ended from an alarm, or null when it may: never Winhance, the kernel, or a
    /// protected or essential part of Windows (the Memory Cleaner's guard list).</summary>
    internal static string? CannotEndReason(string name, int processId, Func<int, bool> windowsProtected)
    {
        if (processId == Environment.ProcessId || name.StartsWith("Winhance", StringComparison.OrdinalIgnoreCase))
        {
            return "it is Winhance";
        }

        if (processId <= 4)
        {
            return "it is Windows itself";
        }

        if (TripwireWriters.Observers.Contains(name))
        {
            return "it is a part of Windows or a program that only reads files (search, anti-malware, cloud sync)";
        }

        return MemoryCleanerService.ProtectedReason(name, false, windowsProtected(processId));
    }

    /// <inheritdoc/>
    public async Task<TripwireEndResult> EndProgramAsync(int incidentId, CancellationToken cancellationToken = default)
    {
        Incident? incident;
        lock (_gate)
        {
            incident = _incidents.FirstOrDefault(i => i.Id == incidentId);
        }

        if (CannotEnd(incidentId) is { } why)
        {
            var refused = new TripwireEndResult(false, $"Not ended: {why}.", _clock());
            if (incident?.Program is { } p)
            {
                Record($"END REFUSED alarm #{incidentId}: {p.Name} (process {p.ProcessId}): {why}");
            }

            return refused;
        }

        var program = incident!.Program!;
        // The record of what is about to happen is written first; a failed write is reported, but never stops the
        // user from ending a program that is scrambling files.
        var recorded = Record($"ENDING alarm #{incidentId}: {program.Name} (process {program.ProcessId}, {program.Path ?? "path unknown"}), pressed by the user");
        (bool Ok, string Message) outcome;
        try
        {
            outcome = await _end!(program.ProcessId, program.StartTime, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            outcome = (false, ex.Message);
        }

        var message = outcome.Ok ? $"{program.Name}: {outcome.Message}." : $"{program.Name} was not ended: {outcome.Message}.";
        if (!recorded)
        {
            message += $" The tripwire log could not be written ({LogFile}).";
        }

        var result = new TripwireEndResult(outcome.Ok, message, _clock());
        Record($"END {(outcome.Ok ? "DONE" : "FAILED")} alarm #{incidentId}: {program.Name} (process {program.ProcessId}): {outcome.Message}");
        _log?.Log(outcome.Ok ? LogLevel.Info : LogLevel.Warning, $"Ransomware tripwire: the user ended {program.Name} (process {program.ProcessId}): {outcome.Message}");
        lock (_gate)
        {
            incident.Ended = result;
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return result;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_enabled && _loop == null)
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

    /// <summary>Office lock files, folder settings files and the like are never looked at.</summary>
    internal static bool Ignored(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        var name = System.IO.Path.GetFileName(path);
        return name.Length == 0 || name.StartsWith("~$", StringComparison.Ordinal) || IgnoredNames.Contains(name)
            || path.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A change seen in a watched folder: it waits to settle, then is read once.</summary>
    internal void Observe(TripwireChange change)
    {
        if (Ignored(change.Path))
        {
            return;
        }

        var now = _clock();
        lock (_gate)
        {
            switch (change.Kind)
            {
                case TripwireChangeKind.Deleted:
                    _pending.Remove(change.Path);
                    _created.Remove(change.Path);
                    return;
                case TripwireChangeKind.Created:
                    if (_created.Count >= MaxPending)
                    {
                        ForgetOldCreated(now);
                    }

                    _created[change.Path] = now;
                    break;
            }

            if (_pending.TryGetValue(change.Path, out var p))
            {
                p.LastEvent = now;
                p.Kind = Merge(p.Kind, change.Kind);
                p.OldPath ??= change.OldPath;
            }
            else if (_pending.Count < MaxPending)
            {
                _pending[change.Path] = new Pending { Kind = change.Kind, OldPath = change.OldPath, LastEvent = now };
            }
            else
            {
                _overflow = 1; // looked up by a walk on the next poll
            }
        }
    }

    /// <summary>A rename wins over a write (it carries the old name); a creation over a later write (it is a new file).</summary>
    private static TripwireChangeKind Merge(TripwireChangeKind before, TripwireChangeKind now) =>
        before == TripwireChangeKind.Renamed || now == TripwireChangeKind.Renamed ? TripwireChangeKind.Renamed
        : before == TripwireChangeKind.Created || now == TripwireChangeKind.Created ? TripwireChangeKind.Created
        : now;

    /// <summary>Reads every changed file that has settled, counts the ones that look scrambled, and raises or extends
    /// an alarm.</summary>
    internal async Task PollOnceAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _overflow, 0) == 1)
        {
            await CatchUpAsync(ct).ConfigureAwait(false);
        }

        var now = _clock();
        List<(string Path, Pending P)> due;
        lock (_gate)
        {
            due = _pending.Where(p => now - p.Value.LastEvent >= _timings.Settle).Select(p => (p.Key, p.Value)).ToList();
            foreach (var (path, _) in due)
            {
                _pending.Remove(path);
            }

            ForgetOldCreated(now);
        }

        foreach (var (path, p) in due)
        {
            ct.ThrowIfCancellationRequested();
            var hit = Examine(new TripwireChange(p.Kind, path, p.OldPath), out var unreadable);
            if (unreadable && p.Attempts + 1 < MaxReadAttempts)
            {
                lock (_gate)
                {
                    if (!_pending.ContainsKey(path))
                    {
                        _pending[path] = new Pending { Kind = p.Kind, OldPath = p.OldPath, LastEvent = _clock(), Attempts = p.Attempts + 1 };
                    }
                }

                continue;
            }

            if (hit != null)
            {
                Count(hit);
            }
        }
    }

    /// <summary>
    /// Whether a changed file counts. A write to an existing document counts when its contents now look scrambled
    /// (see <see cref="TripwireFormats.LooksScrambled"/>); a new file only when it is a document with an unknown
    /// extension added (<c>report.docx.locked</c>) and scrambled contents; a rename of a document to an unknown
    /// extension counts by itself. <paramref name="unreadable"/> is set when the file could not be read now.
    /// </summary>
    internal TripwireHit? Examine(TripwireChange change, out bool unreadable)
    {
        unreadable = false;
        var path = change.Path;
        string key = path;
        string? expected = null;
        string? renamedTo = null;
        string? oldPath = null;
        var appended = TripwireFormats.AppendedOriginal(path);
        switch (change.Kind)
        {
            case TripwireChangeKind.Changed:
                bool isNew;
                lock (_gate)
                {
                    isNew = _created.ContainsKey(path);
                }

                if (appended != null)
                {
                    (key, expected, oldPath) = (appended, TripwireFormats.ExtensionOf(appended), appended);
                }
                else if (!isNew)
                {
                    expected = TripwireFormats.ExtensionOf(path);
                }

                break;
            case TripwireChangeKind.Created:
                if (appended != null)
                {
                    (key, expected, oldPath) = (appended, TripwireFormats.ExtensionOf(appended), appended);
                }

                break;
            case TripwireChangeKind.Renamed:
                var oldExt = TripwireFormats.ExtensionOf(change.OldPath ?? string.Empty);
                var newExt = TripwireFormats.ExtensionOf(path);
                oldPath = change.OldPath;
                if (TripwireFormats.HasExpectation(oldExt))
                {
                    key = change.OldPath!;
                    expected = oldExt;
                    if (!TripwireFormats.IsKnownExtension(newExt) && !string.Equals(oldExt, newExt, StringComparison.OrdinalIgnoreCase))
                    {
                        renamedTo = newExt.ToLowerInvariant();
                    }
                }
                else if (TripwireFormats.HasExpectation(newExt))
                {
                    expected = newExt; // a scrambled copy put in place of the document (as a safe save does)
                }
                else if (appended != null)
                {
                    (key, expected) = (appended, TripwireFormats.ExtensionOf(appended));
                }

                break;
            default:
                return null;
        }

        if (expected == null && renamedTo == null)
        {
            return null;
        }

        var sample = ReadSample(path, out var size, out unreadable);
        if (sample == null && renamedTo == null)
        {
            return null;
        }

        var entropy = -1d;
        var scrambled = sample != null && expected != null && TripwireFormats.LooksScrambled(expected, sample, out entropy);
        if (!scrambled && renamedTo == null)
        {
            return null;
        }

        unreadable = false;
        var reason = scrambled
            ? renamedTo != null ? $"renamed to {renamedTo}; contents now look random" : "contents now look random"
            : $"renamed to {renamedTo}";
        var oldShown = oldPath != null && !string.Equals(oldPath, path, StringComparison.OrdinalIgnoreCase) ? oldPath : null;
        return new TripwireHit(key, new TripwireFile(path, oldShown, _clock(), Math.Round(entropy, 2), size, reason), scrambled, renamedTo);
    }

    /// <summary>The first few KB of a file, or null (gone, a folder, online-only, a system file, unreadable).</summary>
    private static byte[]? ReadSample(string path, out long size, out bool unreadable)
    {
        size = 0;
        unreadable = false;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & (FileAttributes.System | FileAttributes.Directory)) != 0 || ExactPath.IsOnlineOnly(info.Attributes))
            {
                return null;
            }

            size = info.Length;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            var buffer = new byte[(int)Math.Min(TripwireFormats.SampleBytes, Math.Max(0, size))];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = stream.Read(buffer, read, buffer.Length - read);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }

            return read == buffer.Length ? buffer : buffer[..read];
        }
        catch (IOException)
        {
            unreadable = true; // held exclusively while it is written: tried again shortly
            return null;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Counts a file; raises an alarm when the window has enough, or adds it to the open alarm.</summary>
    internal void Count(TripwireHit hit)
    {
        var now = _clock();
        bool firstInWindow;
        lock (_gate)
        {
            _window.Expire(now);
            firstInWindow = _window.Hits.Count == 0 && Open(now) == null;
            if (firstInWindow)
            {
                _holders.Clear();
                _holderLookups = 0;
            }
        }

        if (firstInWindow)
        {
            // What every program had written when the burst began: the writer stands out at the alarm.
            var before = _writers.WriteCounters();
            lock (_gate)
            {
                _ioBefore = before;
            }
        }

        Attribute(hit.File.Path);
        Incident? raised = null;
        var grew = false;
        string? found = null;
        lock (_gate)
        {
            var open = Open(now);
            if (open != null)
            {
                grew = open.Add(hit, now);
                if (open.Program == null && BestHolder() is { } program)
                {
                    open.Program = program;
                    grew = true;
                    found = $"ALARM #{open.Id}: the program is {Describe(program)}";
                }
            }
            else
            {
                _window.Add(hit);
                if (_window.Evaluate(now) is { } trigger)
                {
                    raised = new Incident(++_nextId, trigger.Trigger, trigger.Extension);
                    foreach (var h in trigger.Files)
                    {
                        raised.Add(h, now);
                    }

                    raised.Folder = CommonFolder(trigger.Files.Select(h => h.File.Path));
                    _incidents.Add(raised);
                    _window.Clear();
                }
            }
        }

        if (raised != null)
        {
            var program = BestHolderLocked() ?? WriterSinceBurst(raised);
            lock (_gate)
            {
                raised.Program ??= program;
            }

            Alarm(raised);
        }
        else if (grew)
        {
            if (found != null)
            {
                Record(found);
                _log?.Log(LogLevel.Warning, "Ransomware tripwire: " + found);
            }

            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Attribute(string path)
    {
        lock (_gate)
        {
            if (_holderLookups >= MaxHolderLookups || Open(_clock())?.Program != null)
            {
                return;
            }

            _holderLookups++;
        }

        foreach (var p in _writers.Holders(path))
        {
            if (!TripwireWriters.CanBeWriter(p.ProcessId, p.Name))
            {
                continue;
            }

            lock (_gate)
            {
                var k = (p.ProcessId, p.StartTime);
                _holders[k] = (p, _holders.TryGetValue(k, out var seen) ? seen.Files + 1 : 1);
            }
        }
    }

    /// <summary>The program that held the most rewritten files open (caller holds the lock).</summary>
    private TripwireProgram? BestHolder() =>
        _holders.Count == 0 ? null : _holders.Values.OrderByDescending(h => h.Files).First().Program;

    private TripwireProgram? BestHolderLocked()
    {
        lock (_gate)
        {
            return BestHolder();
        }
    }

    /// <summary>The program that wrote by far the most since the burst began, or null.</summary>
    private TripwireProgram? WriterSinceBurst(Incident incident)
    {
        IReadOnlyList<WriterCount>? before;
        long bytes;
        lock (_gate)
        {
            before = _ioBefore;
            bytes = incident.FileCount * (long)TripwireFormats.MinSampleBytes;
        }

        var after = before == null ? null : _writers.WriteCounters();
        if (before == null || after == null || TripwireWriters.TopWriter(before, after, (ulong)bytes) is not { } top)
        {
            return null;
        }

        return new TripwireProgram(top.ProcessId, top.StartTime, top.Name, _writers.PathOf(top.ProcessId), TripwireAttribution.MostWrites);
    }

    private void Alarm(Incident incident)
    {
        TripwireIncident shown;
        lock (_gate)
        {
            shown = incident.Snapshot();
        }

        var what = shown.Trigger == TripwireTrigger.MassRename
            ? $"renamed to {shown.NewExtension}"
            : "rewritten with random-looking contents";
        var by = shown.Program == null ? "an unknown program" : Describe(shown.Program);
        Record($"ALARM #{shown.Id}: {shown.FileCount} files in {shown.Folder} {what} within {_t.Window.TotalSeconds:0} s, by {by}");
        _log?.Log(LogLevel.Warning, $"Ransomware tripwire: {shown.FileCount} files in {shown.Folder} {what} within {_t.Window.TotalSeconds:0} s, by {by}");
        Changed?.Invoke(this, EventArgs.Empty);
        _notices?.Post(new Notice(NoticeKind.MassRewrite, "Files rewritten like ransomware", NoticeText(shown), NoticeElapsed)
        {
            OpenPath = shown.Folder,
        });
    }

    /// <summary>"25 files in C:\Users\me\Documents were rewritten with random-looking contents within a minute by evil.exe. ..."</summary>
    internal static string NoticeText(TripwireIncident incident)
    {
        var what = incident.Trigger == TripwireTrigger.MassRename
            ? $"were renamed to {incident.NewExtension}"
            : "were rewritten with random-looking contents";
        var by = incident.Program == null
            ? "by a program that could not be found"
            : incident.Program.How == TripwireAttribution.MostWrites ? $"probably by {incident.Program.Name}" : $"by {incident.Program.Name}";
        return $"{incident.FileCount} files in {incident.Folder} {what} within a minute, {by}. Ransomware does this. "
            + "See File Manager > Forensics > Tripwire to end the program.";
    }

    private static string Describe(TripwireProgram p) =>
        $"{p.Name} (process {p.ProcessId}{(p.How == TripwireAttribution.MostWrites ? ", wrote the most" : ", had the files open")})";

    /// <summary>The open alarm (a file counted within <see cref="TripwireThresholds.IncidentQuiet"/>), or null. Caller holds the lock.</summary>
    private Incident? Open(DateTime now) =>
        _incidents.LastOrDefault() is { } last && now - last.LastUtc <= _t.IncidentQuiet ? last : null;

    /// <summary>The deepest folder holding all the files.</summary>
    internal static string CommonFolder(IEnumerable<string> paths)
    {
        string[]? common = null;
        foreach (var path in paths)
        {
            var parts = (System.IO.Path.GetDirectoryName(path) ?? path).Split('\\');
            if (common == null)
            {
                common = parts;
                continue;
            }

            var n = 0;
            while (n < common.Length && n < parts.Length && string.Equals(common[n], parts[n], StringComparison.OrdinalIgnoreCase))
            {
                n++;
            }

            common = common[..n];
        }

        if (common == null || common.Length == 0)
        {
            return string.Empty;
        }

        var folder = string.Join('\\', common);
        return folder.EndsWith(':') ? folder + "\\" : folder;
    }

    /// <summary>Appends a line to the tripwire's record. False when it could not be written (also logged).</summary>
    private bool Record(string line)
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogFile)!);
            File.AppendAllText(LogFile, $"{_clock().ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}  {line}{Environment.NewLine}");
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            _log?.Log(LogLevel.Warning, $"Ransomware tripwire could not write its record {LogFile}: {ex.Message}");
            return false;
        }
    }

    private void ForgetOldCreated(DateTime now)
    {
        foreach (var key in _created.Where(c => now - c.Value > _t.Window).Select(c => c.Key).ToList())
        {
            _created.Remove(key);
        }
    }

    /// <summary>
    /// After a watcher overflow: the changes it lost are taken from the live index's Activity log when it is running,
    /// otherwise from a walk of the folders for files written within the window.
    /// </summary>
    internal async Task CatchUpAsync(CancellationToken ct)
    {
        var since = _clock() - _t.Window;
        var fromActivity = false;
        try
        {
            if (_index != null && _index.GetLiveStatus().Running)
            {
                foreach (var folder in Folders)
                {
                    var report = await _index.GetActivityAsync(
                        new NexusActivityQuery
                        {
                            Since = since.ToLocalTime(),
                            Under = folder,
                            MyFilesOnly = false,
                            Kinds = new[] { NexusActivityKind.Modified, NexusActivityKind.Renamed, NexusActivityKind.Created },
                            Limit = MaxWalk,
                        },
                        ct).ConfigureAwait(false);
                    foreach (var e in report.Events.Where(e => !e.IsFolder))
                    {
                        Observe(e.Kind switch
                        {
                            NexusActivityKind.Renamed => new TripwireChange(TripwireChangeKind.Renamed, e.Path, e.OldPath),
                            NexusActivityKind.Created => new TripwireChange(TripwireChangeKind.Created, e.Path),
                            _ => new TripwireChange(TripwireChangeKind.Changed, e.Path),
                        });
                    }
                }

                fromActivity = true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
        {
            fromActivity = false;
        }

        if (fromActivity)
        {
            return;
        }

        var seen = 0;
        foreach (var folder in Folders)
        {
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                if (++seen > MaxWalk)
                {
                    return;
                }

                try
                {
                    if (File.GetLastWriteTimeUtc(file) >= since)
                    {
                        Observe(new TripwireChange(TripwireChangeKind.Changed, file));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // gone or unreadable
                }
            }
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await BackgroundWork.WhenAppShownAsync(_work, TimeSpan.FromMinutes(2), ct).ConfigureAwait(false);
            await Task.Delay(_timings.StartDelay, ct).ConfigureAwait(false);
            StartWatching();
            // Not paused by the status strip's Pause: reading a few KB of a changed file costs nothing, and a pause
            // must not open a gap ransomware could use.
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
                await PollOnceAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex)
        {
            _log?.Log(LogLevel.Warning, "Ransomware tripwire stopped", ex);
        }
        finally
        {
            StopWatching();
        }
    }

    /// <summary>Starts the watchers (tests call it directly).</summary>
    internal void StartWatching()
    {
        foreach (var folder in Folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                var w = new FileSystemWatcher(folder)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                w.Created += (_, e) => Observe(new TripwireChange(TripwireChangeKind.Created, e.FullPath));
                w.Changed += (_, e) => Observe(new TripwireChange(TripwireChangeKind.Changed, e.FullPath));
                w.Deleted += (_, e) => Observe(new TripwireChange(TripwireChangeKind.Deleted, e.FullPath));
                w.Renamed += (_, e) => Observe(new TripwireChange(TripwireChangeKind.Renamed, e.FullPath, e.OldFullPath));
                w.Error += (_, _) => Interlocked.Exchange(ref _overflow, 1); // too many changes at once: catch up
                w.EnableRaisingEvents = true;
                _watchers.Add(w);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                _log?.Log(LogLevel.Warning, $"Ransomware tripwire cannot watch {folder}: {ex.Message}");
            }
        }

        Volatile.Write(ref _watching, _watchers.Count > 0);
        _log?.Log(LogLevel.Info, $"Ransomware tripwire watches {string.Join(", ", Folders)}");
    }

    private void StopWatching()
    {
        foreach (var w in _watchers)
        {
            w.Dispose();
        }

        _watchers.Clear();
        Volatile.Write(ref _watching, false);
    }

    private static Func<int, long, CancellationToken, Task<(bool Ok, string Message)>>? EnderFor(IMemoryCleanerService? memory) =>
        memory == null
            ? null
            : async (pid, started, ct) =>
            {
                var r = await memory.EndProcessAsync(pid, false, started, ct).ConfigureAwait(false);
                return (r.Succeeded, r.Message);
            };

    /// <summary>The user's Documents, Pictures, Desktop and Downloads folders (wherever they were moved).</summary>
    private static IReadOnlyList<string> DefaultFolders()
    {
        var list = new List<string>();
        foreach (var f in new[] { Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures, Environment.SpecialFolder.DesktopDirectory })
        {
            var path = Environment.GetFolderPath(f);
            if (!string.IsNullOrEmpty(path))
            {
                list.Add(path);
            }
        }

        var downloads = KnownDownloadsFolder();
        if (string.IsNullOrEmpty(downloads) && Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) is { Length: > 0 } profile)
        {
            downloads = System.IO.Path.Combine(profile, "Downloads");
        }

        if (!string.IsNullOrEmpty(downloads))
        {
            list.Add(downloads);
        }

        // A folder inside another one (Pictures moved under Documents) is watched once, by its parent.
        return list.Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !list.Any(o => !string.Equals(o, f, StringComparison.OrdinalIgnoreCase) && f.StartsWith(o.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    private static string? KnownDownloadsFolder()
    {
        try
        {
            var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(ref downloads, 0, IntPtr.Zero, out var raw) != 0)
            {
                return null;
            }

            try
            {
                return Marshal.PtrToStringUni(raw);
            }
            finally
            {
                Marshal.FreeCoTaskMem(raw);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Safe to call more than once (registered as itself and as a hosted service).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        StopWatching();
        _stop.Dispose();
    }

    private sealed class Pending
    {
        public TripwireChangeKind Kind { get; set; }

        public string? OldPath { get; set; }

        public DateTime LastEvent { get; set; }

        public int Attempts { get; set; }
    }

    /// <summary>An alarm as it grows (guarded by the service's lock).</summary>
    private sealed class Incident
    {
        private readonly List<TripwireFile> _files = new();
        private readonly HashSet<string> _keys = new(StringComparer.OrdinalIgnoreCase);

        public Incident(int id, TripwireTrigger trigger, string? extension)
        {
            Id = id;
            Trigger = trigger;
            NewExtension = extension;
        }

        public int Id { get; }

        public TripwireTrigger Trigger { get; }

        public string? NewExtension { get; }

        public string Folder { get; set; } = string.Empty;

        public DateTime StartedUtc { get; private set; } = DateTime.MaxValue;

        public DateTime LastUtc { get; private set; }

        public int FileCount { get; private set; }

        public TripwireProgram? Program { get; set; }

        public TripwireEndResult? Ended { get; set; }

        public bool Dismissed { get; set; }

        /// <summary>Adds a file once (by the document it was); false when it was already counted.</summary>
        public bool Add(TripwireHit hit, DateTime now)
        {
            if (!_keys.Add(hit.Key))
            {
                return false;
            }

            FileCount++;
            if (_files.Count < IRansomwareTripwire.MaxFilesListed)
            {
                _files.Add(hit.File);
            }

            if (hit.File.TimeUtc < StartedUtc)
            {
                StartedUtc = hit.File.TimeUtc;
            }

            LastUtc = now;
            if (Folder.Length > 0 && !hit.File.Path.StartsWith(Folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
            {
                Folder = CommonFolder(new[] { Folder + "\\x", hit.File.Path });
            }

            return true;
        }

        public TripwireIncident Snapshot() =>
            new(Id, StartedUtc, LastUtc, Folder, Trigger, _files.ToList(), FileCount, Program, NewExtension, Ended);
    }
}
