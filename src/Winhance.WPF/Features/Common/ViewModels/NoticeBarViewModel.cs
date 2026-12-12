using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Winhance.Core.Features.Common.Interfaces;

namespace Winhance.WPF.Features.Common.ViewModels;

/// <summary>
/// The notice under the page (plan C12): says that work finished (an index built, a clean-up, a recovery), only when
/// the user may have looked away: Winhance is not the active window, or the work took a while. Never a pop-up; when
/// Winhance is in the background its taskbar button flashes instead. Each kind can be turned off from the notice.
/// </summary>
public sealed partial class NoticeBarViewModel : ObservableObject
{
    /// <summary>Work shorter than this, watched on screen, needs no notice (its own status line says it).</summary>
    internal static readonly TimeSpan WatchedLongEnough = TimeSpan.FromSeconds(10);

    private readonly INoticeService _notices;
    private readonly Action<Action> _dispatch;
    private readonly Action<string>? _openInApp;
    private int _shown;

    [ObservableProperty]
    private bool _isVisible;

    [ObservableProperty]
    private string _title = string.Empty;

    [ObservableProperty]
    private string _message = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(OpenCommand), nameof(TurnOffCommand))]
    [NotifyPropertyChangedFor(nameof(HasOpenTarget))]
    private Notice? _current;

    /// <summary>Gets a value indicating whether the notice has something to open (a recovery folder, a proposal).</summary>
    public bool HasOpenTarget => CanOpen();

    /// <param name="notices">The notices.</param>
    /// <param name="dispatch">Runs an action on the UI thread (tests run it at once).</param>
    /// <param name="openInApp">Opens what a notice names in the app (<see cref="Notice.OpenInApp"/>: an assistant proposal).</param>
    public NoticeBarViewModel(INoticeService notices, Action<Action>? dispatch = null, Action<string>? openInApp = null)
    {
        _notices = notices ?? throw new ArgumentNullException(nameof(notices));
        _openInApp = openInApp;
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
        _notices.Posted += (_, n) => _dispatch(() => Show(n));
    }

    /// <summary>Gets or sets whether Winhance is the active window (tests replace it).</summary>
    internal Func<bool> AppIsActive { get; set; } = WinhanceIsInFront;

    /// <summary>Gets or sets how the taskbar button is made to flash (tests replace it).</summary>
    internal Action FlashTaskbar { get; set; } = FlashMainWindow;

    /// <summary>Gets or sets how long a notice seen while Winhance is active stays (tests shorten it).</summary>
    internal TimeSpan ShowFor { get; set; } = TimeSpan.FromSeconds(12);

    internal Action<string> OpenTarget { get; set; } = path =>
    {
        if (System.IO.File.Exists(path))
        {
            Winhance.WPF.Features.Common.Utilities.Explorer.Select(path);
        }
        else
        {
            Winhance.WPF.Features.Common.Utilities.Explorer.OpenFolder(path);
        }
    };

    internal void Show(Notice notice)
    {
        var active = AppIsActive();
        if (active && notice.Elapsed < WatchedLongEnough)
        {
            return;
        }

        Current = notice;
        Title = notice.Title;
        Message = notice.Message;
        IsVisible = true;
        var id = ++_shown;
        if (!active)
        {
            // Not watched: the notice waits until it is dismissed, and the taskbar button says there is news.
            FlashTaskbar();
            return;
        }

        _ = HideLaterAsync(id);
    }

    private async Task HideLaterAsync(int id)
    {
        await Task.Delay(ShowFor).ConfigureAwait(false);
        _dispatch(() =>
        {
            if (id == _shown)
            {
                IsVisible = false;
            }
        });
    }

    private bool CanOpen() => Current?.OpenPath != null || (Current?.OpenInApp != null && _openInApp != null);

    private bool HasNotice() => Current != null;

    [RelayCommand(CanExecute = nameof(CanOpen))]
    private void Open()
    {
        try
        {
            if (Current!.OpenInApp is { } key && _openInApp != null)
            {
                _openInApp(key);
                Dismiss();
                return;
            }

            OpenTarget(Current.OpenPath!);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Message = $"Could not open it: {ex.Message}";
        }
    }

    [RelayCommand]
    private void Dismiss()
    {
        _shown++;
        IsVisible = false;
    }

    /// <summary>Turns off notices of this kind (Settings turns them on again).</summary>
    [RelayCommand(CanExecute = nameof(HasNotice))]
    private void TurnOff()
    {
        _notices.SetEnabled(Current!.Kind, false);
        Dismiss();
    }

    /// <summary>
    /// Whether the window in front belongs to Winhance. Asked of Windows: WPF's own IsActive can stay true after
    /// another program comes to the front (seen 2026-12-06).
    /// </summary>
    private static bool WinhanceIsInFront()
    {
        var front = GetForegroundWindow();
        if (front == IntPtr.Zero)
        {
            return false;
        }

        GetWindowThreadProcessId(front, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    private static void FlashMainWindow()
    {
        if (Application.Current?.MainWindow is not { } window)
        {
            return;
        }

        var info = new FlashInfo
        {
            Size = (uint)Marshal.SizeOf<FlashInfo>(),
            Window = new WindowInteropHelper(window).Handle,
            Flags = FlashTray | FlashUntilForeground,
            Count = 3,
        };
        FlashWindowEx(ref info);
    }

    private const uint FlashTray = 0x2;
    private const uint FlashUntilForeground = 0xC;

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashInfo
    {
        public uint Size;
        public IntPtr Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashInfo info);
}

/// <summary>One notice kind in Settings: its name, what it is for, and its switch.</summary>
public sealed partial class NoticeSettingRow : ObservableObject
{
    private readonly INoticeService _notices;

    [ObservableProperty]
    private bool _isEnabled;

    public NoticeSettingRow(INoticeService notices, NoticeKind kind)
    {
        _notices = notices;
        Kind = kind;
        _isEnabled = notices.IsEnabled(kind);
    }

    public NoticeKind Kind { get; }

    public string Title => INoticeService.TitleOf(Kind);

    public string Description => INoticeService.DescriptionOf(Kind);

    /// <inheritdoc/>
    public override string ToString() => Title;

    partial void OnIsEnabledChanged(bool value) => _notices.SetEnabled(Kind, value);
}
