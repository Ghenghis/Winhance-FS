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

namespace Winhance.Infrastructure.Features.Common.Services;

/// <summary>Timings of <see cref="ForegroundWatchService"/>; tests use short ones.</summary>
/// <param name="Poll">How often the window in front is looked at.</param>
/// <param name="EnterAfter">How long a game must stay in front before work is held.</param>
/// <param name="LeaveAfter">How long it must be gone before work carries on (alt-tab and back does not count).</param>
public sealed record ForegroundBoostTimings(TimeSpan Poll, TimeSpan EnterAfter, TimeSpan LeaveAfter)
{
    /// <summary>Every 2 s; held after 5 s in front; released 15 s after it left.</summary>
    public static ForegroundBoostTimings Default { get; } = new(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15));
}

/// <summary>What is in front at one moment (read by <see cref="IForegroundSource"/>).</summary>
/// <param name="ProcessId">The process that owns the window in front.</param>
/// <param name="ProcessName">Its file name ("game.exe"), or empty when it could not be read.</param>
/// <param name="ProcessPath">Its full path, or null when it could not be read.</param>
/// <param name="Description">The program file's description ("Cyberpunk 2077"), or null.</param>
/// <param name="NotificationState">What <c>SHQueryUserNotificationState</c> returned (QUNS_*), 0 when unknown.</param>
/// <param name="CoversMonitor">Whether the window covers its whole monitor.</param>
/// <param name="HasCaption">Whether the window has a title bar.</param>
/// <param name="IsShell">Whether the window is the desktop or the taskbar.</param>
internal sealed record ForegroundSample(
    int ProcessId,
    string ProcessName,
    string? ProcessPath,
    string? Description,
    int NotificationState,
    bool CoversMonitor,
    bool HasCaption,
    bool IsShell);

/// <summary>Reads what is in front; tests use a fake.</summary>
internal interface IForegroundSource
{
    /// <summary>The window in front now, or null when there is none.</summary>
    ForegroundSample? Read();
}

/// <summary>
/// Decides when a game counts as in front: only after it stayed there for <c>enter</c>, and it counts as gone only
/// after <c>leave</c> without one, so short switches do not flap.
/// </summary>
internal sealed class ForegroundHysteresis(TimeSpan enter, TimeSpan leave)
{
    private DateTime? _heavySince;
    private DateTime? _lightSince;

    /// <summary>Gets the program that counts as in front, or null.</summary>
    public ForegroundProgram? Current { get; private set; }

    /// <summary>Takes what was seen at <paramref name="now"/> (null: nothing heavy); true when <see cref="Current"/> changed.</summary>
    public bool Update(DateTime now, ForegroundProgram? seen)
    {
        if (Current == null)
        {
            if (seen == null)
            {
                _heavySince = null;
                return false;
            }

            _heavySince ??= now;
            if (now - _heavySince < enter)
            {
                return false;
            }

            Current = seen;
            _heavySince = null;
            _lightSince = null;
            return true;
        }

        if (seen != null)
        {
            _lightSince = null;
            if (seen.ProcessId == Current.ProcessId && seen.Name == Current.Name)
            {
                return false;
            }

            // Another game or heavy program came to the front: still held, under its name.
            Current = seen;
            return true;
        }

        _lightSince ??= now;
        if (now - _lightSince < leave)
        {
            return false;
        }

        Current = null;
        _lightSince = null;
        return true;
    }
}

/// <summary>
/// 2.2 (plan Z11, G9, G13): foreground boost. While a game or another heavy full-screen program is in front,
/// Winhance's own background work (index updates, content updates, the 2.1 watchers) is held through
/// <see cref="IBackgroundWork"/>, and carries on when the program leaves. A pause the user made is never undone,
/// and Resume in the status strip ends a hold until that program leaves. Other programs' priorities are not changed
/// (that belongs to Autopilot rules). Silent: no window, no question, a log line when a hold starts or ends.
/// Detection: Windows' notification state (full-screen Direct3D, presentation mode, busy), a window that covers its
/// monitor without a title bar, and programs run from a game library folder. <c>WINHANCE_FOREGROUND_BOOST=0</c>
/// turns it off; <c>WINHANCE_FOREGROUND_BOOST_FILE</c> moves its settings file.
/// </summary>
public sealed class ForegroundWatchService : IForegroundBoost, IHostedService, IDisposable
{
    // SHQueryUserNotificationState results.
    internal const int QunsNotPresent = 1;
    internal const int QunsBusy = 2;
    internal const int QunsRunningD3DFullScreen = 3;
    internal const int QunsPresentationMode = 4;

    /// <summary>Folders games are installed in by their stores (a launcher's own folder is left out below).</summary>
    private static readonly string[] GameFolders =
    {
        @"\steamapps\common\",
        @"\Epic Games\",
        @"\XboxGames\",
        @"\ModifiableWindowsApps\",
        @"\GOG Games\",
        @"\GOG Galaxy\Games\",
        @"\Riot Games\",
        @"\Ubisoft Game Launcher\games\",
        @"\EA Games\",
        @"\Origin Games\",
        @"\Battle.net\Games\",
    };

    /// <summary>Launchers and stores: not games themselves, even when they sit in a game folder.</summary>
    private static readonly HashSet<string> Launchers = new(StringComparer.OrdinalIgnoreCase)
    {
        "steam.exe", "steamwebhelper.exe", "EpicGamesLauncher.exe", "EpicWebHelper.exe", "RiotClientServices.exe",
        "RiotClientUx.exe", "RiotClientUxRender.exe", "GalaxyClient.exe", "Battle.net.exe", "EADesktop.exe",
        "EALauncher.exe", "Origin.exe", "upc.exe", "UbisoftConnect.exe", "XboxPcApp.exe", "XboxApp.exe",
    };

    /// <summary>Windows' own screens (sign-in, lock, Start, search): never a game.</summary>
    private static readonly HashSet<string> Shell = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "LockApp.exe", "LogonUI.exe", "ShellExperienceHost.exe", "StartMenuExperienceHost.exe",
        "SearchHost.exe", "SearchApp.exe", "TextInputHost.exe", "dwm.exe", "ShellHost.exe", "SnippingTool.exe",
        "ScreenClippingHost.exe",
    };

    private readonly IBackgroundWork? _work;
    private readonly ILogService? _log;
    private readonly IForegroundSource _source;
    private readonly ForegroundBoostTimings _timings;
    private readonly Func<DateTime> _clock;
    private readonly int _ownProcessId;
    private readonly string _settingsFile;
    private readonly ForegroundHysteresis _hysteresis;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private bool _holds;
    private bool _holding;
    private bool _userResumed;

    // The program the user resumed background work for: another one coming to the front is held again.
    private ForegroundProgram? _resumedFor;
    private bool _readFailed;
    private Task? _loop;
    private int _disposed;

    public ForegroundWatchService(IBackgroundWork? work, ILogService? log = null, string? settingsFile = null)
        : this(work, log, settingsFile, null, null, null, null)
    {
    }

    internal ForegroundWatchService(
        IBackgroundWork? work,
        ILogService? log,
        string? settingsFile,
        IForegroundSource? source,
        ForegroundBoostTimings? timings,
        Func<DateTime>? clock,
        int? ownProcessId)
    {
        _work = work;
        _log = log;
        _source = source ?? new SystemForegroundSource();
        _timings = timings ?? ForegroundBoostTimings.Default;
        _clock = clock ?? (() => DateTime.UtcNow);
        _ownProcessId = ownProcessId ?? Environment.ProcessId;
        _settingsFile = settingsFile ?? DefaultSettingsFile();
        _hysteresis = new ForegroundHysteresis(_timings.EnterAfter, _timings.LeaveAfter);
        _holds = LoadHolds();
    }

    public event EventHandler? Changed;

    /// <summary>Gets <c>WINHANCE_FOREGROUND_BOOST=0</c>: tests and UI sweeps turn the watch off.</summary>
    public static bool Enabled => Environment.GetEnvironmentVariable("WINHANCE_FOREGROUND_BOOST") is not "0";

    public bool IsHeavyInFront => Program != null;

    public ForegroundProgram? Program
    {
        get
        {
            lock (_gate)
            {
                return _hysteresis.Current;
            }
        }
    }

    public bool HoldsBackgroundWork
    {
        get
        {
            lock (_gate)
            {
                return _holds;
            }
        }
    }

    /// <summary>Gets the file the switch is saved in.</summary>
    internal string SettingsFilePath => _settingsFile;

    /// <summary>Gets whether background work is held by this watch now.</summary>
    public bool IsHolding
    {
        get
        {
            lock (_gate)
            {
                return _holding;
            }
        }
    }

    public bool SetHoldsBackgroundWork(bool on)
    {
        lock (_gate)
        {
            if (_holds == on)
            {
                return true;
            }

            _holds = on;
            ApplyHold();
        }

        _log?.Log(LogLevel.Info, on ? "Background work is held while a game is in front." : "Background work is no longer held while a game is in front.");
        try
        {
            SettingsFile.Save(_settingsFile, JsonSerializer.Serialize(new Saved { HoldBackgroundWork = on }));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Could not save the foreground boost setting ({ex.Message}); it applies until Winhance closes.");
            return false;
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

        lock (_gate)
        {
            if (_holding)
            {
                _holding = false;
                _work?.Release();
            }
        }
    }

    /// <summary>
    /// Whether <paramref name="sample"/> is a game or heavy program, and why; null when it is not (nothing in front,
    /// Winhance itself, Windows' own screens, the lock screen, an ordinary window).
    /// </summary>
    internal static ForegroundProgram? Classify(ForegroundSample? sample, int ownProcessId)
    {
        if (sample == null || sample.ProcessId == ownProcessId || sample.ProcessId <= 4 || sample.IsShell
            || sample.NotificationState == QunsNotPresent || Shell.Contains(sample.ProcessName))
        {
            return null;
        }

        ForegroundReason? reason = sample.NotificationState switch
        {
            QunsRunningD3DFullScreen => ForegroundReason.FullScreenGame,
            QunsPresentationMode => ForegroundReason.Presentation,
            _ when IsGameLibraryProgram(sample.ProcessPath, sample.ProcessName) => ForegroundReason.GameLibrary,
            _ when sample.CoversMonitor && !sample.HasCaption => ForegroundReason.FullScreen,
            QunsBusy => ForegroundReason.FullScreen,
            _ => null,
        };
        return reason is { } r ? new ForegroundProgram(NameOf(sample), sample.ProcessName, sample.ProcessId, r) : null;
    }

    /// <summary>Whether a program runs from a store's game folder (and is not a launcher).</summary>
    internal static bool IsGameLibraryProgram(string? path, string processName)
    {
        if (string.IsNullOrEmpty(path) || Launchers.Contains(processName) || Launchers.Contains(Path.GetFileName(path)))
        {
            return false;
        }

        if (path.Contains(@"\Epic Games\Launcher\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\Riot Games\Riot Client\", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return GameFolders.Any(f => path.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Looks once at what is in front and holds or releases background work. The loop calls it every
    /// <see cref="ForegroundBoostTimings.Poll"/>; tests call it with their own clock.</summary>
    internal void Step()
    {
        ForegroundSample? sample;
        try
        {
            sample = _source.Read();
            _readFailed = false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!_readFailed)
            {
                _log?.Log(LogLevel.Warning, "Could not read the window in front; treated as nothing heavy", ex);
            }

            _readFailed = true;
            sample = null;
        }

        var seen = Classify(sample, _ownProcessId);
        ForegroundProgram? before;
        ForegroundProgram? after;
        bool changed;
        lock (_gate)
        {
            before = _hysteresis.Current;
            changed = _hysteresis.Update(_clock(), seen);
            after = _hysteresis.Current;
            ApplyHold();
        }

        if (!changed)
        {
            return;
        }

        if (after != null && before == null)
        {
            _log?.Log(LogLevel.Info, $"A game or heavy program is in front: {after.Name} ({after.ProcessName}, {after.Reason}).");
        }
        else if (after == null)
        {
            _log?.Log(LogLevel.Info, $"{before?.Name} is no longer in front.");
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Holds background work while a heavy program is in front and the switch is on; releases it
    /// otherwise. A Resume by the user during a hold ends it until that program leaves. Called under the lock.</summary>
    private void ApplyHold()
    {
        if (_work == null)
        {
            return;
        }

        var program = _hysteresis.Current;
        if (program == null || (_userResumed && _resumedFor is { } resumed && (resumed.ProcessId != program.ProcessId || resumed.Name != program.Name)))
        {
            _userResumed = false;
            _resumedFor = null;
        }

        if (program != null && _holding && _work.HeldFor == null)
        {
            _userResumed = true;
            _resumedFor = program;
            _holding = false;
            _log?.Log(LogLevel.Info, $"Background work resumed by the user while {program.Name} is in front; not held again until it leaves.");
        }

        if (program != null && _holds && !_userResumed)
        {
            if (_work.HeldFor != program.Name)
            {
                _work.Hold(program.Name);
            }

            _holding = true;
        }
        else if (_holding)
        {
            _holding = false;
            _work.Release();
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(_timings.Poll, ct).ConfigureAwait(false);
                Step();
            }
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
        catch (Exception ex)
        {
            _log?.Log(LogLevel.Error, "The foreground boost stopped", ex);
        }
    }

    private bool LoadHolds()
    {
        try
        {
            return SettingsFile.Load(_settingsFile, j => JsonSerializer.Deserialize<Saved>(j), _log)?.HoldBackgroundWork ?? true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Log(LogLevel.Warning, $"Could not read the foreground boost setting ({ex.Message}); it is on.");
            return true;
        }
    }

    private static string DefaultSettingsFile() =>
        Environment.GetEnvironmentVariable("WINHANCE_FOREGROUND_BOOST_FILE") is { Length: > 0 } file
            ? file
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Winhance", "foreground-boost.json");

    private static string NameOf(ForegroundSample sample)
    {
        if (!string.IsNullOrWhiteSpace(sample.Description))
        {
            return sample.Description.Trim();
        }

        var name = Path.GetFileNameWithoutExtension(sample.ProcessName);
        return string.IsNullOrWhiteSpace(name) ? $"process {sample.ProcessId}" : name;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _stop.Cancel();
        _stop.Dispose();
    }

    private sealed class Saved
    {
        public bool HoldBackgroundWork { get; set; } = true;
    }
}
