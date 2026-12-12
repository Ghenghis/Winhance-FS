using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Common.Interfaces;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>
/// 2.3 (plan Z17, C11, G15): the Automatic page. Every automatic feature with what it does, its last result and a
/// switch; one pause for all background work (for an hour, or until resumed); "Run now" for the features that can
/// be asked to run at once.
/// </summary>
public sealed partial class AutomaticViewModel : ObservableObject
{
    /// <summary>The timed pause offered on the page.</summary>
    public static readonly TimeSpan PauseLength = TimeSpan.FromHours(1);

    private readonly IAutomaticFeatures _features;
    private readonly IBackgroundWork? _work;
    private readonly Action<Action> _dispatch;
    private readonly Func<DateTime> _utcNow;
    private readonly Dictionary<string, Func<Task>> _runNow = new(StringComparer.Ordinal);

    [ObservableProperty]
    private string _pauseState = string.Empty;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private string _detailsTitle = string.Empty;

    /// <summary>Plan G15: "Show tray icon" (on unless turned off).</summary>
    [ObservableProperty]
    private bool _showTrayIcon = true;

    private bool _readingTray;

    public AutomaticViewModel(
        IAutomaticFeatures features,
        IBackgroundWork? work = null,
        ISelfMaintenanceService? maintenance = null,
        IDriveHealthService? health = null,
        Action<Action>? dispatch = null,
        Func<DateTime>? utcNow = null)
    {
        _features = features ?? throw new ArgumentNullException(nameof(features));
        _work = work;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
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

        if (maintenance != null)
        {
            _runNow[AutomaticFeatureIds.SelfMaintenance] = () => maintenance.RunNowAsync();
        }

        if (health != null)
        {
            _runNow[AutomaticFeatureIds.HealthWatch] = () => health.CheckNowAsync();
            health.Changed += (_, _) => _dispatch(() => RefreshHealth(health));
            RefreshHealth(health);
        }

        foreach (var f in _features.All)
        {
            Features.Add(new AutomaticFeatureRow(this, f, _runNow.ContainsKey(f.Id)));
        }

        _features.Changed += (_, _) => _dispatch(Refresh);
        if (_work != null)
        {
            _work.Changed += (_, _) => _dispatch(RefreshPause);
        }

        Refresh();
    }

    public ObservableCollection<AutomaticFeatureRow> Features { get; } = new();

    /// <summary>One line per disk from the last health check (plan Z16).</summary>
    public ObservableCollection<string> Disks { get; } = new();

    [RelayCommand]
    private void PauseForAnHour() => _features.PauseFor(PauseLength);

    [RelayCommand]
    private void PauseUntilResumed() => _features.PauseUntilResumed();

    [RelayCommand]
    private void Resume() => _features.ResumeAll();

    /// <summary>Re-reads every row (switches can change elsewhere, e.g. in Settings or the Memory Cleaner).</summary>
    public void Refresh()
    {
        var all = _features.All.ToDictionary(f => f.Id, StringComparer.Ordinal);
        foreach (var row in Features)
        {
            if (all.TryGetValue(row.Id, out var info))
            {
                row.Update(info, _utcNow());
            }
        }

        _readingTray = true;
        try
        {
            ShowTrayIcon = _features.IsOn(AutomaticFeatureIds.TrayIcon);
        }
        finally
        {
            _readingTray = false;
        }

        RefreshPause();
    }

    partial void OnShowTrayIconChanged(bool value)
    {
        if (!_readingTray)
        {
            _features.SetOn(AutomaticFeatureIds.TrayIcon, value);
        }
    }

    internal void SetOn(string id, bool on) => _features.SetOn(id, on);

    internal async Task RunNowAsync(AutomaticFeatureRow row)
    {
        if (!_runNow.TryGetValue(row.Id, out var run))
        {
            return;
        }

        row.IsRunning = true;
        try
        {
            await run().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _features.Report(row.Id, $"Run by hand failed: {ex.Message}");
        }
        finally
        {
            row.IsRunning = false;
        }
    }

    private void RefreshPause()
    {
        var until = _features.PausedUntil;
        var byUser = _work?.IsPausedByUser == true;
        var heldFor = byUser ? null : _work?.HeldFor;
        IsPaused = until != null || byUser || heldFor != null;
        PauseState = until is { } u
            ? string.Format(CultureInfo.CurrentCulture, "Paused until {0:t}; everything carries on by itself after that.", u.ToLocalTime())
            : byUser
                ? "Paused until you resume (or until Winhance starts again)."
                : heldFor != null
                    ? $"Held while {heldFor} is in front; it carries on by itself after."
                    : "Running. Everything below works by itself, with no window or question.";
    }

    private void RefreshHealth(IDriveHealthService health)
    {
        Disks.Clear();
        foreach (var disk in health.Current.Disks)
        {
            Disks.Add(DriveHealthText.Line(disk));
        }

        DetailsTitle = Disks.Count == 0 ? string.Empty : "Drives at the last health check";
    }

    /// <summary>"just now", "5 min ago", "3 h ago", "yesterday 14:02", or the date.</summary>
    internal static string Ago(DateTime? ranUtc, DateTime nowUtc)
    {
        if (ranUtc is not { } ran)
        {
            return "not run yet";
        }

        var span = nowUtc - ran;
        var local = ran.ToLocalTime();
        if (span < TimeSpan.FromMinutes(1))
        {
            return "just now";
        }

        if (span < TimeSpan.FromHours(1))
        {
            return $"{(int)span.TotalMinutes} min ago";
        }

        if (span < TimeSpan.FromHours(12))
        {
            return $"{(int)span.TotalHours} h ago";
        }

        return local.Date == nowUtc.ToLocalTime().Date.AddDays(-1)
            ? string.Format(CultureInfo.CurrentCulture, "yesterday {0:t}", local)
            : local.Date == nowUtc.ToLocalTime().Date
                ? string.Format(CultureInfo.CurrentCulture, "today {0:t}", local)
                : string.Format(CultureInfo.CurrentCulture, "{0:d}", local);
    }
}

/// <summary>A feature's row on the Automatic page.</summary>
public sealed partial class AutomaticFeatureRow : ObservableObject
{
    private readonly AutomaticViewModel _owner;
    private bool _updating;

    [ObservableProperty]
    private bool _isOn;

    [ObservableProperty]
    private string _lastResult = string.Empty;

    [ObservableProperty]
    private string _lastRun = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunNowCommand))]
    private bool _isRunning;

    internal AutomaticFeatureRow(AutomaticViewModel owner, AutomaticFeatureInfo info, bool canRunNow)
    {
        _owner = owner;
        Id = info.Id;
        Name = info.Name;
        What = info.What;
        Where = info.Where == "This page" ? string.Empty : "Results: " + info.Where;
        CanRunNow = canRunNow;
    }

    public string Id { get; }

    public string Name { get; }

    public string What { get; }

    public string Where { get; }

    public bool CanRunNow { get; }

    internal void Update(AutomaticFeatureInfo info, DateTime nowUtc)
    {
        _updating = true;
        try
        {
            IsOn = info.IsOn;
        }
        finally
        {
            _updating = false;
        }

        LastResult = info.LastResult ?? (info.IsOn ? "Nothing yet: it has not run since it was turned on." : "Off.");
        LastRun = AutomaticViewModel.Ago(info.LastRun, nowUtc);
    }

    partial void OnIsOnChanged(bool value)
    {
        if (!_updating)
        {
            _owner.SetOn(Id, value);
        }
    }

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RunNow() => _owner.RunNowAsync(this);

    private bool CanRun() => CanRunNow && !IsRunning;
}
