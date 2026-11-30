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

    public static readonly string[] ServiceFilters = { "Running", "All services", "Stuck starting or stopping", "Stopped" };

    public static readonly MemoryOperation[] QuickOperations =
    {
        MemoryOperation.TrimWorkingSets, MemoryOperation.PurgeLowPriorityStandby,
    };

    public static readonly MemoryOperation[] DeepOperations = Enum.GetValues<MemoryOperation>();

    private readonly IMemoryCleanerService? _service;
    private readonly string? _settingsFile;
    private Timer? _timer;
    private int _tick;
    private int _refreshing;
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

    partial void OnIsProcessesSectionChanged(bool value)
    {
        if (value && _processes.Count == 0 && !IsBusy)
        {
            _ = RefreshProcessesAsync();
        }
    }

    partial void OnIsServicesSectionChanged(bool value)
    {
        if (value && _services.Count == 0 && !IsBusy)
        {
            _ = RefreshServicesAsync();
        }
    }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusMessage = "Ready";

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

    public GridLength InUseWidth => new(BarShares[0], GridUnitType.Star);

    public GridLength ModifiedWidth => new(BarShares[1], GridUnitType.Star);

    public GridLength StandbyWidth => new(BarShares[2], GridUnitType.Star);

    public GridLength FreeWidth => new(BarShares[3], GridUnitType.Star);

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
            nameof(InUseWidth), nameof(ModifiedWidth), nameof(StandbyWidth), nameof(FreeWidth), nameof(HasLists),
        })
        {
            OnPropertyChanged(name);
        }
    }

    // ---- Cleaning ----

    public ObservableCollection<OperationChoice> Operations { get; } = new();

    [ObservableProperty]
    private string _lastResult = string.Empty;

    public ObservableCollection<string> LastSteps { get; } = new();

    [RelayCommand]
    private Task QuickCleanAsync() => CleanAsync(QuickOperations, "Quick clean");

    [RelayCommand]
    private Task DeepCleanAsync() => CleanAsync(DeepOperations, "Deep clean");

    [RelayCommand]
    private Task CleanSelectedAsync() => CleanAsync(Operations.Where(o => o.IsChecked).Select(o => o.Operation).ToList(), "Clean");

    public async Task<MemoryCleanResult?> CleanAsync(IReadOnlyCollection<MemoryOperation> operations, string what)
    {
        if (_service == null || operations.Count == 0)
        {
            StatusMessage = operations.Count == 0 ? "Tick at least one operation." : StatusMessage;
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
                LastSteps.Add(StepText(step));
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
        var text = $"{what} at {when:HH:mm}: " + (gained >= 0 ? $"{Size((ulong)gained)} more available" : "available memory unchanged");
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

    /// <summary>Runs a quick clean when memory is low and the last automatic clean was 5 minutes ago or more.</summary>
    public async Task<bool> AutoCleanIfNeededAsync()
    {
        if (!IsAutoClean || Snapshot == null || IsBusy || Snapshot.AvailablePercent >= AutoThreshold || Now() - _lastAutoClean < TimeSpan.FromMinutes(5))
        {
            return false;
        }

        _lastAutoClean = Now();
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
        if (value && _service != null)
        {
            RefreshSnapshot();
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
            _tick++;
            if (!IsBusy)
            {
                Snapshot = await Task.Run(() => _service!.GetSnapshot());
            }

            if (_tick % 15 == 0)
            {
                await AutoCleanIfNeededAsync();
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
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Looking at memory, processes and services...";
        try
        {
            var processes = _service.GetProcessesAsync(TimeSpan.FromSeconds(1));
            var services = _service.GetServicesAsync();
            _processes = (await processes).ToList();
            _services = (await services).ToList();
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
        if (row == null)
        {
            return;
        }

        if (Ends(row.Suggestion) && !Confirm("Memory Cleaner", $"{row.Title}?\n\n{row.Detail}\n\nUnsaved work in it is lost."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            row.Result = await ApplyAsync(row.Suggestion);
            row.Done = true;
            StatusMessage = row.Result;
            Snapshot = _service?.GetSnapshot() ?? Snapshot;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task ApplyAllSuggestionsAsync()
    {
        var pending = Suggestions.Where(s => !s.Done).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        var ending = pending.Where(s => Ends(s.Suggestion)).ToList();
        if (ending.Count > 0 && !Confirm("Memory Cleaner",
                $"Apply {pending.Count} suggestion(s)? These end programs or services (unsaved work in them is lost):\n\n" +
                string.Join("\n", ending.Take(15).Select(s => "• " + s.Title)) + (ending.Count > 15 ? $"\n• ... and {ending.Count - 15} more" : string.Empty)))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var n = 0;
            foreach (var row in pending)
            {
                StatusMessage = $"Applying {++n} of {pending.Count}: {row.Title}";
                row.Result = await ApplyAsync(row.Suggestion);
                row.Done = true;
            }

            Snapshot = _service?.GetSnapshot() ?? Snapshot;
            StatusMessage = $"Applied {pending.Count} suggestion(s); {AvailableText} available now.";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static bool Ends(MemorySuggestion s) => s.Kind is SuggestionKind.EndNotResponding or SuggestionKind.EndSuspended or SuggestionKind.ForceStopService;

    private async Task<string> ApplyAsync(MemorySuggestion s)
    {
        if (_service == null)
        {
            return "Not available";
        }

        switch (s.Kind)
        {
            case SuggestionKind.EndNotResponding:
            case SuggestionKind.EndSuspended:
                return (await _service.EndProcessAsync(s.ProcessIds[0])).Message;
            case SuggestionKind.TrimIdle:
            case SuggestionKind.TrimGroup:
                ulong freed = 0;
                var ok = 0;
                foreach (var id in s.ProcessIds)
                {
                    var r = await Task.Run(() => _service.TrimProcess(id));
                    if (r.Succeeded)
                    {
                        ok++;
                        freed += r.FreedBytes;
                    }
                }

                return $"Trimmed {ok} process(es): {Size(freed)} moved out of RAM";
            case SuggestionKind.ForceStopService:
                return (await _service.StopServiceAsync(s.ServiceName!, force: true)).Message;
            case SuggestionKind.FlushModified:
                return StepText((await _service.CleanAsync(new[] { MemoryOperation.FlushModifiedList })).Steps[0]);
            case SuggestionKind.PurgeStandby:
                return StepText((await _service.CleanAsync(new[] { MemoryOperation.PurgeLowPriorityStandby })).Steps[0]);
            default:
                return "Nothing to do";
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

    partial void OnProcessFilterChanged(string value) => ApplyProcessFilter();

    partial void OnProcessSearchChanged(string value) => ApplyProcessFilter();

    [RelayCommand]
    public async Task RefreshProcessesAsync()
    {
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Reading processes...";
        try
        {
            _processes = (await _service.GetProcessesAsync()).ToList();
            ApplyProcessFilter();
            StatusMessage = ProcessSummary;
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
        Processes.Clear();
        foreach (var p in list)
        {
            Processes.Add(new ProcessRow(p));
        }

        var total = list.Aggregate(0UL, (s, p) => s + p.PrivateBytes);
        var hung = _processes.Count(p => p.NotResponding);
        ProcessSummary = $"{list.Count} of {_processes.Count} processes, {Size(total)} private memory" + (hung > 0 ? $"; {hung} not responding" : string.Empty);
    }

    [RelayCommand]
    public Task TrimSelectedAsync() => TrimAsync(SelectedProcesses.Select(r => r.Entry).ToList());

    [RelayCommand]
    public Task TrimAllBackgroundAsync() => TrimAsync(_processes.Where(p => !p.HasWindow && p.SessionId > 0 && !p.Critical && p.Id != Environment.ProcessId).ToList());

    private async Task TrimAsync(IReadOnlyList<ProcessEntry> targets)
    {
        if (_service == null || targets.Count == 0)
        {
            StatusMessage = "Select one or more processes first.";
            return;
        }

        IsBusy = true;
        try
        {
            ulong freed = 0;
            var ok = 0;
            var n = 0;
            foreach (var p in targets)
            {
                StatusMessage = $"Trimming {++n} of {targets.Count}: {p.Name}";
                var r = await Task.Run(() => _service.TrimProcess(p.Id));
                if (r.Succeeded)
                {
                    ok++;
                    freed += r.FreedBytes;
                }
            }

            Snapshot = _service.GetSnapshot();
            StatusMessage = $"Trimmed {ok} of {targets.Count} process(es): {Size(freed)} moved out of RAM.";
        }
        finally
        {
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
        if (_service == null)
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
        if (!Confirm("End processes", $"End {ending.Count} process(es){(tree ? " and their child processes" : string.Empty)}? Unsaved work in them is lost.\n\n{list}"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            ulong freed = 0;
            var ok = 0;
            var failures = new List<string>();
            var n = 0;
            foreach (var p in ending)
            {
                StatusMessage = $"Ending {++n} of {ending.Count}: {p.Name}";
                var r = await _service.EndProcessAsync(p.Id, tree);
                if (r.Succeeded)
                {
                    ok++;
                    freed += r.FreedBytes;
                }
                else
                {
                    failures.Add($"{p.Name}: {r.Message}");
                }
            }

            Snapshot = _service.GetSnapshot();
            StatusMessage = $"Ended {ok} of {ending.Count} process(es), {Size(freed)} released."
                + (protectedOnes.Count > 0 ? $" {protectedOnes.Count} skipped (Windows needs them)." : string.Empty)
                + (failures.Count > 0 ? " " + string.Join("; ", failures.Take(3)) : string.Empty);
        }
        finally
        {
            IsBusy = false;
        }

        await RefreshProcessesQuietlyAsync();
    }

    [RelayCommand]
    public async Task ToggleEfficiencyAsync()
    {
        if (_service == null || SelectedProcesses.Count == 0)
        {
            StatusMessage = "Select one or more processes first.";
            return;
        }

        var on = !SelectedProcesses.All(r => r.Entry.EfficiencyMode);
        var results = SelectedProcesses.Select(r => _service.SetEfficiencyMode(r.Entry.Id, on)).ToList();
        StatusMessage = $"Efficiency mode {(on ? "on" : "off")} for {results.Count(r => r.Succeeded)} of {results.Count} process(es)."
            + string.Concat(results.Where(r => !r.Succeeded).Take(2).Select(r => " " + r.Message));
        await RefreshProcessesQuietlyAsync();
    }

    [RelayCommand]
    public async Task RestartExplorerAsync()
    {
        if (_service == null || !Confirm("Restart Explorer", "Restart Windows Explorer? The taskbar and folder windows close and come back in a few seconds."))
        {
            return;
        }

        IsBusy = true;
        try
        {
            StatusMessage = (await _service.RestartExplorerAsync()).Message;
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

    partial void OnServiceFilterChanged(string value) => ApplyServiceFilter();

    partial void OnServiceSearchChanged(string value) => ApplyServiceFilter();

    [RelayCommand]
    public async Task RefreshServicesAsync()
    {
        if (_service == null)
        {
            return;
        }

        IsBusy = true;
        StatusMessage = "Reading services...";
        try
        {
            _services = (await _service.GetServicesAsync()).ToList();
            ApplyServiceFilter();
            StatusMessage = ServiceSummary;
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
            "Stuck starting or stopping" => _services.Where(s => s.Pending),
            "Stopped" => _services.Where(s => s.State == ServiceState.Stopped),
            _ => _services,
        };
        var text = ServiceSearch.Trim();
        if (text.Length > 0)
        {
            rows = rows.Where(s => s.Name.Contains(text, StringComparison.OrdinalIgnoreCase) || s.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase));
        }

        var list = rows.ToList();
        Services.Clear();
        foreach (var s in list)
        {
            Services.Add(new ServiceRow(s));
        }

        var stuck = _services.Count(s => s.Pending);
        ServiceSummary = $"{list.Count} of {_services.Count} services; {_services.Count(s => s.State == ServiceState.Running)} running" + (stuck > 0 ? $"; {stuck} stuck" : string.Empty);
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
        if (_service == null || targets.Count == 0)
        {
            StatusMessage = "Select one or more services first.";
            return;
        }

        var verb = restart ? "Restart" : force ? "Force stop" : "Stop";
        var list = string.Join("\n", targets.Take(15).Select(s => $"• {s.DisplayName} ({s.Name})")) + (targets.Count > 15 ? $"\n• ... and {targets.Count - 15} more" : string.Empty);
        var warning = force ? "\n\nForce stop ends the process of a service that does not stop in time (only when it hosts no other service)." : string.Empty;
        if (!Confirm($"{verb} services", $"{verb} {targets.Count} service(s)? Programs that use them may stop working until they start again.\n\n{list}{warning}"))
        {
            return;
        }

        IsBusy = true;
        try
        {
            var results = new List<ProcessActionResult>();
            var n = 0;
            foreach (var s in targets)
            {
                StatusMessage = $"{verb}: {++n} of {targets.Count}: {s.DisplayName}";
                results.Add(restart ? await _service.RestartServiceAsync(s.Name) : await _service.StopServiceAsync(s.Name, force));
            }

            StatusMessage = $"{verb}: {results.Count(r => r.Succeeded)} of {results.Count} done." + string.Concat(results.Where(r => !r.Succeeded).Take(3).Select(r => " " + r.Message));
        }
        finally
        {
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
            if (root.TryGetProperty("autoThreshold", out var t) && t.TryGetInt32(out var threshold) && threshold is >= 1 and <= 90)
            {
                _autoThreshold = threshold;
            }

            if (root.TryGetProperty("autoClean", out var a) && a.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                IsAutoClean = a.GetBoolean();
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
            File.WriteAllText(_settingsFile, JsonSerializer.Serialize(new { autoClean = IsAutoClean, autoThreshold = AutoThreshold }));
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

public sealed class ProcessRow
{
    public ProcessRow(ProcessEntry entry) => Entry = entry;

    public ProcessEntry Entry { get; }

    public string Name => Entry.Name;

    public string Description => Entry.Description ?? Entry.WindowTitle ?? string.Empty;

    public int Id => Entry.Id;

    public string PrivateText => MemoryCleanerViewModel.Size(Entry.PrivateBytes);

    public string WorkingSetText => MemoryCleanerViewModel.Size(Entry.WorkingSet);

    public string CpuText => Entry.CpuPercent > 0 ? $"{Entry.CpuPercent:0.0}%" : "0";

    public string Status => string.Join(", ", new[]
    {
        Entry.NotResponding ? "Not responding" : null,
        Entry.Suspended ? "Suspended" : null,
        Entry.EfficiencyMode ? "Efficiency mode" : null,
        Entry.Critical ? "Windows needs it" : null,
        Entry.SessionId == 0 && !Entry.Critical ? "System" : null,
    }.Where(s => s != null));

    public string ServicesText => string.Join(", ", Entry.Services);

    public string Tooltip => $"{Entry.Path ?? Entry.Name}\nStarted {Entry.Started:g}, {Entry.Threads} threads, {Entry.Handles:N0} handles" +
        (Entry.Services.Count > 0 ? $"\nServices: {ServicesText}" : string.Empty);
}

public sealed class ServiceRow
{
    public ServiceRow(ServiceEntry entry) => Entry = entry;

    public ServiceEntry Entry { get; }

    public string DisplayName => Entry.DisplayName;

    public string Name => Entry.Name;

    public string StateText => Entry.State switch
    {
        ServiceState.StartPending => "Starting (stuck?)",
        ServiceState.StopPending => "Stopping (stuck?)",
        ServiceState.PausePending => "Pausing",
        ServiceState.ContinuePending => "Resuming",
        _ => Entry.State.ToString(),
    };

    public string StartType => Entry.StartType;

    public string ProcessText => Entry.ProcessId == 0 ? string.Empty : Entry.SharedProcess ? $"{Entry.ProcessId} (shared)" : Entry.ProcessId.ToString();

    public string MemoryText => Entry.HostMemory == 0 ? string.Empty : MemoryCleanerViewModel.Size(Entry.HostMemory);

    public string Tooltip => Entry.Description ?? Entry.DisplayName;
}
