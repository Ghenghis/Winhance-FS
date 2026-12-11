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
        // 2.2 (Z11): held while a game is in front, and not paused by the user: say so, and Resume ends the hold.
        var heldFor = _work.IsPausedByUser ? null : _work.HeldFor;
        IsPaused = paused;
        IsRunning = jobs.Count > 0;
        IsVisible = jobs.Count > 0 || paused;
        IsSpinning = jobs.Count > 0 && !paused && AnimationsOn();
        PauseLabel = paused ? T("Background_Resume", "Resume") : T("Background_Pause", "Pause");
        PauseHint = heldFor != null
            ? Format("Background_HeldHint", "Resume background work now; it is not held again until {0} leaves the front", heldFor)
            : paused
                ? T("Background_ResumeHint", "Background work is paused until you resume or restart the app")
                : T("Background_PauseHint", "Pause background work (index updates and repairs) until you resume");
        if (jobs.Count == 0)
        {
            Title = heldFor != null ? Format("Background_HeldFor", "Background work held while {0} is in front", heldFor)
                : paused ? T("Background_Paused", "Background work paused") : string.Empty;
            Detail = heldFor != null ? Format("Background_HeldDetail", "it carries on by itself when {0} is no longer in front", heldFor)
                : paused ? T("Background_PausedDetail", "index updates wait until you resume") : string.Empty;
            IsIndeterminate = false;
            Progress = 0;
            return;
        }

        var job = jobs[0];
        Title = jobs.Count == 1 ? job.Title : $"{job.Title} (+{jobs.Count - 1} more)";
        Detail = heldFor != null ? Format("Background_HeldFor", "Background work held while {0} is in front", heldFor)
            : paused ? T("Background_Pausing", "pausing...") : job.Detail ?? string.Empty;
        IsIndeterminate = job.Progress == null;
        Progress = (job.Progress ?? 0) * 100;
    }

    /// <summary>Plan C9: text from the language file; the English text when no language is loaded (tests).</summary>
    private static string T(string key, string english)
    {
        var text = Winhance.WPF.Features.Common.Services.LocalizationManager.Instance[key];
        return string.IsNullOrEmpty(text) || text.StartsWith('[') ? english : text;
    }

    private static string Format(string key, string english, string value) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, T(key, english), value);
}
