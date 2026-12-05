using System;
using System.Linq;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.FileManager.Interfaces;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>
/// The status strip under every page: what the app is doing by itself (index updates, repairs), with one button to
/// pause it all (plan C11). Hidden when nothing runs and nothing is paused.
/// </summary>
public sealed partial class BackgroundStatusViewModel : ObservableObject
{
    private readonly IBackgroundWork _work;
    private readonly Action<Action> _dispatch;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private bool _isPaused;

    [ObservableProperty]
    private bool _isRunning;

    [ObservableProperty]
    private bool _isSpinning;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private bool _isIndeterminate = true;

    [ObservableProperty]
    private string _pauseLabel = "Pause";

    [ObservableProperty]
    private string _pauseHint = string.Empty;

    public BackgroundStatusViewModel(IBackgroundWork work, Action<Action>? dispatch = null)
    {
        _work = work ?? throw new ArgumentNullException(nameof(work));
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
        _work.Changed += (_, _) => _dispatch(Refresh);
        Refresh();
    }

    /// <summary>Gets or sets whether animations run (off when Windows' "Show animations" is off; tests set it).</summary>
    internal static Func<bool> AnimationsOn { get; set; } = () => SystemParameters.ClientAreaAnimation;

    [RelayCommand]
    private void TogglePause()
    {
        if (_work.IsPaused)
        {
            _work.Resume();
        }
        else
        {
            _work.Pause();
        }
    }

    private void Refresh()
    {
        var jobs = _work.Running;
        var paused = _work.IsPaused;
        IsPaused = paused;
        IsRunning = jobs.Count > 0;
        IsVisible = jobs.Count > 0 || paused;
        IsSpinning = jobs.Count > 0 && !paused && AnimationsOn();
        PauseLabel = paused ? "Resume" : "Pause";
        PauseHint = paused
            ? "Background work is paused until you resume or restart the app"
            : "Pause background work (index updates and repairs) until you resume";
        if (jobs.Count == 0)
        {
            Title = paused ? "Background work paused" : string.Empty;
            Detail = paused ? "index updates wait until you resume" : string.Empty;
            IsIndeterminate = false;
            Progress = 0;
            return;
        }

        var job = jobs[0];
        Title = jobs.Count == 1 ? job.Title : $"{job.Title} (+{jobs.Count - 1} more)";
        Detail = paused ? "pausing..." : job.Detail ?? string.Empty;
        IsIndeterminate = job.Progress == null;
        Progress = (job.Progress ?? 0) * 100;
    }
}
