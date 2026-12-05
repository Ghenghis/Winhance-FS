using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Infrastructure.Features.Common.Services;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>The error notice under the page (plan B11): what failed, that the app kept running, Save report.</summary>
public sealed partial class ErrorNoticeViewModel : ObservableObject
{
    private readonly ErrorReporter _errors;
    private readonly Action<Action> _dispatch;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private string _saved = string.Empty;

    public ErrorNoticeViewModel(ErrorReporter errors, Action<Action>? dispatch = null)
    {
        _errors = errors ?? throw new ArgumentNullException(nameof(errors));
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
        _errors.Changed += (_, _) => _dispatch(Refresh);
        Refresh();
    }

    /// <summary>Gets or sets how a saved report is shown (Explorer with the file selected; tests replace it).</summary>
    internal static Action<string> Reveal { get; set; } = path =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });

    [RelayCommand]
    private void SaveReport()
    {
        try
        {
            var zip = _errors.SaveReport();
            Saved = $"Report saved: {Path.GetFileName(zip)}";
            Reveal(zip);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Saved = $"The report could not be saved: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Dismiss()
    {
        Saved = string.Empty;
        _errors.Dismiss();
    }

    private void Refresh()
    {
        var notice = _errors.Notice;
        IsVisible = notice != null;
        if (notice == null)
        {
            return;
        }

        Title = notice.Crash && notice.Count == 1
            ? "Winhance closed unexpectedly last time"
            : notice.Count == 1 ? "Something went wrong, and Winhance kept running" : $"{notice.Count} errors, and Winhance kept running";
        Detail = notice.Crash && notice.Count == 1 ? "Save a report to see what happened." : notice.Message;
    }
}
