using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.FileManager.Services;

/// <summary>Timings of <see cref="FolderRulesService"/>; tests use short ones.</summary>
/// <param name="StartDelay">Wait after the app is shown before the first look.</param>
/// <param name="Poll">How often the watched folders are looked at.</param>
/// <param name="Settle">How long ago a file must have been last written before a rule touches it.</param>
public sealed record FolderRulesTimings(TimeSpan StartDelay, TimeSpan Poll, TimeSpan Settle)
{
    /// <summary>A minute after start, a look every 30 s, files unchanged for 10 s.</summary>
    public static FolderRulesTimings Default { get; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
}

/// <summary>
/// Watch-folder rules (plan D9; see <see cref="IFolderRulesService"/>), built like Downloads tidy (Z9): a quiet look
/// at the top of each watched folder every half minute; dry-run rules only note what they would do, accepted rules
/// act. Each action is written to the log before it happens and can be undone. <c>WINHANCE_FOLDER_RULES=0</c> stops
/// the background look.
/// <para>Rules and log: <c>%LOCALAPPDATA%\Winhance\folder-rules.json</c>, saved with <see cref="SettingsFile"/>.</para>
/// </summary>
public sealed class FolderRulesService : IFolderRulesService, IHostedService, IDisposable
{
    /// <summary>The log keeps at most this many entries (the oldest go first).</summary>
    public const int MaxLogEntries = 2000;

    /// <summary>A copy rule remembers at most this many file versions it copied.</summary>
    private const int MaxCopied = 5000;

    /// <summary>Hidden, system, offline, and recall-on-access (cloud placeholder) files are never touched.</summary>
    private const FileAttributes SkippedAttributes =
        FileAttributes.Hidden | FileAttributes.System | FileAttributes.Offline | (FileAttributes)0x400000;

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _stateFile;
    private readonly Func<IReadOnlyDictionary<string, string>> _kindTable;
    private readonly ILogService? _log;
    private readonly FolderRulesTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly IBackgroundWork? _work;
    private readonly IAutomaticFeatures? _features;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _op = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private IReadOnlyDictionary<string, string>? _table;
    private Data? _data;
    private Task? _loop;
    private int _disposed;

    /// <param name="stateFile">Where rules and log are kept; defaults to the per-user Winhance folder.</param>
    /// <param name="kindTable">Extension (no dot) to kind ("jpg" to "pictures"): the engine's table, for kind conditions.</param>
    /// <param name="log">Optional log.</param>
    /// <param name="timings">Optional timings.</param>
    /// <param name="clock">UTC now (tests move it).</param>
    /// <param name="work">Background work, for the app-shown wait and Pause.</param>
    /// <param name="features">The Automatic page's switch.</param>
    public FolderRulesService(
        string? stateFile = null,
        Func<IReadOnlyDictionary<string, string>>? kindTable = null,
        ILogService? log = null,
        FolderRulesTimings? timings = null,
        Func<DateTime>? clock = null,
        IBackgroundWork? work = null,
        IAutomaticFeatures? features = null)
    {
        _stateFile = stateFile ?? DefaultFile;
        _kindTable = kindTable ?? (() => new Dictionary<string, string>());
        _log = log;
        _timings = timings ?? FolderRulesTimings.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
        _work = work;
        _features = features;
    }

    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary><c>%LOCALAPPDATA%\Winhance\folder-rules.json</c> (<c>WINHANCE_FOLDER_RULES_FILE</c> in UI sweeps).</summary>
    public static string DefaultFile =>
        Environment.GetEnvironmentVariable("WINHANCE_FOLDER_RULES_FILE") is { Length: > 0 } f
            ? f
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "folder-rules.json");

    /// <summary>Gets a value indicating whether the background look runs (<c>WINHANCE_FOLDER_RULES=0</c> stops it).</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_FOLDER_RULES") is not "0";

    /// <summary>Gets or sets the Recycle Bin used (tests replace it).</summary>
    internal IFileRecycler Recycler { get; set; } = ShellRecycler.Instance;

    /// <inheritdoc />
    public IReadOnlyList<FolderRule> Rules => Read(d => (IReadOnlyList<FolderRule>)d.Rules.Select(r => r.Rule).ToList());

    /// <inheritdoc />
    public IReadOnlyList<FolderRuleEntry> Log => Read(d => (IReadOnlyList<FolderRuleEntry>)d.Log.AsEnumerable().Reverse().ToList());

    /// <inheritdoc />
    public IReadOnlyList<FolderRulePlanned> DryRun(string ruleId) =>
        Read(d => (IReadOnlyList<FolderRulePlanned>)(d.Rules.FirstOrDefault(r => r.Rule.Id == ruleId) is { Rule.State: FolderRuleState.DryRun } rd
            ? rd.Planned.ToList()
            : new List<FolderRulePlanned>()));

    /// <inheritdoc />
    public string? Check(FolderRuleDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (string.IsNullOrWhiteSpace(draft.Name))
        {
            return "Give the rule a name.";
        }

        if (string.IsNullOrWhiteSpace(draft.Folder) || !Path.IsPathFullyQualified(draft.Folder.Trim()))
        {
            return "Choose the folder to watch (a full path such as C:\\Users\\You\\Downloads).";
        }

        if (!Directory.Exists(draft.Folder.Trim()))
        {
            return $"The folder to watch was not found: {draft.Folder.Trim()}";
        }

        if (!draft.Condition.IsSet)
        {
            return "Say which files the rule takes: a type, a name pattern, an age or a size.";
        }

        if (draft.Condition.OlderThanDays is < 0 || draft.Condition.LargerThanBytes is < 0)
        {
            return "Age and size cannot be negative.";
        }

        if (draft.Action is FolderRuleAction.MoveTo or FolderRuleAction.CopyTo)
        {
            if (string.IsNullOrWhiteSpace(draft.Target) || !Path.IsPathFullyQualified(draft.Target.Trim()))
            {
                return "Choose the folder files go to (a full path).";
            }

            if (string.Equals(Normal(draft.Target), Normal(draft.Folder), StringComparison.OrdinalIgnoreCase))
            {
                return "Files would go to the folder they are in; choose another folder.";
            }
        }

        return null;
    }

    /// <inheritdoc />
    public async Task<FolderRule> AddAsync(FolderRuleDraft draft, CancellationToken cancellationToken = default)
    {
        if (Check(draft) is { } problem)
        {
            throw new ArgumentException(problem, nameof(draft));
        }

        var condition = draft.Condition with
        {
            Types = draft.Condition.Types.Select(t => t.Trim().TrimStart('*').TrimStart('.').ToLowerInvariant()).Where(t => t.Length > 0).Distinct().ToList(),
            NamePattern = string.IsNullOrWhiteSpace(draft.Condition.NamePattern) ? null : draft.Condition.NamePattern.Trim(),
        };
        var rule = new FolderRule(
            Guid.NewGuid().ToString("N"),
            draft.Name.Trim(),
            Normal(draft.Folder),
            condition,
            draft.Action,
            draft.Action == FolderRuleAction.RecycleBin ? null : Normal(draft.Target!),
            FolderRuleState.DryRun,
            _clock());

        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = Loaded();
            var rd = new RuleData { Rule = rule };
            lock (_gate)
            {
                data.Rules.Add(rd);
            }

            Plan(rd);
            if (!Save())
            {
                lock (_gate)
                {
                    data.Rules.Remove(rd);
                }

                throw new IOException("The rule could not be saved.");
            }

            _log?.Log(LogLevel.Info, $"Folder rules: \"{rule.Name}\" added in dry-run mode; it would act on {rd.Planned.Count} file(s) now");
            rule = rd.Rule;
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return rule;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<FolderRulePlanned>> RunDryRunAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        List<FolderRulePlanned> planned;
        try
        {
            var rd = Find(ruleId) ?? throw new ArgumentException("That rule is not there any more.", nameof(ruleId));
            lock (_gate)
            {
                rd.Rule = rd.Rule with { State = FolderRuleState.DryRun, AcceptedUtc = null };
            }

            Plan(rd);
            Save();
            planned = Read(_ => rd.Planned.ToList());
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return planned;
    }

    /// <inheritdoc />
    public async Task<int?> AcceptAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        var acted = 0;
        try
        {
            var rd = Find(ruleId);
            if (rd == null || rd.Rule.State != FolderRuleState.DryRun)
            {
                return null;
            }

            List<FolderRulePlanned> planned;
            lock (_gate)
            {
                rd.Rule = rd.Rule with { State = FolderRuleState.On, AcceptedUtc = _clock() };
                planned = rd.Planned;
                rd.Planned = new List<FolderRulePlanned>();
            }

            Save();
            _log?.Log(LogLevel.Info, $"Folder rules: \"{rd.Rule.Name}\" accepted; acting on {planned.Count} noted file(s) and on matching files from now on");

            // The files in the accepted dry run that are still as noted and still match; anything else waits for the
            // next look.
            var table = KindTable();
            foreach (var p in planned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var info = new FileInfo(p.SourcePath);
                if (info.Exists && info.Length == p.Size && info.LastWriteTimeUtc == p.LastWriteUtc && Eligible(rd, info, table) && TryAct(rd, info))
                {
                    acted++;
                }
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return acted;
    }

    /// <inheritdoc />
    public async Task TurnOffAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var rd = Find(ruleId);
            if (rd == null)
            {
                return;
            }

            lock (_gate)
            {
                rd.Rule = rd.Rule with { State = FolderRuleState.Off };
                rd.Planned = new List<FolderRulePlanned>();
            }

            if (!Save())
            {
                throw new IOException("It is off for now, but that could not be saved yet.");
            }

            _log?.Log(LogLevel.Info, $"Folder rules: \"{rd.Rule.Name}\" turned off (its log and undo are kept)");
        }
        finally
        {
            _op.Release();
            RaiseChanged();
        }
    }

    /// <inheritdoc />
    public async Task RemoveAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = Loaded();
            var rd = Find(ruleId);
            if (rd == null)
            {
                return;
            }

            lock (_gate)
            {
                data.Rules.Remove(rd);
            }

            if (!Save())
            {
                lock (_gate)
                {
                    data.Rules.Add(rd);
                }

                throw new IOException("The rule could not be removed: Winhance could not save its rules.");
            }

            _log?.Log(LogLevel.Info, $"Folder rules: \"{rd.Rule.Name}\" removed (its log and undo are kept)");
        }
        finally
        {
            _op.Release();
            RaiseChanged();
        }
    }

    /// <inheritdoc />
    public async Task<FolderRuleUndoResult> UndoAsync(string entryId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entryId);
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        FolderRuleUndoResult result;
        try
        {
            var entry = Read(d => d.Log.FirstOrDefault(e => e.Id == entryId));
            result = entry == null
                ? new FolderRuleUndoResult(0, new[] { "That action is not in the log." })
                : entry.UndoneUtc != null
                    ? new FolderRuleUndoResult(0, Array.Empty<string>())
                    : UndoOne(entry) is { } problem
                        ? new FolderRuleUndoResult(0, new[] { problem })
                        : new FolderRuleUndoResult(1, Array.Empty<string>());
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return result;
    }

    /// <inheritdoc />
    public async Task<FolderRuleUndoResult> UndoAllAsync(string? ruleId = null, CancellationToken cancellationToken = default)
    {
        await _op.WaitAsync(cancellationToken).ConfigureAwait(false);
        var restored = 0;
        var problems = new List<string>();
        try
        {
            var open = Read(d => d.Log.Where(e => e.UndoneUtc == null && (ruleId == null || e.RuleId == ruleId)).Reverse().ToList());
            foreach (var entry in open)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (UndoOne(entry) is { } problem)
                {
                    problems.Add(problem);
                }
                else
                {
                    restored++;
                }
            }
        }
        finally
        {
            _op.Release();
        }

        RaiseChanged();
        return new FolderRuleUndoResult(restored, problems);
    }

    /// <summary>One look at every watched folder: dry-run rules note what they would do, accepted rules act.</summary>
    internal async Task ScanOnceAsync(CancellationToken ct = default)
    {
        await _op.WaitAsync(ct).ConfigureAwait(false);
        var changed = false;
        try
        {
            var rules = Read(d => d.Rules.ToList());
            var table = KindTable();
            foreach (var rd in rules)
            {
                ct.ThrowIfCancellationRequested();
                switch (rd.Rule.State)
                {
                    case FolderRuleState.DryRun:
                        var before = Read(_ => rd.Planned.Select(p => p.SourcePath).ToList());
                        Plan(rd);
                        changed |= !before.SequenceEqual(Read(_ => rd.Planned.Select(p => p.SourcePath).ToList()), StringComparer.OrdinalIgnoreCase);
                        break;
                    case FolderRuleState.On:
                        foreach (var info in Candidates(rd, table))
                        {
                            ct.ThrowIfCancellationRequested();
                            changed |= TryAct(rd, info);
                        }

                        break;
                }
            }

            if (changed)
            {
                Save();
            }
        }
        finally
        {
            _op.Release();
            if (changed)
            {
                RaiseChanged();
            }
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (Enabled && _loop == null)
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

    /// <summary>Whether a file matches a rule's condition (type or kind, name pattern, age, size).</summary>
    internal static bool Matches(FolderRuleCondition condition, FileInfo file, IReadOnlyDictionary<string, string> kinds, DateTime nowUtc)
    {
        if (condition.Types.Count > 0)
        {
            var ext = file.Extension.TrimStart('.').ToLowerInvariant();
            var kind = ext.Length > 0 && kinds.TryGetValue(ext, out var k) ? k : null;
            if (!condition.Types.Any(t => string.Equals(t, ext, StringComparison.OrdinalIgnoreCase) || (kind != null && string.Equals(t, kind, StringComparison.OrdinalIgnoreCase))))
            {
                return false;
            }
        }

        if (!string.IsNullOrWhiteSpace(condition.NamePattern) && !FileSystemName.MatchesSimpleExpression(condition.NamePattern, file.Name, ignoreCase: true))
        {
            return false;
        }

        if (condition.OlderThanDays is { } days && file.LastWriteTimeUtc > nowUtc.AddDays(-days))
        {
            return false;
        }

        return condition.LargerThanBytes is not { } bytes || file.Length > bytes;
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
                    // Off on the Automatic page: no rule acts and no dry run notes anything.
                    if (_features?.IsOn(AutomaticFeatureIds.FolderRules) != false && Read(d => d.Rules.Any(r => r.Rule.State != FolderRuleState.Off)))
                    {
                        await ScanOnceAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _log?.Log(LogLevel.Warning, $"Folder rules: a look failed: {ex.Message}");
                }

                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }

    /// <summary>Notes what a dry-run rule would do now. Call inside <see cref="_op"/>.</summary>
    private void Plan(RuleData rd)
    {
        var rule = rd.Rule;
        var planned = new List<FolderRulePlanned>();
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var info in Candidates(rd, KindTable()))
        {
            string? destination = null;
            if (rule.Target != null)
            {
                destination = DownloadsTidyService.FreeName(rule.Target, info.Name, reserved);
                reserved.Add(destination);
            }

            planned.Add(new FolderRulePlanned(rule.Id, info.FullName, destination, info.Length, info.LastWriteTimeUtc));
        }

        lock (_gate)
        {
            rd.Planned = planned;
            rd.Rule = rd.Rule with { CheckedUtc = _clock() };
        }
    }

    /// <summary>The files directly in the watched folder that the rule would take now.</summary>
    private List<FileInfo> Candidates(RuleData rd, IReadOnlyDictionary<string, string> table)
    {
        var found = new List<FileInfo>();
        if (!Directory.Exists(rd.Rule.Folder))
        {
            return found;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(rd.Rule.Folder, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(path);
                    if (Eligible(rd, info, table))
                    {
                        found.Add(info);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // unreadable: not taken
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Folder rules: could not look at {rd.Rule.Folder}: {ex.Message}");
        }

        return found.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A finished, ordinary file that matches the rule and that the rule has not been told to leave alone.</summary>
    private bool Eligible(RuleData rd, FileInfo info, IReadOnlyDictionary<string, string> table)
    {
        if (!info.Exists || info.Length == 0 || (info.Attributes & SkippedAttributes) != 0 || DownloadsTidyService.IsPartialName(info.Name))
        {
            return false;
        }

        var now = _clock();
        if (now - info.LastWriteTimeUtc < _timings.Settle)
        {
            return false; // still being written, or only just
        }

        var leftAlone = Read(_ => rd.LeaveAlone.Contains(info.FullName, StringComparer.OrdinalIgnoreCase)
            || (rd.Rule.Action == FolderRuleAction.CopyTo && rd.Copied.Contains(CopyKey(info), StringComparer.OrdinalIgnoreCase)));
        return !leftAlone && Matches(rd.Rule.Condition, info, table, now);
    }

    /// <summary>Acts on one file: logged first, then done; a failed action is taken out of the log again.</summary>
    private bool TryAct(RuleData rd, FileInfo info)
    {
        var rule = rd.Rule;
        var source = info.FullName;
        if (IsOpenElsewhere(source))
        {
            return false;
        }

        var data = Loaded();
        string? destination = null;
        try
        {
            if (rule.Target != null)
            {
                if (File.Exists(rule.Target))
                {
                    _log?.Log(LogLevel.Warning, $"Folder rules: \"{rule.Name}\": {info.Name} stays: a file named {Path.GetFileName(rule.Target)} is in the way");
                    return false;
                }

                Directory.CreateDirectory(rule.Target);
                destination = DownloadsTidyService.FreeName(rule.Target, info.Name);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Folder rules: \"{rule.Name}\": {info.Name} stays: {ex.Message}");
            return false;
        }

        var entry = new FolderRuleEntry(Guid.NewGuid().ToString("N"), rule.Id, rule.Name, rule.Action, source, destination, info.Length, _clock());
        List<FolderRuleEntry> evicted;
        lock (_gate)
        {
            data.Log.Add(entry);
            var over = Math.Max(0, data.Log.Count - MaxLogEntries);
            evicted = data.Log.GetRange(0, over);
            data.Log.RemoveRange(0, over);
        }

        if (!Save())
        {
            Forget(entry, evicted);
            return false; // nothing is done without its undo record
        }

        try
        {
            switch (rule.Action)
            {
                case FolderRuleAction.MoveTo:
                    File.Move(source, destination!, overwrite: false);
                    break;
                case FolderRuleAction.CopyTo:
                    File.Copy(source, destination!, overwrite: false);
                    var written = File.GetLastWriteTimeUtc(destination!);
                    Replace(entry, entry with { WrittenUtc = written });
                    lock (_gate)
                    {
                        rd.Copied.Add(CopyKey(info));
                        if (rd.Copied.Count > MaxCopied)
                        {
                            rd.Copied.RemoveRange(0, rd.Copied.Count - MaxCopied);
                        }
                    }

                    break;
                case FolderRuleAction.RecycleBin:
                    var (error, recycledAs) = Recycler.Recycle(source);
                    if (error != null)
                    {
                        throw new IOException(error);
                    }

                    Replace(entry, entry with { RecycledAs = recycledAs });
                    break;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Forget(entry, evicted);
            Save();
            _log?.Log(LogLevel.Warning, $"Folder rules: \"{rule.Name}\": {info.Name} stays for now: {ex.Message}");
            return false;
        }

        Save();
        _log?.Log(LogLevel.Info, $"Folder rules: \"{rule.Name}\": {Verb(rule.Action)} {info.Name}{(destination == null ? string.Empty : $" to {destination}")}");
        return true;
    }

    private static string Verb(FolderRuleAction action) => action switch
    {
        FolderRuleAction.MoveTo => "moved",
        FolderRuleAction.CopyTo => "copied",
        _ => "sent to the Recycle Bin:",
    };

    /// <summary>Reverses one action; null when done, else why it stayed.</summary>
    private string? UndoOne(FolderRuleEntry entry)
    {
        var name = Path.GetFileName(entry.SourcePath);
        var rd = Find(entry.RuleId);
        switch (entry.Action)
        {
            case FolderRuleAction.MoveTo:
            {
                if (entry.DestinationPath == null || !File.Exists(entry.DestinationPath))
                {
                    return $"{Path.GetFileName(entry.DestinationPath)} is no longer where it was moved.";
                }

                if (File.Exists(entry.SourcePath) || Directory.Exists(entry.SourcePath))
                {
                    return $"{name} was not moved back: something of that name is in {Path.GetFileName(Path.GetDirectoryName(entry.SourcePath))} again.";
                }

                // Left alone from now on (saved first, so a file put back is not taken again, even after a restart).
                LeaveAlone(rd, entry.SourcePath);
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.SourcePath)!);
                    File.Move(entry.DestinationPath, entry.SourcePath, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return $"{name} was not moved back: {ex.Message}";
                }

                break;
            }

            case FolderRuleAction.CopyTo:
            {
                var copy = entry.DestinationPath == null ? null : new FileInfo(entry.DestinationPath);
                if (copy is { Exists: true })
                {
                    if (copy.Length != entry.Size || (entry.WrittenUtc is { } written && copy.LastWriteTimeUtc != written))
                    {
                        return $"The copy of {name} changed since it was made, so it was kept.";
                    }

                    var (error, _) = Recycler.Recycle(copy.FullName);
                    if (error != null)
                    {
                        return $"The copy of {name} could not be sent to the Recycle Bin: {error}";
                    }
                }

                break;
            }

            case FolderRuleAction.RecycleBin:
            {
                LeaveAlone(rd, entry.SourcePath);
                if (Recycler.Restore(entry.RecycledAs, entry.SourcePath) is { } problem)
                {
                    return problem;
                }

                break;
            }
        }

        Replace(entry, entry with { UndoneUtc = _clock() });
        Save();
        _log?.Log(LogLevel.Info, $"Folder rules: undid \"{entry.RuleName}\" on {name}");
        return null;
    }

    private void LeaveAlone(RuleData? rd, string path)
    {
        if (rd == null)
        {
            return;
        }

        lock (_gate)
        {
            if (!rd.LeaveAlone.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                rd.LeaveAlone.Add(path);
            }
        }

        Save();
    }

    private void Replace(FolderRuleEntry old, FolderRuleEntry updated)
    {
        var data = Loaded();
        lock (_gate)
        {
            var at = data.Log.FindIndex(e => e.Id == old.Id);
            if (at >= 0)
            {
                data.Log[at] = updated;
            }
        }
    }

    private void Forget(FolderRuleEntry entry, List<FolderRuleEntry> evicted)
    {
        var data = Loaded();
        lock (_gate)
        {
            data.Log.RemoveAll(e => e.Id == entry.Id);
            data.Log.InsertRange(0, evicted);
        }
    }

    private static string CopyKey(FileInfo info) => $"{info.FullName}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";

    /// <summary>A full path without a trailing separator ("C:\\" stays as it is).</summary>
    internal static string Normal(string path)
    {
        var full = Path.GetFullPath(path.Trim());
        return string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase) ? full : full.TrimEnd('\\', '/');
    }

    /// <summary>Another program has the file open (still writing it, scanning it).</summary>
    private static bool IsOpenElsewhere(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private IReadOnlyDictionary<string, string> KindTable()
    {
        if (_table is { Count: > 0 })
        {
            return _table;
        }

        try
        {
            _table = _kindTable();
        }
        catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException or IOException)
        {
            _table = null;
        }

        return _table ?? new Dictionary<string, string>();
    }

    private RuleData? Find(string ruleId) => Read(d => d.Rules.FirstOrDefault(r => r.Rule.Id == ruleId));

    private T Read<T>(Func<Data, T> read)
    {
        var data = Loaded();
        lock (_gate)
        {
            return read(data);
        }
    }

    private Data Loaded()
    {
        lock (_gate)
        {
            if (_data != null)
            {
                return _data;
            }
        }

        Data? loaded = null;
        try
        {
            loaded = SettingsFile.Load(_stateFile, text => JsonSerializer.Deserialize<Data>(text, Json), _log);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Folder rules: not read ({ex.Message}); none run for now");
        }

        loaded ??= new Data();
        loaded.Rules ??= new List<RuleData>();
        loaded.Log ??= new List<FolderRuleEntry>();
        loaded.Rules.RemoveAll(r => r.Rule == null);
        foreach (var r in loaded.Rules)
        {
            r.Planned ??= new List<FolderRulePlanned>();
            r.LeaveAlone ??= new List<string>();
            r.Copied ??= new List<string>();
        }

        lock (_gate)
        {
            return _data ??= loaded;
        }
    }

    /// <summary>Saves rules and log; false (logged) when it could not be saved.</summary>
    private bool Save()
    {
        string text;
        lock (_gate)
        {
            text = JsonSerializer.Serialize(_data ?? new Data(), Json);
        }

        try
        {
            SettingsFile.Save(_stateFile, text);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Folder rules: not saved: {ex.Message}");
            return false;
        }
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is InvalidOperationException)
        {
            _log?.Log(LogLevel.Warning, $"Folder rules: a listener failed: {ex.Message}");
        }
    }

    /// <summary>What is saved.</summary>
    private sealed class Data
    {
        public List<RuleData> Rules { get; set; } = new();

        /// <summary>Oldest first.</summary>
        public List<FolderRuleEntry> Log { get; set; } = new();
    }

    private sealed class RuleData
    {
        public FolderRule Rule { get; set; } = null!;

        /// <summary>What the dry run would do (dry-run rules only).</summary>
        public List<FolderRulePlanned> Planned { get; set; } = new();

        /// <summary>Files put back by undo: never taken again by this rule.</summary>
        public List<string> LeaveAlone { get; set; } = new();

        /// <summary>Copy rules: the file versions already copied ("path|size|ticks").</summary>
        public List<string> Copied { get; set; } = new();
    }
}
