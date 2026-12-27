using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Common.Helpers;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>
/// What a page is doing for the user, for every page in the same place: its own words, its own percentage when it has
/// one, the time left, and whether it works or stopped. Pages need nothing for it: their "is busy", status and
/// progress properties are followed, and each real change of them counts as news.
/// </summary>
public sealed partial class PageWorkViewModel : ObservableObject
{
    /// <summary>Work shorter than this is over before anybody could read about it.</summary>
    internal static readonly TimeSpan ShownAfter = TimeSpan.FromSeconds(1.5);

    private static readonly string[] BusyNames = ["IsBusy", "IsRunning", "IsBuilding", "IsScanning", "IsSearching", "IsLoading"];
    private static readonly string[] TextNames = ["ProgressText", "StatusMessage", "Status", "StatusText"];
    private static readonly string[] ShareNames = ["Progress", "ProgressValue", "Percent"];
    private static readonly ConcurrentDictionary<Type, Shape?> Shapes = new();
    private static PageWorkViewModel? _current;
    private static bool _registered;

    private readonly ConditionalWeakTable<object, object> _known = new();
    private readonly List<Running> _running = new();
    private readonly LiveStatsViewModel? _liveStats;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isSpinning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullText))]
    private string _title = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FullText))]
    private string _detail = string.Empty;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isIndeterminate = true;

    [ObservableProperty]
    private string _pulse = string.Empty;

    [ObservableProperty]
    private bool _isStopped;

    public PageWorkViewModel(LiveStatsViewModel? liveStats = null)
    {
        _liveStats = liveStats;
        if (liveStats != null)
        {
            // A question that waits for the user's answer is not a stop.
            liveStats.Sampled += load => Beat(Now(), load.OwnWork || ComponentDispatcher.IsThreadModal);
        }
    }

    public string FullText => $"{Title}  {Detail}".Trim();

    public bool IsRunning => true;

    public bool IsPaused => false;

    /// <summary>Gets a value indicating whether the strip has a Pause button: a page's work is stopped on the page.</summary>
    public bool CanPause => false;

    public string PauseLabel => string.Empty;

    public string PauseHint => string.Empty;

    public IRelayCommand? TogglePauseCommand => null;

    internal Func<TimeSpan> Now { get; set; } = () => Stopwatch.GetElapsedTime(0);

    /// <summary>Follows every page of the app from the moment it is shown.</summary>
    public void FollowPages()
    {
        _current = this;
        if (_registered)
        {
            return;
        }

        _registered = true;
        EventManager.RegisterClassHandler(typeof(UserControl), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((sender, _) =>
        {
            if (((FrameworkElement)sender).DataContext is INotifyPropertyChanged page)
            {
                _current?.Follow(page);
            }
        }));
    }

    internal void Follow(INotifyPropertyChanged page)
    {
        // These have a place of their own.
        if (page is PageWorkViewModel or BackgroundStatusViewModel or MainViewModel or LiveStatsViewModel || _known.TryGetValue(page, out _))
        {
            return;
        }

        _known.Add(page, page);
        if (Shapes.GetOrAdd(page.GetType(), Shape.Of) is not { } shape)
        {
            return;
        }

        page.PropertyChanged += (sender, _) => OnChanged(sender!, shape);
        OnChanged(page, shape);
    }

    /// <summary>Once a second.</summary>
    internal void Beat(TimeSpan now, bool ownWork)
    {
        Running? first;
        PulseReading? reading = null;
        lock (_running)
        {
            foreach (var one in _running)
            {
                one.Reading = one.Pulse.Look(now, ownWork);
            }

            // Of several, one that stopped is the one to know about; else the one that has run longest.
            first = _running.Where(r => r.Reading!.Elapsed >= ShownAfter).OrderByDescending(r => r.Reading!.State == PulseState.Stopped).ThenByDescending(r => r.Reading!.Elapsed).FirstOrDefault();
            reading = first?.Reading;
        }

        if (first == null || reading == null)
        {
            (IsVisible, IsSpinning, IsStopped) = (false, false, false);
            return;
        }

        var share = first.Shape.ShareOf(first.Page);
        var text = first.Shape.TextOf(first.Page);
        IsStopped = reading.State == PulseState.Stopped;
        IsSpinning = !IsStopped && BackgroundStatusViewModel.AnimationsOn();
        IsIndeterminate = share == null && !IsStopped;
        Progress = (share ?? 0) * 100;
        Title = string.IsNullOrWhiteSpace(text) ? "Working" : text.ReplaceLineEndings(" ");
        Detail = _running.Count > 1 ? $"(+{_running.Count - 1} more)" : string.Empty;
        Pulse = PulseText.Of(reading, share);
        IsVisible = true;
    }

    private void OnChanged(object page, Shape shape)
    {
        var busy = shape.IsBusy(page);
        lock (_running)
        {
            var one = _running.Find(r => ReferenceEquals(r.Page, page));
            if (busy && one == null)
            {
                one = new Running(page, shape, new WorkPulse(Now()));
                _running.Add(one);
            }
            else if (!busy && one != null)
            {
                _running.Remove(one);
            }

            if (busy)
            {
                one!.Pulse.Report(Now(), shape.ShareOf(page));
            }

            if (_liveStats != null)
            {
                _liveStats.WatchHelpers = _running.Count > 0;
            }
        }
    }

    private sealed class Running(object page, Shape shape, WorkPulse pulse)
    {
        public object Page { get; } = page;

        public Shape Shape { get; } = shape;

        public WorkPulse Pulse { get; } = pulse;

        public PulseReading? Reading { get; set; }
    }

    private sealed class Shape(PropertyInfo[] busy, PropertyInfo[] text, PropertyInfo? share)
    {
        public static Shape? Of(Type type)
        {
            var busy = Named(type, BusyNames, typeof(bool));
            return busy.Length == 0 ? null : new Shape(busy, Named(type, TextNames, typeof(string)), Named(type, ShareNames, typeof(double)).FirstOrDefault());
        }

        public bool IsBusy(object page) => Array.Exists(busy, p => (bool)p.GetValue(page)!);

        public string? TextOf(object page) => text.Select(p => (string?)p.GetValue(page)).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));

        /// <summary>0 to 1; nothing at 0, because pages keep 0 while they cannot tell yet.</summary>
        public double? ShareOf(object page) => share?.GetValue(page) is double value and > 0 ? Math.Min(1, value / 100) : null;

        private static PropertyInfo[] Named(Type type, string[] names, Type of) =>
            names.Select(n => type.GetProperty(n, BindingFlags.Instance | BindingFlags.Public)).Where(p => p?.PropertyType == of && p.CanRead).ToArray()!;
    }
}

/// <summary>Says in a few words how a task is doing.</summary>
internal static class PulseText
{
    public static string Of(PulseReading reading, double? done)
    {
        var share = done is { } p ? $"{Math.Floor(Math.Clamp(p, 0, 1) * 100):0} % · " : string.Empty;
        return reading.State switch
        {
            PulseState.Stopped => share + $"no progress for {WorkPulse.About(reading.Quiet)}; it may have stopped",
            PulseState.Busy => share + $"a hard part, still working ({WorkPulse.About(reading.Quiet)})",
            _ => reading.Remaining is { } left ? share + $"{WorkPulse.About(left)} left" : share + $"working for {WorkPulse.About(reading.Elapsed)}",
        };
    }
}
