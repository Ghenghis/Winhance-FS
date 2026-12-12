using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.AdvancedTools.Interfaces;

namespace Winhance.WPF.Features.AdvancedTools.ViewModels;

/// <summary>
/// Memory Cleaner page: the live memory map, one-click and custom cleaning, automatic cleaning, what is worth
/// cleaning, and every process and service with actions that work on many at once.
/// </summary>
public partial class MemoryCleanerViewModel : ObservableObject
{
    public static readonly string[] ProcessFilters =
    {
        "Using the most memory", "All processes", "Not responding", "Suspended", "Background (no window)", "Apps with a window",
    };

    public static readonly string[] ServiceFilters = { "Running", "All services", "Starting or stopping", "Stopped" };

    public static readonly MemoryOperation[] QuickOperations =
    {
        MemoryOperation.TrimWorkingSets, MemoryOperation.PurgeLowPriorityStandby,
    };

    public static readonly MemoryOperation[] DeepOperations = Enum.GetValues<MemoryOperation>();

    private readonly IMemoryCleanerService? _service;
    private readonly string? _settingsFile;
    private Timer? _timer;
    private Timer? _autoTimer;
    private bool _background;
    private int _refreshing;
    private int _autoChecking;
    private CancellationTokenSource _pageCts = new();
    private DateTime _lastAutoClean = DateTime.MinValue;
    private List<ProcessEntry> _processes = new();
    private List<ServiceEntry> _services = new();

    public MemoryCleanerViewModel()
        : this(null, null)
    {
    }

    public MemoryCleanerViewModel(IMemoryCleanerService? service)
        : this(service, DefaultSettingsFile)
    {
    }

    public MemoryCleanerViewModel(IMemoryCleanerService? service, string? settingsFile)
    {
        _service = service;
        _settingsFile = settingsFile;
        foreach (var op in DeepOperations)
        {
            Operations.Add(new OperationChoice(op, QuickOperations.Contains(op)));
        }

        LoadSettings();
    }

    public static string DefaultSettingsFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance-FS", "memory-cleaner.json");

    // ---- Hooks (replaced by tests) ----

    /// <summary>Asks before something that ends programs or stops services. (title, message) → go ahead.</summary>
    public Func<string, string, bool> Confirm { get; set; } = (title, message) =>
        MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;

    public Action<Action> Dispatch { get; set; } = a =>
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
    };

    public Func<DateTime> Now { get; set; } = () => DateTime.Now;

    // ---- Sections ----

    [ObservableProperty]
    private bool _isOverviewSection = true;

    [ObservableProperty]
    private bool _isProcessesSection;

    [ObservableProperty]
    private bool _isServicesSection;

    /// <summary>A section opened while something else ran: loaded once, when that finishes ("Processes"/"Services").</summary>
    private string? _deferredLoad;

    partial void OnIsProcessesSectionChanged(bool value)
    {
        if (value && _processes.Count == 0)
        {
            LoadSection("Processes");
        }
    }

    partial void OnIsServicesSectionChanged(bool value)
    {
        if (value && _services.Count == 0)
        {
            LoadSection("Services");
        }
    }

    private void LoadSection(string section)
    {
        if (IsBusy)
        {
            _deferredLoad = section;
            return;
        }

        _ = section == "Processes" ? RefreshProcessesAsync() : RefreshServicesAsync();
    }

    [ObservableProperty]
    private bool _isBusy;

    // A section opened while something else ran is loaded once that finishes; the request is used up first, so a
    // load that fails or finds nothing is not started again (Refresh does that).
    partial void OnIsBusyChanged(bool value)
    {
        // The progress bar follows the busy flag: moving while an operation runs, filled in by batches that count.
        if (value)
        {
            StartProgress(0);
        }
        else
        {
            EndProgress();
        }

        if (value || _deferredLoad is not { } section)
        {
            return;
        }

        _deferredLoad = null;
        // A scan that just filled the section (Find What to Clean) already did the load.
        if (section == "Processes" && IsProcessesSection && _processes.Count == 0)
        {
            _ = RefreshProcessesAsync();
        }
        else if (section == "Services" && IsServicesSection && _services.Count == 0)
        {
            _ = RefreshServicesAsync();
        }
    }

    [ObservableProperty]
    private string _statusMessage = "Ready";

    /// <summary>
    /// Takes the busy flag, then asks. A confirmation is a modal dialog with its own message loop, so timers (auto-clean)
    /// run while it is open; holding the flag first keeps them out. Released when the answer is No or the dialog fails.
    /// </summary>
    private bool ClaimAndConfirm(string title, string message)
    {
        IsBusy = true;
        try
        {
            if (Confirm(title, message))
            {
                return true;
            }
        }
        catch
        {
            IsBusy = false;
            throw;
        }

        IsBusy = false;
        return false;
    }

    // ---- Memory map ----

    [ObservableProperty]
    private MemorySnapshot? _snapshot;

    public string TotalText => Snapshot == null ? "-" : Size(Snapshot.TotalPhysical);

    public string InUseText => Snapshot == null ? "-" : $"{Size(Snapshot.InUse)} ({Snapshot.LoadPercent:0}%)";

    public string AvailableText => Snapshot == null ? "-" : Size(Snapshot.AvailablePhysical);

    public string ModifiedText => Snapshot?.Lists == null ? "-" : Size(Snapshot.Lists.Modified);

    public string StandbyText => Snapshot?.Lists == null ? "-" : Size(Snapshot.Lists.Standby);

    public string FreeText => Snapshot?.Lists == null ? "-" : Size(Snapshot.Lists.Free + Snapshot.Lists.Zero);

    public string CompressedText => Snapshot == null ? "-" : Snapshot.Compressed == 0 ? "off" : Size(Snapshot.Compressed);

    public string CommitText => Snapshot == null ? "-" : $"{Size(Snapshot.CommitTotal)} of {Size(Snapshot.CommitLimit)}";

    public string CacheText => Snapshot == null ? "-" : Size(Snapshot.SystemCache);

    public string KernelText => Snapshot == null ? "-" : $"{Size(Snapshot.KernelPaged)} paged, {Size(Snapshot.KernelNonPaged)} non-paged";

    public string CountsText => Snapshot == null ? "-" : $"{Snapshot.ProcessCount} processes, {Snapshot.ThreadCount:N0} threads, {Snapshot.HandleCount:N0} handles";

    /// <summary>Shares of the bar: in use (without modified pages), modified, standby, free. They add up to 1.</summary>
    public double[] BarShares
    {
        get
        {
            if (Snapshot is not { TotalPhysical: > 0 } s)
            {
                return new double[] { 0, 0, 0, 1 };
            }

            var total = (double)s.TotalPhysical;
            if (s.Lists is not { } l)
            {
                return new[] { s.InUse / total, 0, 0, s.AvailablePhysical / total };
            }

            var modified = l.Modified + l.ModifiedNoWrite;
            var inUse = s.InUse > modified ? s.InUse - modified : 0;
            var free = l.Free + l.Zero;
            return new[] { inUse / total, modified / total, l.Standby / total, free / total };
        }
    }

    public bool HasLists => Snapshot?.Lists != null;

    public string ElevationNote => _service?.IsElevated == false
        ? "Not running as Administrator: the cache lists cannot be read or purged, and other users' processes cannot be changed."
        : string.Empty;

    partial void OnSnapshotChanged(MemorySnapshot? value)
    {
        foreach (var name in new[]
        {
            nameof(TotalText), nameof(InUseText), nameof(AvailableText), nameof(ModifiedText), nameof(StandbyText), nameof(FreeText),
            nameof(CompressedText), nameof(CommitText), nameof(CacheText), nameof(KernelText), nameof(CountsText), nameof(BarShares),
            nameof(HasLists),
        })
        {
            OnPropertyChanged(name);
        }

        UpdateSegments(); // the live bar glides to the new sizes
    }

    // ---- Cleaning ----

    public ObservableCollection<OperationChoice> Operations { get; } = new();

    [ObservableProperty]
    private string _lastResult = string.Empty;

    /// <summary>
    /// The steps of the last clean. Each is its own object: equal strings (the same step with the same time in two
    /// cleans) would share one UI Automation entry, and a screen reader would miss the new line.
    /// </summary>
    public ObservableCollection<StepLine> LastSteps { get; } = new();

    [RelayCommand]
    private Task QuickCleanAsync() => CleanAsync(QuickOperations, "Quick clean");

    [RelayCommand]
    private Task DeepCleanAsync() => CleanAsync(DeepOperations, "Deep clean");

    [RelayCommand]
    private Task CleanSelectedAsync() => CleanAsync(Operations.Where(o => o.IsChecked).Select(o => o.Operation).ToList(), "Clean");

    public async Task<MemoryCleanResult?> CleanAsync(IReadOnlyCollection<MemoryOperation> operations, string what)
    {
        if (_service == null || IsBusy || operations.Count == 0)
        {
            // While something runs, its status stays; a second clean never overlaps it.
            StatusMessage = operations.Count == 0 && !IsBusy ? "Tick at least one operation." : StatusMessage;
            return null;
        }

        IsBusy = true;
        StatusMessage = $"{what}: running {operations.Count} operation(s)...";
        try
        {
            var result = await _service.CleanAsync(operations);
            Snapshot = result.After;
            LastResult = Describe(result, what, Now());
            LastSteps.Clear();
            foreach (var step in result.Steps)
            {
                LastSteps.Add(new StepLine(StepText(step)));
            }

            StatusMessage = LastResult;
            return result;
        }
        catch (Exception ex)
        {
            StatusMessage = $"{what} failed: {ex.Message}";
            return null;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public static string Describe(MemoryCleanResult result, string what, DateTime when)
    {
        var failed = result.Steps.Count(s => !s.Succeeded);
        var gained = result.AvailableGained;
        var text = $"{what} at {when:HH:mm}: " + (gained >= 0
            ? $"{Size((ulong)gained)} more available"
            : $"available memory went down by {Size((ulong)(-gained))} (other programs took memory meanwhile)");
        if (result.EmptyGained is { } empty && empty > 0)
        {
            text += $", {Size((ulong)empty)} emptied";
        }

        text += $"; now {Size(result.After.AvailablePhysical)} available.";
        if (failed > 0)
        {
            text += $" {failed} operation(s) failed (see below).";
        }

        return text;
    }

    public static string StepText(MemoryOperationResult step)
    {
        var name = OperationChoice.Title(step.Operation);
        if (!step.Succeeded)
        {
            return $"✗ {name}: {step.Error}";
        }

        var extra = step.Operation == MemoryOperation.CombinePages && step.Count > 0 ? $", {step.Count:N0} pages combined" : string.Empty;
        return $"✓ {name} ({step.Took.TotalMilliseconds:0} ms{extra})";
    }

    // ---- Automatic cleaning ----

    [ObservableProperty]
    private bool _isAutoClean;

    /// <summary>Clean when available memory falls below this share of RAM (percent).</summary>
    [ObservableProperty]
    private int _autoThreshold = 15;

    [ObservableProperty]
    private string _autoStatus = string.Empty;

    public int[] ThresholdChoices { get; } = { 5, 10, 15, 20, 25, 30, 40 };

    partial void OnIsAutoCleanChanged(bool value)
    {
        SaveSettings();
        UpdateAutoTimer();
        AutoStatus = value ? $"On: a quick clean runs when less than {AutoThreshold}% of memory is available (at most every 5 minutes, while Winhance is open)." : string.Empty;
    }

    partial void OnAutoThresholdChanged(int value)
    {
        SaveSettings();
        if (IsAutoClean)
        {
            OnIsAutoCleanChanged(true);
        }
    }

    /// <summary>
    /// Starts the work that runs while the app is open, page or not: automatic cleaning when it is on. Called once
    /// at startup (the page's own timer only refreshes the figures while it is on screen).
    /// </summary>
    public void StartBackground()
    {
        _background = true;
        UpdateAutoTimer();
        UpdateHistoryRecorder(); // memory history (G3): hidden, on unless switched off
        UpdateGpuWatch(); // programs holding graphics memory while minimized (G10): with the history
    }

    private void UpdateAutoTimer()
    {
        var run = _background && IsAutoClean && _service != null;
        if (run && _autoTimer == null)
        {
            _autoTimer = new Timer(_ => Dispatch(() => _ = AutoTickAsync()), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
        }
        else if (!run && _autoTimer != null)
        {
            _autoTimer.Dispose();
            _autoTimer = null;
        }
    }

    private async Task AutoTickAsync()
    {
        if (Interlocked.Exchange(ref _autoChecking, 1) == 1)
        {
            return;
        }

        try
        {
            var sample = await Task.Run(() => _service!.GetSnapshot());
            await AutoCleanIfNeededAsync(sample);
        }
        catch (Exception)
        {
            // An unreadable sample never starts a clean; the next check tries again.
        }
        finally
        {
            Interlocked.Exchange(ref _autoChecking, 0);
        }
    }

    /// <summary>
    /// Runs a quick clean when memory is low and the last automatic clean was 5 minutes ago or more (also across
    /// restarts). <paramref name="sample"/> is a fresh reading; the page's figures are used when none is given.
    /// </summary>
    public async Task<bool> AutoCleanIfNeededAsync(MemorySnapshot? sample = null)
    {
        var reading = sample ?? Snapshot;
        if (!IsAutoClean || reading is not { TotalPhysical: > 0 } || IsBusy || reading.AvailablePercent >= AutoThreshold
            || Now() - _lastAutoClean < TimeSpan.FromMinutes(5))
        {
            return false;
        }

        _lastAutoClean = Now();
        SaveSettings();
        var result = await CleanAsync(QuickOperations, "Auto-clean");
        if (result != null)
        {
            AutoStatus = Describe(result, "Last auto-clean", Now());
        }

        return result != null;
    }

    // ---- Live updates (while the page is on screen) ----

    [ObservableProperty]
    private bool _isActive;

    partial void OnIsActiveChanged(bool value)
    {
        _timer?.Dispose();
        _timer = null;
        if (!value)
        {
            // Scans the page started stop when it closes, and a section waiting to load is forgotten.
            _pageCts.Cancel();
            _deferredLoad = null;
        }
        else
        {
            if (_pageCts.IsCancellationRequested)
            {
                _pageCts.Dispose();
                _pageCts = new CancellationTokenSource();
            }

            // A section left empty (its load was deferred, then dropped when the page closed) loads on return.
            if (IsProcessesSection && _processes.Count == 0)
            {
                LoadSection("Processes");
            }
            else if (IsServicesSection && _services.Count == 0)
            {
                LoadSection("Services");
            }
            else if (IsAutopilotSection)
            {
                // Its preview was cancelled when the page closed; it is read again on return.
                _ = RefreshAutopilotAsync();
            }
        }

        if (value && _service != null)
        {
            RefreshSnapshot();
            _ = CheckLeaksAsync();
            _timer = new Timer(_ => Dispatch(() => _ = TickAsync()), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2));
        }
    }

    private async Task TickAsync()
    {
        if (Interlocked.Exchange(ref _refreshing, 1) == 1)
        {
            return;
        }

        try
        {
            if (!IsBusy)
            {
                Snapshot = await Task.Run(() => _service!.GetSnapshot());
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read memory: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _refreshing, 0);
        }
    }

    [RelayCommand]
    public void RefreshSnapshot()
    {
        if (_service == null)
        {
            return;
        }

        try
        {
            Snapshot = _service.GetSnapshot();
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read memory: {ex.Message}";
        }
    }

    // ---- Suggestions ----

    public ObservableCollection<SuggestionRow> Suggestions { get; } = new();

    [ObservableProperty]
    private string _suggestionSummary = "Click Find What to Clean to look at memory, processes and services.";

    [RelayCommand]
    public async Task FindWhatToCleanAsync()
    {
        if (_service == null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Looking at memory, processes and services...";
        try
        {
            var processes = _service.GetProcessesAsync(TimeSpan.FromSeconds(1), _pageCts.Token);
            var services = _service.GetServicesAsync(_pageCts.Token);
            // Both reads finish (and any failure of either is seen) before the lists are replaced together.
            await Task.WhenAll(processes, services);
            _processes = processes.Result.ToList();
            _services = services.Result.ToList();
            Snapshot = _service.GetSnapshot();
            var found = _service.Suggest(Snapshot, _processes, _services);
            Suggestions.Clear();
            foreach (var s in found)
            {
                Suggestions.Add(new SuggestionRow(s));
            }

            ApplyProcessFilter();
            ApplyServiceFilter();
            var total = found.Aggregate(0UL, (sum, s) => sum + s.Bytes);
            SuggestionSummary = found.Count == 0
                ? "Nothing needs cleaning: no hung or suspended apps, idle memory hogs, stuck services or oversized lists."
                : $"{found.Count} suggestion(s), about {Size(total)} in all.";
            StatusMessage = SuggestionSummary;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Stopped looking (the page was closed).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not look: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplySuggestionAsync(SuggestionRow? row)
    {
        if (row == null || row.Done || IsBusy)
        {
            return;
        }

        if (Ends(row.Suggestion))
        {
            if (!ClaimAndConfirm("Memory Cleaner", $"{row.Title}?\n\n{row.Detail}\n\nUnsaved work in it is lost."))
            {
                return;
            }
        }
        else
        {
            IsBusy = true;
        }

        try
        {
            await ApplyRowAsync(row);
            StatusMessage = row.Result;
            RefreshSnapshot();
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplyAllSuggestionsAsync()
    {
        // Rows that need Find What to Clean again would do nothing when applied; they are counted, not retried.
        var needRescan = Suggestions.Count(s => !s.Done && s.NeedsRescan);
        var pending = Suggestions.Where(s => !s.Done && !s.NeedsRescan).ToList();
        if (pending.Count == 0 && needRescan > 0 && !IsBusy)
        {
            StatusMessage = $"{needRescan} suggestion(s) need Find What to Clean again (their programs may have changed).";
        }

        if (pending.Count == 0 || IsBusy)
        {
            return;
        }

        var ending = pending.Where(s => Ends(s.Suggestion)).ToList();
        if (ending.Count > 0)
        {
            if (!ClaimAndConfirm("Memory Cleaner",
                    $"Apply {pending.Count} suggestion(s)? These end programs or services (unsaved work in them is lost):\n\n" +
                    string.Join("\n", ending.Take(15).Select(s => "• " + s.Title)) + (ending.Count > 15 ? $"\n• ... and {ending.Count - 15} more" : string.Empty)))
            {
                return;
            }
        }
        else
        {
            IsBusy = true;
        }

        try
        {
            var n = 0;
            foreach (var row in pending)
            {
                StatusMessage = $"Applying {++n} of {pending.Count}: {row.Title}";
                StepProgress(n - 1, pending.Count);
                await ApplyRowAsync(row);
            }

            RefreshSnapshot();
            var rescan = pending.Count(r => !r.Done && r.NeedsRescan) + needRescan;
            var retry = pending.Count(r => !r.Done && !r.NeedsRescan);
            StatusMessage = $"Applied {pending.Count(r => r.Done)} of {pending.Count} suggestion(s)"
                + (retry > 0 ? $" ({retry} failed; they can be tried again)" : string.Empty)
                + (rescan > 0 ? $" ({rescan} need Find What to Clean again)" : string.Empty)
                + $"; {AvailableText} available now.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Applies one suggestion. Only a success marks it done; a failure keeps it for another try.</summary>
    private async Task ApplyRowAsync(SuggestionRow row)
    {
        try
        {
            var (ok, message) = await ApplyAsync(row);
            row.Result = message;
            row.Done = ok;
        }
        catch (Exception ex)
        {
            row.Result = $"Failed: {ex.Message}";
            row.Done = false;
        }
    }

    /// <summary>
    /// The start time the suggestion recorded for its i-th process, or null when it has none. It is never looked up
    /// in the current list: after a refresh that list can hold another program with the same process ID.
    /// </summary>
    private static long? CreateTimeOf(MemorySuggestion s, int i) =>
        s.ProcessCreateTimes is { } times && i < times.Count && times[i] > 0 ? times[i] : null;

    private const string StaleSuggestion = "Not done: the programs may have changed since this suggestion was made. Click Find What to Clean again.";

    private static bool Ends(MemorySuggestion s) => s.Kind is SuggestionKind.EndNotResponding or SuggestionKind.EndSuspended or SuggestionKind.ForceStopService;

    private async Task<(bool Ok, string Message)> ApplyAsync(SuggestionRow row)
    {
        var s = row.Suggestion;
        if (_service == null)
        {
            return (false, "Not available");
        }

        switch (s.Kind)
        {
            case SuggestionKind.EndNotResponding:
            case SuggestionKind.EndSuspended:
                if (CreateTimeOf(s, 0) is not { } started)
                {
                    row.NeedsRescan = true;
                    return (false, StaleSuggestion);
                }

                var end = await _service.EndProcessAsync(s.ProcessIds[0], false, started);
                return (end.Succeeded, end.Message);
            case SuggestionKind.TrimIdle:
            case SuggestionKind.TrimGroup:
                // Processes already trimmed by an earlier try are skipped; the suggestion is done when none is left.
                var known = 0;
                var unknown = 0;
                for (var i = 0; i < s.ProcessIds.Count; i++)
                {
                    var id = s.ProcessIds[i];
                    if (CreateTimeOf(s, i) is not { } time)
                    {
                        unknown++; // no recorded identity: left alone, and the suggestion is not done
                        continue;
                    }

                    known++;
                    if (row.Trimmed.Contains(id))
                    {
                        continue;
                    }

                    var r = await Task.Run(() => _service.TrimProcess(id, time));
                    if (r.Succeeded)
                    {
                        row.Trimmed.Add(id);
                        row.TrimmedBytes += r.FreedBytes;
                    }
                }

                if (known == 0)
                {
                    row.NeedsRescan = true;
                    return (false, StaleSuggestion);
                }

                var all = known + unknown;
                var trimmedText = row.Trimmed.Count == all
                    ? $"Trimmed {all} process(es): {Size(row.TrimmedBytes)} moved out of RAM"
                    : $"Trimmed {row.Trimmed.Count} of {all} process(es): {Size(row.TrimmedBytes)} moved out of RAM";
                if (row.Trimmed.Count < known)
                {
                    trimmedText += "; try again for the rest";
                }

                if (unknown > 0)
                {
                    trimmedText += $"; {unknown} could not be checked and were left alone (Find What to Clean again)";
                }

                // Nothing left to retry when every identified process is trimmed: only a new scan can reach the others.
                row.NeedsRescan = unknown > 0 && row.Trimmed.Count == known;
                return (row.Trimmed.Count == all, trimmedText);
            case SuggestionKind.ForceStopService:
                var stop = await _service.ForceStopIfStuckAsync(s.ServiceName!);
                return (stop.Succeeded, stop.Message);
            case SuggestionKind.FlushModified:
                var flush = (await _service.CleanAsync(new[] { MemoryOperation.FlushModifiedList })).Steps[0];
                return (flush.Succeeded, StepText(flush));
            case SuggestionKind.PurgeStandby:
                var purge = (await _service.CleanAsync(new[] { MemoryOperation.PurgeLowPriorityStandby })).Steps[0];
                return (purge.Succeeded, StepText(purge));
            default:
                return (false, "Nothing to do");
        }
    }

    // ---- Processes ----

    public ObservableCollection<ProcessRow> Processes { get; } = new();

    public IReadOnlyList<string> ProcessFilterChoices => ProcessFilters;

    [ObservableProperty]
    private string _processFilter = ProcessFilters[0];

    [ObservableProperty]
    private string _processSearch = string.Empty;

    [ObservableProperty]
    private string _processSummary = string.Empty;

    /// <summary>Rows selected in the list (set by the view; the list allows many).</summary>
    public List<ProcessRow> SelectedProcesses { get; } = new();

    /// <summary>
    /// Raised after the process list is rebuilt with the processes (ID and start time) that were selected before, so the
    /// view selects them again: a refresh that lands after the user picked a row (the one that follows ending a process,
    /// for one) must not leave Trim or End with nothing selected.
    /// </summary>
    public event Action<IReadOnlySet<(int Id, long Created)>>? ProcessSelectionRestore;

    partial void OnProcessFilterChanged(string value) => ApplyProcessFilter();

    partial void OnProcessSearchChanged(string value) => ApplyProcessFilter();

    [RelayCommand]
    public async Task RefreshProcessesAsync()
    {
        // While another operation runs, Refresh waits for the user to try again; it never takes over that busy flag.
        if (_service == null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Reading processes...";
        try
        {
            _processes = (await _service.GetProcessesAsync(null, _pageCts.Token)).ToList();
            ApplyProcessFilter();
            StatusMessage = ProcessSummary;
            await FindGpuHoldersAsync();
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Stopped reading processes (the page was closed).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read processes: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ApplyProcessFilter()
    {
        IEnumerable<ProcessEntry> rows = _processes.Where(p => p.Id > 0);
        rows = ProcessFilter switch
        {
            "Not responding" => rows.Where(p => p.NotResponding),
            "Suspended" => rows.Where(p => p.Suspended),
            "Background (no window)" => rows.Where(p => !p.HasWindow && p.SessionId > 0),
            "Apps with a window" => rows.Where(p => p.HasWindow),
            "Using the most memory" => rows.OrderByDescending(p => p.PrivateBytes).Take(100),
            _ => rows,
        };
        var text = ProcessSearch.Trim();
        if (text.Length > 0)
        {
            rows = rows.Where(p => p.Name.Contains(text, StringComparison.OrdinalIgnoreCase)
                || (p.Description?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                || (p.WindowTitle?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false)
                || p.Id.ToString() == text
                || p.Services.Any(s => s.Contains(text, StringComparison.OrdinalIgnoreCase)));
        }

        var list = rows.OrderByDescending(p => p.PrivateBytes).ToList();
        var largest = list.Count == 0 ? 0UL : list[0].PrivateBytes;
        var selected = SelectedProcesses.Select(r => (r.Id, r.Entry.CreateTime)).ToHashSet();
        Processes.Clear();
        foreach (var p in list)
        {
            Processes.Add(new ProcessRow(p, largest == 0 ? 0 : (double)p.PrivateBytes / largest, Knowledge.DescribeProcess(p.Name, p.Description)));
        }

        if (selected.Count > 0)
        {
            ProcessSelectionRestore?.Invoke(selected);
        }

        var total = list.Aggregate(0UL, (s, p) => s + p.PrivateBytes);
        var hung = _processes.Count(p => p.NotResponding);
        ProcessSummary = $"{list.Count} of {_processes.Count} processes, {Size(total)} private memory" + (hung > 0 ? $"; {hung} not responding" : string.Empty);
    }

    [RelayCommand]
    public Task TrimSelectedAsync() => TrimAsync(SelectedProcesses.Select(r => r.Entry).ToList());

    [RelayCommand]
    public Task TrimAllBackgroundAsync() => TrimAsync(_processes.Where(p => !p.HasWindow && p.SessionId == CurrentSession && !p.Critical && p.Id != Environment.ProcessId).ToList());

    private static readonly int CurrentSession = Process.GetCurrentProcess().SessionId;

    private async Task TrimAsync(IReadOnlyList<ProcessEntry> targets)
    {
        if (_service == null || IsBusy)
        {
            return;
        }

        if (targets.Count == 0)
        {
            StatusMessage = "Select one or more processes first.";
            return;
        }

        IsBusy = true;
        ulong freed = 0;
        var ok = 0;
        try
        {
            var n = 0;
            foreach (var p in targets)
            {
                StatusMessage = $"Trimming {++n} of {targets.Count}: {p.Name}";
                StepProgress(n - 1, targets.Count);
                try
                {
                    var r = await Task.Run(() => _service.TrimProcess(p.Id, p.CreateTime));
                    if (r.Succeeded)
                    {
                        ok++;
                        freed += r.FreedBytes;
                    }
                }
                catch (Exception)
                {
                    // Counted as not trimmed; the others go on.
                }
            }
        }
        finally
        {
            RefreshSnapshot();
            StatusMessage = $"Trimmed {ok} of {targets.Count} process(es): {Size(freed)} moved out of RAM.";
            IsBusy = false;
        }

        await RefreshProcessesQuietlyAsync();
    }

    [RelayCommand]
    public Task EndSelectedAsync() => EndAsync(SelectedProcesses.Select(r => r.Entry).ToList(), tree: false);

    [RelayCommand]
    public Task EndSelectedTreeAsync() => EndAsync(SelectedProcesses.Select(r => r.Entry).ToList(), tree: true);

    [RelayCommand]
    public Task EndAllNotRespondingAsync() => EndAsync(_processes.Where(p => p.NotResponding).ToList(), tree: false);

    private async Task EndAsync(IReadOnlyList<ProcessEntry> targets, bool tree)
    {
        if (_service == null || IsBusy)
        {
            return;
        }

        if (targets.Count == 0)
        {
            StatusMessage = "Nothing to end.";
            return;
        }

        var protectedOnes = targets.Where(p => !p.CanEnd).ToList();
        var ending = targets.Where(p => p.CanEnd).ToList();
        if (ending.Count == 0)
        {
            StatusMessage = $"{protectedOnes.Count} process(es) cannot be ended: Windows needs them (ending one stops Windows with a blue screen).";
            return;
        }

        var list = string.Join("\n", ending.Take(15).Select(p => $"• {p.Name} ({p.Id}) {Size(p.PrivateBytes)}")) + (ending.Count > 15 ? $"\n• ... and {ending.Count - 15} more" : string.Empty);
        if (!ClaimAndConfirm("End processes", $"End {ending.Count} process(es){(tree ? " and their child processes" : string.Empty)}? Unsaved work in them is lost.\n\n{list}"))
        {
            return;
        }

        ulong freed = 0;
        var ok = 0;
        var failures = new List<string>();
        try
        {
            var n = 0;
            foreach (var p in ending)
            {
                StatusMessage = $"Ending {++n} of {ending.Count}: {p.Name}";
                StepProgress(n - 1, ending.Count);
                try
                {
                    var r = await _service.EndProcessAsync(p.Id, tree, p.CreateTime);
                    freed += r.FreedBytes;
                    if (r.Succeeded)
                    {
                        ok++;
                    }
                    else
                    {
                        failures.Add($"{p.Name}: {r.Message}");
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{p.Name}: {ex.Message}");
                }
            }
        }
        finally
        {
            // What did end is reported and the list refreshed, even when a later step failed.
            RefreshSnapshot();
            StatusMessage = $"Ended {ok} of {ending.Count} process(es), {Size(freed)} released."
                + (protectedOnes.Count > 0 ? $" {protectedOnes.Count} skipped (Windows needs them)." : string.Empty)
                + (failures.Count > 0 ? " " + string.Join("; ", failures.Take(3)) : string.Empty);
            IsBusy = false;
        }

        await RefreshProcessesQuietlyAsync();
    }

    [RelayCommand]
    public async Task ToggleEfficiencyAsync()
    {
        if (_service == null || IsBusy || SelectedProcesses.Count == 0)
        {
            StatusMessage = "Select one or more processes first.";
            return;
        }

        var on = !SelectedProcesses.All(r => r.Entry.EfficiencyMode);
        var results = SelectedProcesses.Select(r =>
        {
            try
            {
                return _service.SetEfficiencyMode(r.Entry.Id, on, r.Entry.CreateTime);
            }
            catch (Exception ex)
            {
                return new ProcessActionResult(false, ex.Message);
            }
        }).ToList();
        StatusMessage = $"Efficiency mode {(on ? "on" : "off")} for {results.Count(r => r.Succeeded)} of {results.Count} process(es)."
            + string.Concat(results.Where(r => !r.Succeeded).Take(2).Select(r => " " + r.Message));
        await RefreshProcessesQuietlyAsync();
    }

    [RelayCommand]
    public async Task RestartExplorerAsync()
    {
        if (_service == null || IsBusy || !ClaimAndConfirm("Restart Explorer", "Restart Windows Explorer? The taskbar and folder windows close and come back in a few seconds."))
        {
            return;
        }

        try
        {
            StatusMessage = (await _service.RestartExplorerAsync()).Message;
        }
        catch (Exception ex)
        {
            StatusMessage = $"Explorer could not be restarted: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void OpenFileLocation()
    {
        var path = SelectedProcesses.FirstOrDefault()?.Entry.Path;
        if (path != null && File.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select,", path }, UseShellExecute = false });
        }
    }

    private async Task RefreshProcessesQuietlyAsync()
    {
        if (_service == null)
        {
            return;
        }

        try
        {
            _processes = (await _service.GetProcessesAsync(TimeSpan.FromMilliseconds(250))).ToList();
            ApplyProcessFilter();
        }
        catch (Exception)
        {
            // The list stays as it was; the action's result is already shown.
        }
    }

    // ---- Services ----

    public ObservableCollection<ServiceRow> Services { get; } = new();

    public IReadOnlyList<string> ServiceFilterChoices => ServiceFilters;

    [ObservableProperty]
    private string _serviceFilter = ServiceFilters[0];

    [ObservableProperty]
    private string _serviceSearch = string.Empty;

    [ObservableProperty]
    private string _serviceSummary = string.Empty;

    public List<ServiceRow> SelectedServices { get; } = new();

    /// <summary>Raised after the service list is rebuilt with the services selected before, so the view selects them again.</summary>
    public event Action<IReadOnlySet<string>>? ServiceSelectionRestore;

    partial void OnServiceFilterChanged(string value) => ApplyServiceFilter();

    partial void OnServiceSearchChanged(string value) => ApplyServiceFilter();

    [RelayCommand]
    public async Task RefreshServicesAsync()
    {
        if (_service == null || IsBusy)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Reading services...";
        try
        {
            _services = (await _service.GetServicesAsync(_pageCts.Token)).ToList();
            ApplyServiceFilter();
            StatusMessage = ServiceSummary;
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Stopped reading services (the page was closed).";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read services: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ApplyServiceFilter()
    {
        IEnumerable<ServiceEntry> rows = ServiceFilter switch
        {
            "Running" => _services.Where(s => s.State == ServiceState.Running),
            "Starting or stopping" => _services.Where(s => s.Pending).OrderByDescending(s => s.Stuck),
            "Stopped" => _services.Where(s => s.State == ServiceState.Stopped),
            _ => _services,
        };
        var text = ServiceSearch.Trim();
        if (text.Length > 0)
        {
            rows = rows.Where(s => s.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || s.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        var list = rows.ToList();
        var selected = SelectedServices.Select(r => r.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Services.Clear();
        foreach (var s in list)
        {
            Services.Add(new ServiceRow(s, Knowledge.DescribeService(s.Name, s.DisplayName, s.Description)));
        }

        if (selected.Count > 0)
        {
            ServiceSelectionRestore?.Invoke(selected);
        }

        var stuck = _services.Count(s => s.Stuck);
        var pending = _services.Count(s => s.Pending) - stuck;
        ServiceSummary = $"{list.Count} of {_services.Count} services; {_services.Count(s => s.State == ServiceState.Running)} running"
            + (stuck > 0 ? $"; {stuck} stuck" : string.Empty) + (pending > 0 ? $"; {pending} starting or stopping" : string.Empty);
    }

    [RelayCommand]
    public Task StopSelectedServicesAsync() => ServiceActionAsync(force: false, restart: false);

    [RelayCommand]
    public Task ForceStopSelectedServicesAsync() => ServiceActionAsync(force: true, restart: false);

    [RelayCommand]
    public Task RestartSelectedServicesAsync() => ServiceActionAsync(force: false, restart: true);

    private async Task ServiceActionAsync(bool force, bool restart)
    {
        var targets = SelectedServices.Select(r => r.Entry).ToList();
        if (_service == null || IsBusy)
        {
            return;
        }

        if (targets.Count == 0)
        {
            StatusMessage = "Select one or more services first.";
            return;
        }

        var verb = restart ? "Restart" : force ? "Force stop" : "Stop";
        var list = string.Join("\n", targets.Take(15).Select(s => $"• {s.DisplayName} ({s.Name})")) + (targets.Count > 15 ? $"\n• ... and {targets.Count - 15} more" : string.Empty);
        var warning = force ? "\n\nForce stop ends the process of a service that does not stop in time (only when it hosts no other service)." : string.Empty;
        if (!ClaimAndConfirm($"{verb} services", $"{verb} {targets.Count} service(s)? Programs that use them may stop working until they start again.\n\n{list}{warning}"))
        {
            return;
        }

        var results = new List<ProcessActionResult>();
        try
        {
            var n = 0;
            foreach (var s in targets)
            {
                StatusMessage = $"{verb}: {++n} of {targets.Count}: {s.DisplayName}";
                StepProgress(n - 1, targets.Count);
                try
                {
                    results.Add(restart ? await _service.RestartServiceAsync(s.Name) : await _service.StopServiceAsync(s.Name, force));
                }
                catch (Exception ex)
                {
                    results.Add(new ProcessActionResult(false, $"{s.Name}: {ex.Message}"));
                }
            }
        }
        finally
        {
            StatusMessage = $"{verb}: {results.Count(r => r.Succeeded)} of {targets.Count} done." + string.Concat(results.Where(r => !r.Succeeded).Take(3).Select(r => " " + r.Message));
            IsBusy = false;
        }

        try
        {
            _services = (await _service.GetServicesAsync()).ToList();
            ApplyServiceFilter();
        }
        catch (Exception)
        {
            // The action's result is already shown.
        }
    }

    // ---- Settings ----

    private void LoadSettings()
    {
        if (_settingsFile == null || !File.Exists(_settingsFile))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(_settingsFile));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            if (root.TryGetProperty("lastAutoClean", out var last) && last.ValueKind == JsonValueKind.String && last.TryGetDateTime(out var when))
            {
                _lastAutoClean = when;
            }

            if (root.TryGetProperty("autoThreshold", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt32(out var threshold) && threshold is >= 1 and <= 90)
            {
                _autoThreshold = threshold;
            }

            if (root.TryGetProperty("autoClean", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                IsAutoClean = a.GetBoolean();
            }

            if (root.TryGetProperty("history", out var h) && h.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _isHistoryEnabled = h.GetBoolean();
            }

            if (root.TryGetProperty("gpuMinutes", out var gm) && gm.ValueKind == JsonValueKind.Number && gm.TryGetInt32(out var minutes) && GpuMinuteChoices.Contains(minutes))
            {
                _gpuMinutes = minutes;
            }

            if (root.TryGetProperty("gpuThresholdMb", out var gt) && gt.ValueKind == JsonValueKind.Number && gt.TryGetInt32(out var mb) && GpuThresholdChoices.Contains(mb))
            {
                _gpuThresholdMb = mb;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Defaults stay.
        }
    }

    private void SaveSettings()
    {
        if (_settingsFile == null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsFile)!);
            File.WriteAllText(_settingsFile, JsonSerializer.Serialize(new
            {
                autoClean = IsAutoClean,
                autoThreshold = AutoThreshold,
                history = IsHistoryEnabled,
                gpuMinutes = GpuMinutes,
                gpuThresholdMb = GpuThresholdMb,
                lastAutoClean = _lastAutoClean == DateTime.MinValue ? null : _lastAutoClean.ToString("o"),
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The setting still applies until the app closes.
        }
    }

    public static string Size(ulong bytes) => bytes >= 1UL << 30
        ? $"{bytes / (double)(1UL << 30):0.0} GB"
        : bytes >= 1UL << 20 ? $"{bytes / (double)(1UL << 20):0} MB" : $"{bytes / 1024.0:0} KB";
}

public partial class OperationChoice : ObservableObject
{
    public OperationChoice(MemoryOperation operation, bool isChecked)
    {
        Operation = operation;
        _isChecked = isChecked;
    }

    public MemoryOperation Operation { get; }

    [ObservableProperty]
    private bool _isChecked;

    public string Name => Title(Operation);

    public string Help => Operation switch
    {
        MemoryOperation.TrimWorkingSets => "Moves every program's memory out of RAM; each reads back what it uses. Frees the most, safely.",
        MemoryOperation.FlushFileCache => "Releases the memory Windows uses to cache open files.",
        MemoryOperation.FlushModifiedList => "Writes changed pages to disk so their memory can be reused.",
        MemoryOperation.PurgeLowPriorityStandby => "Empties the cache of rarely used pages. Safe to do any time.",
        MemoryOperation.PurgeStandby => "Empties the whole cache. Programs start a little slower until it fills again; useful before a game or virtual machine.",
        MemoryOperation.CombinePages => "Finds identical pages in different programs and keeps one copy.",
        MemoryOperation.FlushRegistryCache => "Writes registry changes to disk and releases its cache.",
        _ => string.Empty,
    };

    public static string Title(MemoryOperation op) => op switch
    {
        MemoryOperation.TrimWorkingSets => "Trim all working sets",
        MemoryOperation.FlushFileCache => "Flush the system file cache",
        MemoryOperation.FlushModifiedList => "Flush the modified list",
        MemoryOperation.PurgeLowPriorityStandby => "Purge low-priority standby",
        MemoryOperation.PurgeStandby => "Purge the whole standby list",
        MemoryOperation.CombinePages => "Combine identical pages",
        MemoryOperation.FlushRegistryCache => "Flush the registry cache",
        _ => op.ToString(),
    };
}

public partial class SuggestionRow : ObservableObject
{
    public SuggestionRow(MemorySuggestion suggestion) => Suggestion = suggestion;

    public MemorySuggestion Suggestion { get; }

    /// <summary>Processes of a trim suggestion already trimmed (a retry trims only the rest), and what that moved.</summary>
    public HashSet<int> Trimmed { get; } = new();

    public ulong TrimmedBytes { get; set; }

    /// <summary>What is left of it can only be reached by a new scan (processes without a recorded identity).</summary>
    [ObservableProperty]
    private bool _needsRescan;

    public string Title => Suggestion.Title;

    public string Detail => Suggestion.Detail;

    public string SizeText => Suggestion.Bytes == 0 ? string.Empty : MemoryCleanerViewModel.Size(Suggestion.Bytes);

    public string ActionText => Suggestion.Kind switch
    {
        SuggestionKind.EndNotResponding or SuggestionKind.EndSuspended => "End",
        SuggestionKind.TrimIdle or SuggestionKind.TrimGroup => "Trim",
        SuggestionKind.ForceStopService => "Force Stop",
        SuggestionKind.FlushModified => "Flush",
        SuggestionKind.PurgeStandby => "Purge",
        _ => "Apply",
    };

    [ObservableProperty]
    private bool _done;

    [ObservableProperty]
    private string _result = string.Empty;
}

public partial class MemoryCleanerViewModel
{
    // Plan C1: each colour reads at 4.5:1 on its theme's list background (lighter shades on dark, darker on light).
    private static readonly System.Windows.Media.Brush[] DarkVerdicts =
        { Frozen(0x94, 0xA3, 0xB8), Frozen(0x4A, 0xDE, 0x80), Frozen(0xFB, 0xBF, 0x24), Frozen(0xF8, 0x71, 0x71) };

    private static readonly System.Windows.Media.Brush[] LightVerdicts =
        { Frozen(0x5B, 0x67, 0x7A), Frozen(0x15, 0x80, 0x3D), Frozen(0xB4, 0x53, 0x09), Frozen(0xB9, 0x1C, 0x1C) };

    /// <summary>Plan G2: green for safe, amber for ask first, red for Windows needs it, grey for unknown.</summary>
    public static System.Windows.Media.Brush VerdictBrush(SafetyVerdict verdict)
    {
        var set = System.Windows.Application.Current?.Resources["IsDarkTheme"] is false ? LightVerdicts : DarkVerdicts;
        return verdict switch
        {
            SafetyVerdict.Safe => set[1],
            SafetyVerdict.Caution => set[2],
            SafetyVerdict.Never => set[3],
            _ => set[0],
        };
    }

    /// <summary>The knowledge lines added to a row's tooltip.</summary>
    public static string KnowledgeText(KnowledgeEntry k, string acting) =>
        $"\n\n{k.WhatItIs}" + (k.Publisher != null ? $" ({k.Publisher})" : string.Empty) +
        $"\n{acting}: {k.Effect}\nUndo: {k.Undo}" +
        (k.Source == KnowledgeSource.KnowledgeBase ? string.Empty : "\nNot in the knowledge base: the safety is unknown.");

    private static System.Windows.Media.Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

public sealed class ProcessRow
{
    public ProcessRow(ProcessEntry entry, double share = 0, KnowledgeEntry? knowledge = null)
    {
        Entry = entry;
        (BarFill, BarRest) = MemoryCleanerViewModel.Bar(share);
        Knowledge = knowledge ?? Winhance.Infrastructure.Features.AdvancedTools.Services.ProgramKnowledgeService.Shared.DescribeProcess(entry.Name, entry.Description);
    }

    /// <summary>Plan G2: what it is, who makes it and whether ending it is safe.</summary>
    public KnowledgeEntry Knowledge { get; }

    public string SafeText => Winhance.Infrastructure.Features.AdvancedTools.Services.ProgramKnowledgeService.VerdictText(Knowledge.Verdict);

    public System.Windows.Media.Brush SafeBrush => MemoryCleanerViewModel.VerdictBrush(Knowledge.Verdict);

    /// <summary>Its memory as a bar, relative to the largest process listed.</summary>
    public System.Windows.GridLength BarFill { get; }

    public System.Windows.GridLength BarRest { get; }

    public ProcessEntry Entry { get; }

    public string Name => Entry.Name;

    public string Description => Entry.Description ?? Entry.WindowTitle ?? string.Empty;

    public int Id => Entry.Id;

    public string PrivateText => MemoryCleanerViewModel.Size(Entry.PrivateBytes);

    public string WorkingSetText => MemoryCleanerViewModel.Size(Entry.WorkingSet);

    public string CpuText => Entry.CpuPercent > 0 ? $"{Entry.CpuPercent:0.0}%" : "0";

    /// <summary>Plan G10: dedicated graphics memory, as Task Manager shows it; empty when none.</summary>
    public string GpuText => Entry.GpuMemory == 0 ? string.Empty : MemoryCleanerViewModel.Size(Entry.GpuMemory);

    public string Status => string.Join(", ", new[]
    {
        Entry.NotResponding ? "Not responding" : null,
        Entry.Suspended ? "Suspended" : null,
        Entry.EfficiencyMode ? "Efficiency mode" : null,
        Entry.Minimized ? "Minimized" : null,
        Entry.Critical ? "Windows needs it" : null,
        Entry.SessionId == 0 && !Entry.Critical ? "System" : null,
    }.Where(s => s != null));

    public string ServicesText => string.Join(", ", Entry.Services);

    public string Tooltip => $"{Entry.Path ?? Entry.Name}\nStarted {Entry.Started:g}, {Entry.Threads} threads, {Entry.Handles:N0} handles" +
        (Entry.GpuMemory > 0 ? $"\nGraphics memory: {GpuText}" + (Entry.Minimized ? " while minimized" : string.Empty) : string.Empty) +
        (Entry.Services.Count > 0 ? $"\nServices: {ServicesText}" : string.Empty) + MemoryCleanerViewModel.KnowledgeText(Knowledge, "Ending it");
}

public sealed class ServiceRow
{
    public ServiceRow(ServiceEntry entry, KnowledgeEntry? knowledge = null)
    {
        Entry = entry;
        Knowledge = knowledge ?? Winhance.Infrastructure.Features.AdvancedTools.Services.ProgramKnowledgeService.Shared.DescribeService(entry.Name, entry.DisplayName, entry.Description);
    }

    /// <summary>Plan G2: what it is and whether stopping it is safe.</summary>
    public KnowledgeEntry Knowledge { get; }

    public string SafeText => Winhance.Infrastructure.Features.AdvancedTools.Services.ProgramKnowledgeService.VerdictText(Knowledge.Verdict, service: true);

    public System.Windows.Media.Brush SafeBrush => MemoryCleanerViewModel.VerdictBrush(Knowledge.Verdict);

    public ServiceEntry Entry { get; }

    public string DisplayName => Entry.DisplayName;

    public string Name => Entry.Name;

    public string StateText => Entry.State switch
    {
        ServiceState.StartPending => Entry.Stuck ? "Starting (stuck)" : "Starting",
        ServiceState.StopPending => Entry.Stuck ? "Stopping (stuck)" : "Stopping",
        ServiceState.PausePending => "Pausing",
        ServiceState.ContinuePending => "Resuming",
        _ => Entry.State.ToString(),
    };

    public string StartType => Entry.StartType;

    public string ProcessText => Entry.ProcessId == 0 ? string.Empty : Entry.SharedProcess ? $"{Entry.ProcessId} (shared)" : Entry.ProcessId.ToString();

    public string MemoryText => Entry.HostMemory == 0 ? string.Empty : MemoryCleanerViewModel.Size(Entry.HostMemory);

    public string Tooltip => (Entry.Description ?? Entry.DisplayName) + MemoryCleanerViewModel.KnowledgeText(Knowledge, "Stopping it");
}

/// <summary>
/// One line of a clean's result. A class (not a record or a string), so two equal lines are still two items for UI
/// Automation and screen readers.
/// </summary>
public sealed class StepLine(string text)
{
    public string Text { get; } = text;

    public override string ToString() => Text;
}
