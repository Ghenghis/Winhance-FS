using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.AdvancedTools.Interfaces;
using Winhance.Core.Features.Common.Enums;
using Winhance.Core.Features.Common.Helpers;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.Infrastructure.Features.AdvancedTools.Services;

/// <summary>
/// Plan G8: see <see cref="IServiceOptimizer"/>. What it saw and what it changed are kept in
/// <c>service-optimizer.json</c> in the app's data folder, saved through <see cref="SettingsFile"/>; the record of a
/// change is saved before the change is made, so a crash in between still leaves the original to revert to.
/// </summary>
public sealed class ServiceOptimizer : IServiceOptimizer, IDisposable
{
    /// <summary>How often service use is noted.</summary>
    public static readonly TimeSpan SampleEvery = TimeSpan.FromHours(1);

    /// <summary>The idle period proposals use by default: three weeks.</summary>
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromDays(21);

    /// <summary>
    /// Services Windows needs to start, sign in, reach the network, stay protected, update or install anything. Never
    /// proposed or changed, whatever the knowledge base or the watch says (the knowledge base's "never stop" ones are
    /// excluded as well).
    /// </summary>
    public static readonly IReadOnlySet<string> ProtectedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "AppIDSvc", "Appinfo", "AppXSvc", "AudioEndpointBuilder", "Audiosrv", "BFE", "BrokerInfrastructure", "camsvc",
        "CoreMessagingRegistrar", "CryptSvc", "DcomLaunch", "Dhcp", "DispBrokerDesktopSvc", "Dnscache", "DPS",
        "EventLog", "EventSystem", "FontCache", "gpsvc", "iphlpsvc", "KeyIso", "LanmanServer", "LanmanWorkstation",
        "LSM", "mpssvc", "MsMpEng", "netprofm", "NgcCtnrSvc", "NgcSvc", "NlaSvc", "nsi", "PlugPlay", "Power",
        "ProfSvc", "RpcEptMapper", "RpcSs", "SamSs", "Schedule", "SecurityHealthService", "SENS", "Sense",
        "ShellHWDetection", "sppsvc", "StateRepository", "SystemEventsBroker", "TextInputManagementService", "Themes",
        "TimeBrokerSvc", "TokenBroker", "TrustedInstaller", "UserManager", "UsoSvc", "VaultSvc", "WaaSMedicSvc",
        "Wcmsvc", "WdNisSvc", "WinDefend", "WinHttpAutoProxySvc", "Winmgmt", "WlanSvc", "wscsvc", "WSearch",
        "wuauserv", "WpnService", "WpnUserService", "cbdhsvc", "BITS", "msiserver", "seclogon", "SgrmBroker",
        "W32Time", "EFS", "DeviceInstall", "DsmSvc", "PcaSvc", "Netlogon", "WinRM", "TermService", "MpsSvc",
    };

    private readonly IServiceStartController _controller;
    private readonly IRestorePointMaker _restorePoints;
    private readonly IProgramKnowledgeService _knowledge;
    private readonly ILogService? _log;
    private readonly Func<DateTime> _utcNow;
    private readonly string _file;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _oneAtATime = new(1, 1);
    private readonly Dictionary<string, UsageEntry> _usage = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ServiceStartChange> _changes = new();
    private DateTime? _watchedSince;
    private Timer? _timer;

    public ServiceOptimizer(
        IServiceStartController controller,
        IRestorePointMaker restorePoints,
        IProgramKnowledgeService? knowledge = null,
        ILogService? log = null,
        string? stateFile = null,
        Func<DateTime>? utcNow = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _restorePoints = restorePoints ?? throw new ArgumentNullException(nameof(restorePoints));
        _knowledge = knowledge ?? ProgramKnowledgeService.Shared;
        _log = log;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _file = stateFile ?? DefaultFile;
        Load();
    }

    /// <summary>Gets <c>service-optimizer.json</c> in the app's data folder.</summary>
    public static string DefaultFile => AppDataPaths.InRoot("service-optimizer.json");

    public string StateFile => _file;

    public bool IsWatching => _timer != null;

    public DateTime? WatchedSinceUtc
    {
        get
        {
            lock (_gate)
            {
                return _watchedSince;
            }
        }
    }

    public IReadOnlyList<ServiceUsage> Usage
    {
        get
        {
            lock (_gate)
            {
                return _usage.Values.Select(u => new ServiceUsage(u.Name, u.FirstSeenUtc, u.LastRunningUtc, u.LastWorkedUtc)).ToList();
            }
        }
    }

    public IReadOnlyList<ServiceStartChange> Changes
    {
        get
        {
            lock (_gate)
            {
                return _changes.ToList();
            }
        }
    }

    /// <summary>Whether a service may never be proposed or changed: protected, a driver, or "never stop" in the
    /// knowledge base.</summary>
    public bool IsProtected(ServiceConfigInfo service) =>
        service.IsDriver
        || ProtectedServices.Contains(BaseName(service.Name))
        || _knowledge.DescribeService(service.Name, service.DisplayName, service.Description).Verdict == SafetyVerdict.Never;

    public void Start()
    {
        lock (_gate)
        {
            _timer ??= new Timer(_ => _ = SampleQuietlyAsync(), null, TimeSpan.FromMinutes(2), SampleEvery);
        }
    }

    public void Stop()
    {
        Timer? timer;
        lock (_gate)
        {
            timer = _timer;
            _timer = null;
        }

        timer?.Dispose();
    }

    public void Dispose()
    {
        Stop();
        _oneAtATime.Dispose();
    }

    private async Task SampleQuietlyAsync()
    {
        try
        {
            await SampleAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            _log?.Log(LogLevel.Warning, $"Service optimizer: services could not be read ({ex.Message}).");
        }
    }

    public async Task SampleAsync(CancellationToken cancellationToken = default)
    {
        var services = await _controller.ReadServicesAsync(cancellationToken).ConfigureAwait(false);
        var now = _utcNow();
        lock (_gate)
        {
            _watchedSince ??= now;
            foreach (var s in services)
            {
                if (s.IsDriver)
                {
                    continue;
                }

                var running = s.State == ServiceState.Running;
                if (!_usage.TryGetValue(s.Name, out var u))
                {
                    // First look: what it did before is not known, so nothing counts as work yet.
                    _usage[s.Name] = new UsageEntry
                    {
                        Name = s.Name,
                        FirstSeenUtc = now,
                        LastRunningUtc = running ? now : null,
                        WasRunning = running,
                        LastProcessId = s.ProcessId,
                        LastCpuTicks = s.HostCpuTime?.Ticks,
                    };
                    continue;
                }

                var worked = false;
                if (running)
                {
                    u.LastRunningUtc = now;
                    if (!u.WasRunning || u.LastProcessId != s.ProcessId)
                    {
                        worked = true; // started (again) since the last look
                    }
                    else if (!s.AloneInProcess)
                    {
                        worked = true; // shares its process: its own work cannot be told apart, so it is never called idle
                    }
                    else if (s.HostCpuTime is { } cpu && (u.LastCpuTicks is not { } before || cpu.Ticks > before))
                    {
                        worked = true;
                    }
                }

                if (worked)
                {
                    u.LastWorkedUtc = now;
                }

                u.WasRunning = running;
                u.LastProcessId = s.ProcessId;
                u.LastCpuTicks = s.HostCpuTime?.Ticks;
            }
        }

        Save();
    }

    public async Task<IReadOnlyList<ServiceProposal>> ProposeAsync(TimeSpan idleFor, CancellationToken cancellationToken = default)
    {
        var services = await _controller.ReadServicesAsync(cancellationToken).ConfigureAwait(false);
        var now = _utcNow();
        var list = new List<ServiceProposal>();
        lock (_gate)
        {
            var changed = _changes.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var s in services)
            {
                if (s.StartKind is not (ServiceStartKind.Automatic or ServiceStartKind.AutomaticDelayed)
                    || changed.Contains(s.Name) || IsProtected(s)
                    || !_usage.TryGetValue(s.Name, out var u) || now - u.FirstSeenUtc < idleFor)
                {
                    continue;
                }

                var since = u.LastWorkedUtc ?? u.FirstSeenUtc;
                if (now - since < idleFor)
                {
                    continue;
                }

                var knowledge = _knowledge.DescribeService(s.Name, s.DisplayName, s.Description);
                var days = (int)(now - since).TotalDays;
                var reason = u.LastRunningUtc == null
                    ? $"Starts with Windows but was not running at any look in {days} days."
                    : u.LastWorkedUtc == null
                        ? $"Starts with Windows and has done no work in the {days} days it was watched."
                        : $"Starts with Windows; last did work {days} days ago.";
                list.Add(new ServiceProposal(s.Name, s.DisplayName, s.StartKind, days, reason, knowledge, knowledge.Verdict == SafetyVerdict.Safe));
            }
        }

        return list.OrderByDescending(p => p.Recommended).ThenByDescending(p => p.IdleDays).ThenBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public async Task<ServiceOptimizeResult> ApplyAsync(IReadOnlyList<ServiceProposal> chosen, bool continueWithoutRestorePoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chosen);
        if (chosen.Count == 0)
        {
            return new ServiceOptimizeResult(false, null, Array.Empty<ServiceChangeOutcome>(), "Choose one or more services first.");
        }

        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var point = await _restorePoints.CreateAsync("Winhance-FS: services set to start when needed", cancellationToken).ConfigureAwait(false);
            if (!point.Covered && !continueWithoutRestorePoint)
            {
                return new ServiceOptimizeResult(false, point, Array.Empty<ServiceChangeOutcome>(),
                    $"Nothing was changed: {point.Message}")
                {
                    NeedsConsentWithoutRestorePoint = true,
                };
            }

            // Read again right before changing: only what still starts automatically and is not protected is changed.
            var now = (await _controller.ReadServicesAsync(cancellationToken).ConfigureAwait(false))
                .ToDictionary(s => s.Name, StringComparer.OrdinalIgnoreCase);
            var outcomes = new List<ServiceChangeOutcome>();
            foreach (var p in chosen)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!now.TryGetValue(p.Name, out var s))
                {
                    outcomes.Add(new ServiceChangeOutcome(p.Name, false, $"{p.DisplayName}: no longer installed."));
                    continue;
                }

                if (IsProtected(s))
                {
                    outcomes.Add(new ServiceChangeOutcome(p.Name, false, $"{s.DisplayName}: Windows needs it; left as it is."));
                    continue;
                }

                if (s.StartKind is not (ServiceStartKind.Automatic or ServiceStartKind.AutomaticDelayed))
                {
                    outcomes.Add(new ServiceChangeOutcome(p.Name, false, $"{s.DisplayName}: already starts {Describe(s.StartKind)}; left as it is."));
                    continue;
                }

                var record = new ServiceStartChange(s.Name, s.DisplayName, s.StartKind, ServiceStartKind.Manual, _utcNow());
                lock (_gate)
                {
                    _changes.RemoveAll(c => string.Equals(c.Name, s.Name, StringComparison.OrdinalIgnoreCase));
                    _changes.Add(record);
                }

                Save(); // the original is on disk before the service is touched
                try
                {
                    await _controller.SetStartKindAsync(s.Name, ServiceStartKind.Manual, cancellationToken).ConfigureAwait(false);
                    outcomes.Add(new ServiceChangeOutcome(s.Name, true, $"{s.DisplayName}: starts when needed (was {Describe(s.StartKind)})."));
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or IOException)
                {
                    lock (_gate)
                    {
                        _changes.Remove(record);
                    }

                    Save();
                    outcomes.Add(new ServiceChangeOutcome(s.Name, false, $"{s.DisplayName}: not changed ({ex.Message})."));
                }
            }

            var done = outcomes.Count(o => o.Succeeded);
            var pointText = point.Covered ? point.Message : $"No restore point: {point.Message}";
            _log?.Log(LogLevel.Info, $"Service optimizer: {done} of {chosen.Count} service(s) set to start when needed. {pointText}");
            return new ServiceOptimizeResult(done > 0, point, outcomes,
                $"{done} of {chosen.Count} service(s) now start only when needed. {pointText} Revert all puts every one back.");
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    public async Task<IReadOnlyList<ServiceChangeOutcome>> RevertAllAsync(CancellationToken cancellationToken = default)
    {
        await _oneAtATime.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var outcomes = new List<ServiceChangeOutcome>();
            foreach (var c in Changes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    await _controller.SetStartKindAsync(c.Name, c.Original, cancellationToken).ConfigureAwait(false);
                    lock (_gate)
                    {
                        _changes.Remove(c);
                    }

                    outcomes.Add(new ServiceChangeOutcome(c.Name, true, $"{c.DisplayName}: starts {Describe(c.Original)} again."));
                }
                catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or IOException)
                {
                    outcomes.Add(new ServiceChangeOutcome(c.Name, false, $"{c.DisplayName}: could not be put back ({ex.Message}); still recorded."));
                }
            }

            Save();
            return outcomes;
        }
        finally
        {
            _oneAtATime.Release();
        }
    }

    public static string Describe(ServiceStartKind kind) => kind switch
    {
        ServiceStartKind.Automatic => "automatically",
        ServiceStartKind.AutomaticDelayed => "automatically (delayed)",
        ServiceStartKind.Manual => "when needed",
        ServiceStartKind.Disabled => "never (disabled)",
        ServiceStartKind.Boot or ServiceStartKind.System => "with Windows' kernel",
        _ => "in an unknown way",
    };

    /// <summary>A per-user service's name without its suffix ("WpnUserService_3a1b2" → "WpnUserService").</summary>
    private static string BaseName(string name)
    {
        var i = name.LastIndexOf('_');
        return i > 0 && name.Length - i - 1 is >= 4 and <= 8 && name.AsSpan(i + 1).ToString().All(Uri.IsHexDigit) ? name[..i] : name;
    }

    private void Load()
    {
        var state = SettingsFile.Load(_file, text => JsonSerializer.Deserialize<StateFileData>(text), _log);
        if (state == null)
        {
            return;
        }

        _watchedSince = state.WatchedSinceUtc;
        foreach (var u in state.Usage ?? new List<UsageEntry>())
        {
            if (!string.IsNullOrEmpty(u.Name))
            {
                _usage[u.Name] = u;
            }
        }

        _changes.AddRange((state.Changes ?? new List<ServiceStartChange>()).Where(c => !string.IsNullOrEmpty(c.Name)));
    }

    private void Save()
    {
        string text;
        lock (_gate)
        {
            text = JsonSerializer.Serialize(new StateFileData
            {
                WatchedSinceUtc = _watchedSince,
                Usage = _usage.Values.ToList(),
                Changes = _changes.ToList(),
            });
        }

        try
        {
            SettingsFile.Save(_file, text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Service optimizer: {_file} could not be saved ({ex.Message}).");
        }
    }

    /// <summary>What is saved per service.</summary>
    public sealed class UsageEntry
    {
        public string Name { get; set; } = string.Empty;

        public DateTime FirstSeenUtc { get; set; }

        public DateTime? LastRunningUtc { get; set; }

        public DateTime? LastWorkedUtc { get; set; }

        public bool WasRunning { get; set; }

        public int LastProcessId { get; set; }

        public long? LastCpuTicks { get; set; }
    }

    private sealed class StateFileData
    {
        public DateTime? WatchedSinceUtc { get; set; }

        public List<UsageEntry>? Usage { get; set; }

        public List<ServiceStartChange>? Changes { get; set; }
    }
}
